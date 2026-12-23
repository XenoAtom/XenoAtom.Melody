// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Ipc;

/// <summary>
/// Status returned by <see cref="SharedRingChannel"/> publish and consume operations.
/// </summary>
public enum SharedRingStatus
{
    /// <summary>Operation succeeded.</summary>
    Ok = 0,

    /// <summary>Ring buffer has insufficient free space; caller must back off without overwriting unread data.</summary>
    Full = 1,

    /// <summary>Ring buffer currently has no unread messages.</summary>
    Empty = 2,

    /// <summary>The remote peer closed its endpoint and no unread messages remain.</summary>
    PeerClosed = 3,

    /// <summary>Shared ring metadata or remote head/tail indices failed integrity or bounds validation.</summary>
    Corrupted = 4,

    /// <summary>Message exceeded configured maximum message size or caller destination buffer.</summary>
    MessageTooLarge = 5,
}

/// <summary>
/// Role of a <see cref="SharedRingChannel"/> endpoint in a single-producer, single-consumer (SPSC) ring.
/// </summary>
public enum SharedRingRole
{
    /// <summary>Single producer endpoint (sole writer of <c>Head</c> and data region).</summary>
    Producer = 0,

    /// <summary>Single consumer endpoint (sole writer of <c>Tail</c>; copies payloads into private memory before use).</summary>
    Consumer = 1,
}

/// <summary>
/// Helper for creating and verifying immutable <c>memfd</c> blobs sealed with
/// <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL</c>.
/// </summary>
public static class SealedBlobHelper
{
    /// <summary>
    /// Creates an immutable Linux <c>memfd</c> containing <paramref name="data"/>, writes all bytes without
    /// holding a writable mapping, and applies <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE</c> followed by
    /// <c>F_SEAL_SEAL</c> last. Requires non-executable memfd support; no executable fallback is used.
    /// </summary>
    /// <param name="name">Diagnostic UTF-8 name for <c>memfd_create</c>.</param>
    /// <param name="data">Immutable payload bytes.</param>
    /// <returns>An owned sealed <see cref="OwnedFd"/> on success or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<OwnedFd> CreateImmutableBlob(ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        var createRes = MemFd.Create(name, MemFdFlags.CloExec | MemFdFlags.AllowSealing | MemFdFlags.NoExecSeal);
        if (createRes.IsError)
        {
            return createRes.Error;
        }

        OwnedFd fd = createRes.Value;
        try
        {
            using FdLease lease = fd.Borrow();
            var truncRes = LinuxIO.Ftruncate(lease.Fd, data.Length);
            if (truncRes.IsError)
            {
                fd.Dispose();
                return truncRes.Error;
            }

            int offset = 0;
            while (offset < data.Length)
            {
                var writeRes = LinuxIO.PWrite(lease.Fd, data.Slice(offset), offset);
                if (writeRes.IsError)
                {
                    if (writeRes.Error == LinuxError.Interrupted)
                    {
                        continue;
                    }

                    fd.Dispose();
                    return writeRes.Error;
                }

                if (writeRes.Value == 0)
                {
                    fd.Dispose();
                    return LinuxError.IOError;
                }

                offset += writeRes.Value;
            }

            // Apply size + write seals before locking with F_SEAL_SEAL last.
            var sealDataRes = MemFd.AddSeals(lease.Fd, FileSeals.Shrink | FileSeals.Grow | FileSeals.Write);
            if (sealDataRes.IsError)
            {
                fd.Dispose();
                return sealDataRes.Error;
            }

            var sealLockRes = MemFd.AddSeals(lease.Fd, FileSeals.Seal);
            if (sealLockRes.IsError)
            {
                fd.Dispose();
                return sealLockRes.Error;
            }

            return LinuxResult<OwnedFd>.Success(fd);
        }
        catch
        {
            fd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Verifies locked size, write and execution seals and non-executable regular-file metadata,
    /// then returns the byte size within <paramref name="maxAllowedBytes"/>.
    /// </summary>
    public static LinuxResult<long> VerifyImmutableBlob(BorrowedFd memFd, long maxAllowedBytes)
    {
        if (maxAllowedBytes < 0)
        {
            return LinuxError.InvalidArgument;
        }

        var sealsRes = MemFd.GetSeals(memFd);
        if (sealsRes.IsError)
        {
            return sealsRes.Error;
        }

        if (!HasImmutableBlobSeals(sealsRes.Value))
        {
            return LinuxError.OperationNotPermitted;
        }

        const StatxMask metadata = StatxMask.Size | StatxMask.Type | StatxMask.Mode;
        var statRes = LinuxFs.Statx(memFd, ReadOnlySpan<byte>.Empty, StatxAtFlags.EmptyPath, metadata, out StatxBuffer stat);
        if (statRes.IsError)
        {
            return statRes.Error;
        }

        if ((stat.Mask & metadata) != metadata || (stat.Mode & 0xF000) != 0x8000 || (stat.Mode & 0x49) != 0)
            return LinuxError.OperationNotPermitted;
        if (stat.Size > (ulong)maxAllowedBytes)
        {
            return LinuxError.MessageTooLong;
        }

        return LinuxResult<long>.Success((long)stat.Size);
    }

    internal static bool HasImmutableBlobSeals(FileSeals seals)
    {
        const FileSeals required = FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal | FileSeals.Exec;
        return (seals & required) == required;
    }
}

/// <summary>
/// High-throughput bounded single-producer, single-consumer (SPSC) lock-free ring buffer over shared memory
/// (Linux size-sealed <c>memfd</c> + <c>eventfd</c> wakeup, or pinned unmanaged memory for host tests).
/// </summary>
/// <remarks>
/// Security invariants:
/// <list type="bullet">
/// <item><description>Cache-line-separated 64-byte header blocks with ARM64-safe acquire/release atomic head/tail indices.</description></item>
/// <item><description>Producer and consumer maintain local trusted cursors and reject impossible remote head/tail distances.</description></item>
/// <item><description>Consumer ALWAYS copies record headers and payloads into caller-owned private buffers before validation/use (TOCTOU defense).</description></item>
/// <item><description>Never overwrites unread data when full; uses arm/recheck/sleep wakeup protocol over <c>eventfd</c>.</description></item>
/// </list>
/// </remarks>
public sealed unsafe class SharedRingChannel : IDisposable
{
    /// <summary>Ring header magic (<c>"MRIN"</c> = <c>0x4E49524Du</c>).</summary>
    public const uint RingMagic = 0x4E49524Du;

    /// <summary>Ring layout version.</summary>
    public const uint RingVersion = 1u;

    /// <summary>Fixed byte size of the 3-cache-line control header (192 bytes).</summary>
    public const int HeaderBytes = 192;

    /// <summary>Minimum allowed data ring capacity (must be a power of two).</summary>
    public const int MinCapacityBytes = 64;

    /// <summary>Maximum allowed data ring capacity (64 MiB).</summary>
    public const int MaxCapacityBytes = 64 * 1024 * 1024;

    private const int RecordHeaderBytes = 4;

    // Cache-line 0: immutable descriptor
    private const int OffsetMagic = 0;
    private const int OffsetVersion = 4;
    private const int OffsetCapacity = 8;
    private const int OffsetMaxMessage = 12;

    // Cache-line 1: producer-owned atomics
    private const int OffsetHead = 64;
    private const int OffsetProducerState = 72;
    private const int OffsetProducerWaiting = 76;

    // Cache-line 2: consumer-owned atomics
    private const int OffsetTail = 128;
    private const int OffsetConsumerState = 136;
    private const int OffsetConsumerWaiting = 140;

    private const int StateActive = 0;
    private const int StateClosed = 1;

    private byte* _basePtr;
    private readonly int _capacity;
    private readonly int _capacityMask;
    private readonly int _maxMessageBytes;
    private readonly SharedRingRole _role;
    private readonly MemoryMapping? _mapping;
    private readonly OwnedFd? _memFd;
    private readonly OwnedFd? _wakeupFd;
    private InMemoryStorage? _sharedStorage;
    private readonly object _operationLock = new();
    private readonly Action? _wakeupHook;
    private long _localHead;
    private long _localTail;
    private int _disposed;

    private SharedRingChannel(
        byte* basePtr,
        int capacity,
        int maxMessageBytes,
        SharedRingRole role,
        MemoryMapping? mapping,
        OwnedFd? memFd,
        OwnedFd? wakeupFd,
        Action? wakeupHook)
    {
        _basePtr = basePtr;
        _capacity = capacity;
        _capacityMask = capacity - 1;
        _maxMessageBytes = maxMessageBytes;
        _role = role;
        _mapping = mapping;
        _memFd = memFd;
        _wakeupFd = wakeupFd;
        _wakeupHook = wakeupHook;
        _localHead = Volatile.Read(ref *(long*)(basePtr + OffsetHead));
        _localTail = Volatile.Read(ref *(long*)(basePtr + OffsetTail));
    }

    /// <summary>Gets the power-of-two byte capacity of the circular data buffer.</summary>
    public int CapacityBytes => _capacity;

    /// <summary>Gets the maximum allowed payload size per record.</summary>
    public int MaxMessageBytes => _maxMessageBytes;

    /// <summary>Gets the endpoint role (<see cref="SharedRingRole.Producer"/> or <see cref="SharedRingRole.Consumer"/>).</summary>
    public SharedRingRole Role => _role;

    /// <summary>Gets the backing Linux <c>memfd</c>, when created or attached on Linux.</summary>
    public OwnedFd? MemFdHandle => _memFd;

    /// <summary>Gets the backing Linux <c>eventfd</c> wakeup handle, when present.</summary>
    public OwnedFd? WakeupFdHandle => _wakeupFd;

    /// <summary>
    /// Creates an in-memory paired producer and consumer <see cref="SharedRingChannel"/> backed by pinned
    /// unmanaged memory for host-safe testing and intra-process high-throughput rings.
    /// </summary>
    /// <param name="capacityBytes">Power-of-two capacity in bytes (<see cref="MinCapacityBytes"/>..<see cref="MaxCapacityBytes"/>).</param>
    /// <param name="maxMessageBytes">Maximum payload bytes per message (must fit inside <paramref name="capacityBytes"/> minus 4 bytes).</param>
    /// <param name="onProducerWakeup">Optional callback invoked when producer wakes a waiting consumer.</param>
    /// <param name="onConsumerWakeup">Optional callback invoked when consumer wakes a waiting producer.</param>
    /// <returns>The connected <c>(Producer, Consumer)</c> pair. The shared buffer is freed after both endpoints are disposed, in either order.</returns>
    public static (SharedRingChannel Producer, SharedRingChannel Consumer) CreateInMemoryPair(
        int capacityBytes,
        int maxMessageBytes,
        Action? onProducerWakeup = null,
        Action? onConsumerWakeup = null)
    {
        ValidateCapacity(capacityBytes, maxMessageBytes);
        nuint totalBytes = checked((nuint)(HeaderBytes + capacityBytes));
        byte* buffer = (byte*)NativeMemory.AllocZeroed(totalBytes);
        InitializeHeader(buffer, capacityBytes, maxMessageBytes);

        try
        {
            var producer = new SharedRingChannel(buffer, capacityBytes, maxMessageBytes, SharedRingRole.Producer, null, null, null, onProducerWakeup);
            var consumer = new SharedRingChannel(buffer, capacityBytes, maxMessageBytes, SharedRingRole.Consumer, null, null, null, onConsumerWakeup);
            producer._sharedStorage = consumer._sharedStorage = new InMemoryStorage(buffer);
            return (producer, consumer);
        }
        catch { NativeMemory.Free(buffer); throw; }
    }

    /// <summary>
    /// Creates a Linux <c>memfd</c>-backed SPSC ring (sealed with <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_SEAL</c>)
    /// paired with a nonblocking <c>eventfd</c> wakeup descriptor.
    /// </summary>
    public static LinuxResult<SharedRingChannel> CreateLinux(
        ReadOnlySpan<byte> name,
        int capacityBytes,
        int maxMessageBytes,
        SharedRingRole role = SharedRingRole.Producer)
    {
        ValidateCapacity(capacityBytes, maxMessageBytes);
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
        long totalBytes = checked((long)HeaderBytes + capacityBytes);

        var memRes = MemFd.Create(name, MemFdFlags.CloExec | MemFdFlags.AllowSealing | MemFdFlags.NoExecSeal);
        if (memRes.IsError)
        {
            return memRes.Error;
        }

        OwnedFd memFd = memRes.Value;
        OwnedFd? wakeupFd = null;
        MemoryMapping? mapping = null;
        try
        {
            using (FdLease lease = memFd.Borrow())
            {
                var truncRes = LinuxIO.Ftruncate(lease.Fd, totalBytes);
                if (truncRes.IsError)
                {
                    memFd.Dispose();
                    return truncRes.Error;
                }

                // Freeze size first, then apply F_SEAL_SEAL last.
                var sealSizeRes = MemFd.AddSeals(lease.Fd, FileSeals.Shrink | FileSeals.Grow);
                if (sealSizeRes.IsError)
                {
                    memFd.Dispose();
                    return sealSizeRes.Error;
                }

                var sealLockRes = MemFd.AddSeals(lease.Fd, FileSeals.Seal);
                if (sealLockRes.IsError)
                {
                    memFd.Dispose();
                    return sealLockRes.Error;
                }

                var mapRes = LinuxIO.MapOwned((nuint)totalBytes, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, lease.Fd);
                if (mapRes.IsError)
                {
                    memFd.Dispose();
                    return mapRes.Error;
                }

                mapping = mapRes.Value;
            }

            var efdRes = EventFd.Create(0, EventFdFlags.CloExec | EventFdFlags.NonBlocking);
            if (efdRes.IsError)
            {
                mapping.Dispose();
                memFd.Dispose();
                return efdRes.Error;
            }

            wakeupFd = efdRes.Value;
            byte* basePtr = (byte*)mapping.Address;
            InitializeHeader(basePtr, capacityBytes, maxMessageBytes);

            return LinuxResult<SharedRingChannel>.Success(
                new SharedRingChannel(basePtr, capacityBytes, maxMessageBytes, role, mapping, memFd, wakeupFd, wakeupHook: null));
        }
        catch
        {
            wakeupFd?.Dispose();
            mapping?.Dispose();
            memFd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Attaches to an existing Linux <c>memfd</c> received over IPC after validating
    /// locked size/execution seals, mutable storage, file size, and ring header/index invariants.
    /// Ownership of the supplied descriptors transfers only on success.
    /// </summary>
    public static LinuxResult<SharedRingChannel> AttachLinux(
        OwnedFd memFd,
        OwnedFd? wakeupFd,
        SharedRingRole role)
    {
        ArgumentNullException.ThrowIfNull(memFd);
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));

        using (FdLease lease = memFd.Borrow())
        {
            var sealsRes = MemFd.GetSeals(lease.Fd);
            if (sealsRes.IsError)
            {
                return sealsRes.Error;
            }

            if (!HasRequiredRingSeals(sealsRes.Value))
            {
                return LinuxError.OperationNotPermitted;
            }

            var statRes = LinuxFs.Statx(lease.Fd, ReadOnlySpan<byte>.Empty, StatxAtFlags.EmptyPath, StatxMask.Size, out StatxBuffer stat);
            if (statRes.IsError)
            {
                return statRes.Error;
            }

            if (stat.Size < (ulong)(HeaderBytes + MinCapacityBytes) || stat.Size > (ulong)(HeaderBytes + MaxCapacityBytes))
            {
                return LinuxError.InvalidArgument;
            }

            var mapRes = LinuxIO.MapOwned((nuint)stat.Size, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, lease.Fd);
            if (mapRes.IsError)
            {
                return mapRes.Error;
            }

            MemoryMapping mapping = mapRes.Value;
            byte* basePtr = (byte*)mapping.Address;

            // Copy header fields into local stack variables before validating (TOCTOU defense).
            uint magic = Volatile.Read(ref *(uint*)(basePtr + OffsetMagic));
            uint version = Volatile.Read(ref *(uint*)(basePtr + OffsetVersion));
            int capacity = Volatile.Read(ref *(int*)(basePtr + OffsetCapacity));
            int maxMessage = Volatile.Read(ref *(int*)(basePtr + OffsetMaxMessage));

            if (magic != RingMagic ||
                version != RingVersion ||
                !IsValidCapacity(capacity, maxMessage) ||
                (ulong)(HeaderBytes + capacity) != stat.Size)
            {
                mapping.Dispose();
                return LinuxError.BadMessage;
            }

            try
            {
                var channel = new SharedRingChannel(basePtr, capacity, maxMessage, role, mapping, memFd, wakeupFd, wakeupHook: null);
                if (channel._localTail < 0 || channel._localHead < channel._localTail ||
                    channel._localHead - channel._localTail > capacity)
                {
                    mapping.Dispose();
                    return LinuxError.BadMessage;
                }
                return LinuxResult<SharedRingChannel>.Success(channel);
            }
            catch { mapping.Dispose(); throw; }
        }
    }

    internal static bool HasRequiredRingSeals(FileSeals seals)
    {
        const FileSeals required = FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal | FileSeals.Exec;
        return (seals & required) == required && (seals & (FileSeals.Write | FileSeals.FutureWrite)) == 0;
    }

    /// <summary>
    /// Attempts to publish <paramref name="payload"/> into the SPSC ring.
    /// Must only be called on a <see cref="SharedRingRole.Producer"/> endpoint.
    /// </summary>
    /// <param name="payload">Payload bytes to write.</param>
    /// <returns>
    /// <see cref="SharedRingStatus.Ok"/> on success, <see cref="SharedRingStatus.Full"/> when backpressured,
    /// <see cref="SharedRingStatus.PeerClosed"/> if consumer closed, <see cref="SharedRingStatus.MessageTooLarge"/>,
    /// or <see cref="SharedRingStatus.Corrupted"/> if the remote tail index is out of valid bounds.
    /// </returns>
    public SharedRingStatus TryWrite(ReadOnlySpan<byte> payload)
    {
        lock (_operationLock) return TryWriteCore(payload);
    }

    private SharedRingStatus TryWriteCore(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_role != SharedRingRole.Producer)
        {
            throw new InvalidOperationException("TryWrite may only be called on a Producer endpoint.");
        }

        if (payload.Length > _maxMessageBytes)
        {
            return SharedRingStatus.MessageTooLarge;
        }

        if (Volatile.Read(ref *(int*)(_basePtr + OffsetProducerState)) == StateClosed)
            return SharedRingStatus.PeerClosed;
        int consumerState = Volatile.Read(ref *(int*)(_basePtr + OffsetConsumerState));
        if (consumerState == StateClosed)
        {
            return SharedRingStatus.PeerClosed;
        }

        if (consumerState != StateActive)
        {
            return SharedRingStatus.Corrupted;
        }

        long head = _localHead;
        // Acquire read of consumer's tail index (safe on ARM64).
        long tail = Volatile.Read(ref *(long*)(_basePtr + OffsetTail));

        if (tail < 0 || head < tail)
        {
            return SharedRingStatus.Corrupted;
        }

        long used = head - tail;
        if (used > _capacity)
        {
            return SharedRingStatus.Corrupted;
        }

        int recordSize = checked(RecordHeaderBytes + payload.Length);
        if (head > long.MaxValue - recordSize) return SharedRingStatus.Corrupted;
        long free = _capacity - used;
        if (recordSize > free)
        {
            return SharedRingStatus.Full;
        }

        // Write 4-byte little-endian length prefix + payload bytes with checked wraparound.
        Span<byte> lengthHeader = stackalloc byte[RecordHeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthHeader, (uint)payload.Length);

        WriteCircular(head, lengthHeader);
        if (!payload.IsEmpty)
        {
            WriteCircular(checked(head + RecordHeaderBytes), payload);
        }

        long newHead = checked(head + recordSize);
        _localHead = newHead;

        // Release barrier before publishing Head so all data writes are visible on ARM64.
        Thread.MemoryBarrier();
        Volatile.Write(ref *(long*)(_basePtr + OffsetHead), newHead);

        // Full fence before checking ConsumerWaiting (arm/recheck/sleep protocol).
        Thread.MemoryBarrier();
        if (Volatile.Read(ref *(int*)(_basePtr + OffsetConsumerWaiting)) != 0)
        {
            SignalWakeup();
        }

        return SharedRingStatus.Ok;
    }

    /// <summary>
    /// Attempts to read the next framed record from the SPSC ring by copying both the length header and payload
    /// into caller-owned private memory (<paramref name="destination"/>) before validating or returning.
    /// Must only be called on a <see cref="SharedRingRole.Consumer"/> endpoint.
    /// </summary>
    /// <param name="destination">Caller-owned private buffer receiving the copied payload.</param>
    /// <param name="bytesRead">Receives the payload byte length when <see cref="SharedRingStatus.Ok"/> is returned.</param>
    /// <returns>The read status.</returns>
    public SharedRingStatus TryRead(Span<byte> destination, out int bytesRead)
    {
        lock (_operationLock) return TryReadCore(destination, out bytesRead);
    }

    private SharedRingStatus TryReadCore(Span<byte> destination, out int bytesRead)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_role != SharedRingRole.Consumer)
        {
            throw new InvalidOperationException("TryRead may only be called on a Consumer endpoint.");
        }

        bytesRead = 0;
        long tail = _localTail;

        // Acquire read of producer's head index.
        long head = Volatile.Read(ref *(long*)(_basePtr + OffsetHead));
        Thread.MemoryBarrier();

        if (head < 0 || head < tail)
        {
            return SharedRingStatus.Corrupted;
        }

        long available = head - tail;
        if (available > _capacity)
        {
            return SharedRingStatus.Corrupted;
        }

        if (available == 0)
        {
            int producerState = Volatile.Read(ref *(int*)(_basePtr + OffsetProducerState));
            if (producerState == StateClosed)
            {
                return SharedRingStatus.PeerClosed;
            }

            return producerState == StateActive ? SharedRingStatus.Empty : SharedRingStatus.Corrupted;
        }

        if (available < RecordHeaderBytes)
        {
            return SharedRingStatus.Corrupted;
        }

        // Copy record header into private stack memory BEFORE interpreting (TOCTOU defense).
        Span<byte> headerBytes = stackalloc byte[RecordHeaderBytes];
        ReadCircular(tail, headerBytes);
        uint payloadLenU32 = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes);

        if (payloadLenU32 > (uint)_maxMessageBytes)
        {
            return SharedRingStatus.Corrupted;
        }

        int payloadLen = (int)payloadLenU32;
        long totalRecordBytes = (long)RecordHeaderBytes + payloadLen;
        if (totalRecordBytes > available)
        {
            return SharedRingStatus.Corrupted;
        }

        if (payloadLen > destination.Length)
        {
            return SharedRingStatus.MessageTooLarge;
        }

        // Copy payload into caller's private buffer before advancing Tail (TOCTOU defense).
        if (payloadLen > 0)
        {
            ReadCircular(checked(tail + RecordHeaderBytes), destination.Slice(0, payloadLen));
        }

        long newTail = checked(tail + totalRecordBytes);
        _localTail = newTail;

        // Release barrier before publishing Tail so all reads complete before producer reuses slots.
        Thread.MemoryBarrier();
        Volatile.Write(ref *(long*)(_basePtr + OffsetTail), newTail);

        // Full fence before checking ProducerWaiting (arm/recheck/sleep protocol).
        Thread.MemoryBarrier();
        if (Volatile.Read(ref *(int*)(_basePtr + OffsetProducerWaiting)) != 0)
        {
            SignalWakeup();
        }

        bytesRead = payloadLen;
        return SharedRingStatus.Ok;
    }

    /// <summary>
    /// Arms consumer wakeup notification and rechecks ring state (arm/recheck/sleep protocol)
    /// to prevent lost wakeups before sleeping on <see cref="WakeupFdHandle"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the ring is still empty and the caller should sleep; <see langword="false"/> if data or peer-close is already ready.</returns>
    public bool ArmConsumerWait()
    {
        lock (_operationLock) return ArmConsumerWaitCore();
    }

    private bool ArmConsumerWaitCore()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_role != SharedRingRole.Consumer)
        {
            throw new InvalidOperationException("ArmConsumerWait may only be called on a Consumer endpoint.");
        }

        Volatile.Write(ref *(int*)(_basePtr + OffsetConsumerWaiting), 1);
        Thread.MemoryBarrier();

        long head = Volatile.Read(ref *(long*)(_basePtr + OffsetHead));
        int producerState = Volatile.Read(ref *(int*)(_basePtr + OffsetProducerState));
        if (head != _localTail || producerState != StateActive)
        {
            Volatile.Write(ref *(int*)(_basePtr + OffsetConsumerWaiting), 0);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Clears the consumer waiting flag and drains any pending <c>eventfd</c> counter after waking.
    /// </summary>
    public void DisarmConsumerWait()
    {
        lock (_operationLock) DisarmConsumerWaitCore();
    }

    private void DisarmConsumerWaitCore()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Volatile.Write(ref *(int*)(_basePtr + OffsetConsumerWaiting), 0);
        DrainWakeupFd();
    }

    /// <summary>
    /// Marks this endpoint closed so the remote peer observes <see cref="SharedRingStatus.PeerClosed"/>
    /// and wakes any waiting peer.
    /// </summary>
    public void MarkClosed()
    {
        lock (_operationLock) MarkClosedCore();
    }

    private void MarkClosedCore()
    {
        if (Volatile.Read(ref _disposed) != 0 || _basePtr is null)
        {
            return;
        }

        int stateOffset = _role == SharedRingRole.Producer ? OffsetProducerState : OffsetConsumerState;
        Volatile.Write(ref *(int*)(_basePtr + stateOffset), StateClosed);
        Thread.MemoryBarrier();
        SignalWakeup();
    }

    /// <summary>
    /// Test helper: directly overwrites the shared <c>Head</c> or <c>Tail</c> index in shared memory
    /// to simulate a malicious or corrupted remote peer.
    /// </summary>
    internal void InjectCorruptedRemoteIndexForTesting(bool corruptHead, long value)
    {
        int offset = corruptHead ? OffsetHead : OffsetTail;
        Volatile.Write(ref *(long*)(_basePtr + offset), value);
        Thread.MemoryBarrier();
    }

    private void WriteCircular(long logicalOffset, ReadOnlySpan<byte> source)
    {
        int start = (int)(logicalOffset & _capacityMask);
        int firstChunk = Math.Min(source.Length, _capacity - start);
        byte* dataBase = _basePtr + HeaderBytes;

        source.Slice(0, firstChunk).CopyTo(new Span<byte>(dataBase + start, firstChunk));
        int remaining = source.Length - firstChunk;
        if (remaining > 0)
        {
            source.Slice(firstChunk, remaining).CopyTo(new Span<byte>(dataBase, remaining));
        }
    }

    private void ReadCircular(long logicalOffset, Span<byte> destination)
    {
        int start = (int)(logicalOffset & _capacityMask);
        int firstChunk = Math.Min(destination.Length, _capacity - start);
        byte* dataBase = _basePtr + HeaderBytes;

        new ReadOnlySpan<byte>(dataBase + start, firstChunk).CopyTo(destination.Slice(0, firstChunk));
        int remaining = destination.Length - firstChunk;
        if (remaining > 0)
        {
            new ReadOnlySpan<byte>(dataBase, remaining).CopyTo(destination.Slice(firstChunk, remaining));
        }
    }

    private void SignalWakeup()
    {
        _wakeupHook?.Invoke();
        if (_wakeupFd is not null && _wakeupFd.TryBorrow(out FdLease lease))
        {
            using (lease)
            {
                _ = EventFd.Write(lease.Fd, 1);
            }
        }
    }

    private void DrainWakeupFd()
    {
        if (_wakeupFd is not null && _wakeupFd.TryBorrow(out FdLease lease))
        {
            using (lease)
            {
                _ = EventFd.Read(lease.Fd);
            }
        }
    }

    private static void InitializeHeader(byte* basePtr, int capacityBytes, int maxMessageBytes)
    {
        new Span<byte>(basePtr, HeaderBytes).Clear();
        *(uint*)(basePtr + OffsetMagic) = RingMagic;
        *(uint*)(basePtr + OffsetVersion) = RingVersion;
        *(int*)(basePtr + OffsetCapacity) = capacityBytes;
        *(int*)(basePtr + OffsetMaxMessage) = maxMessageBytes;
        Thread.MemoryBarrier();
    }

    private static void ValidateCapacity(int capacityBytes, int maxMessageBytes)
    {
        if (!IsValidCapacity(capacityBytes, maxMessageBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacityBytes),
                $"Capacity must be a power of two in {MinCapacityBytes}..{MaxCapacityBytes} and maxMessageBytes must fit within capacity - 4.");
        }
    }

    private static bool IsValidCapacity(int capacityBytes, int maxMessageBytes)
    {
        bool isPowerOfTwo = capacityBytes >= MinCapacityBytes &&
                            capacityBytes <= MaxCapacityBytes &&
                            (capacityBytes & (capacityBytes - 1)) == 0;
        return isPowerOfTwo && maxMessageBytes >= 0 && maxMessageBytes <= capacityBytes - RecordHeaderBytes;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_operationLock) DisposeCore();
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_basePtr is not null)
        {
            int stateOffset = _role == SharedRingRole.Producer ? OffsetProducerState : OffsetConsumerState;
            Volatile.Write(ref *(int*)(_basePtr + stateOffset), StateClosed);
            Thread.MemoryBarrier();
            // A user wakeup hook must not prevent release of mapped memory and FDs.
            try { SignalWakeup(); }
            finally { ReleaseStorage(); }
            return;
        }

        ReleaseStorage();
    }

    private void ReleaseStorage()
    {
        _wakeupFd?.Dispose();
        _mapping?.Dispose();
        _memFd?.Dispose();

        _sharedStorage?.Release();
        _sharedStorage = null;
        _basePtr = null;
    }

    private sealed class InMemoryStorage(byte* address)
    {
        private int _references = 2;
        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) NativeMemory.Free(address);
        }
    }
}
