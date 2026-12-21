// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Ipc;

/// <summary>
/// Status returned by nonblocking <see cref="SeqPacketChannel"/> send and receive operations.
/// </summary>
public enum SeqPacketStatus
{
    /// <summary>Operation completed successfully.</summary>
    Ok = 0,

    /// <summary>Socket buffer is full or empty (<c>EAGAIN</c>/<c>EWOULDBLOCK</c>); caller should apply backpressure.</summary>
    WouldBlock = 1,

    /// <summary>Peer cleanly closed the connection (EOF / <c>EPIPE</c> / <c>ECONNRESET</c>).</summary>
    PeerClosed = 2,

    /// <summary>Packet violated protocol framing, truncation, FD count, or bounds checks.</summary>
    InvalidMessage = 3,

    /// <summary>Underlying OS/transport error occurred.</summary>
    TransportError = 4,

    /// <summary>Operation was canceled before completion.</summary>
    Canceled = 5,
}

/// <summary>
/// Owned message received from a <see cref="SeqPacketChannel"/>, holding its decoded header,
/// copied payload bytes, and owned <c>SCM_RIGHTS</c> file descriptors.
/// </summary>
public sealed class SeqPacketMessage : IDisposable
{
    private readonly OwnedFd[] _fds;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="SeqPacketMessage"/>.
    /// </summary>
    public SeqPacketMessage(SeqPacketHeader header, byte[] payload, OwnedFd[] fds)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(fds);
        Header = header;
        Payload = payload;
        _fds = fds;
    }

    /// <summary>Gets the validated wire header.</summary>
    public SeqPacketHeader Header { get; }

    /// <summary>Gets the copied private payload bytes.</summary>
    public byte[] Payload { get; }

    /// <summary>Gets the owned file descriptors received via <c>SCM_RIGHTS</c> (all marked <c>O_CLOEXEC</c>).</summary>
    public IReadOnlyList<OwnedFd> ReceivedFds => _fds;

    /// <summary>Disposes all received <see cref="OwnedFd"/> descriptors.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < _fds.Length; i++)
        {
            _fds[i].Dispose();
        }
    }
}

/// <summary>
/// Low-level transport abstraction backing <see cref="SeqPacketChannel"/> so framing, truncation,
/// backpressure, and FD cleanup invariants can be tested deterministically on any host.
/// </summary>
public interface ISeqPacketTransport : IDisposable
{
    /// <summary>Sends a complete datagram packet and optional file descriptors.</summary>
    LinuxResult<int> Send(ReadOnlySpan<byte> packet, ReadOnlySpan<BorrowedFd> fds, MsgFlags flags);

    /// <summary>Receives a complete datagram packet and optional file descriptors.</summary>
    LinuxResult<SeqPacketRawReceive> Receive(Span<byte> packetBuffer, int maxFds, MsgFlags flags);

    /// <summary>Queries kernel peer credentials (<c>SO_PEERCRED</c>).</summary>
    LinuxResult<UCred> GetPeerCredentials();
}

/// <summary>
/// Raw packet reception outcome returned by <see cref="ISeqPacketTransport.Receive"/>.
/// </summary>
public sealed class SeqPacketRawReceive : IDisposable
{
    private readonly OwnedFd[] _fds;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="SeqPacketRawReceive"/>.
    /// </summary>
    public SeqPacketRawReceive(int bytesReceived, OwnedFd[] fds, MsgFlags flags)
    {
        BytesReceived = bytesReceived;
        _fds = fds ?? [];
        Flags = flags;
    }

    /// <summary>Gets the number of bytes written into the receive buffer.</summary>
    public int BytesReceived { get; }

    /// <summary>Gets the received <see cref="OwnedFd"/> instances.</summary>
    public OwnedFd[] ReceivedFds => _fds;

    /// <summary>Gets the returned <see cref="MsgFlags"/>.</summary>
    public MsgFlags Flags { get; }

    /// <summary>
    /// Transfers ownership of the received descriptors to the caller and detaches them from this wrapper.
    /// </summary>
    public OwnedFd[] TakeFds()
    {
        ObjectDisposedException.ThrowIf(Interlocked.Exchange(ref _disposed, 1) != 0, this);
        return _fds;
    }

    /// <summary>Disposes all un-transferred <see cref="OwnedFd"/> descriptors.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < _fds.Length; i++)
        {
            _fds[i].Dispose();
        }
    }
}

/// <summary>
/// Linux <c>AF_UNIX</c> <c>SOCK_SEQPACKET</c> transport backed by <see cref="UnixSocket"/>.
/// </summary>
public sealed class UnixSeqPacketTransport : ISeqPacketTransport
{
    private readonly OwnedFd _socketFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="UnixSeqPacketTransport"/> owning <paramref name="socketFd"/>.
    /// </summary>
    /// <param name="socketFd">Connected <c>AF_UNIX</c>/<c>SOCK_SEQPACKET</c> socket descriptor.</param>
    public UnixSeqPacketTransport(OwnedFd socketFd)
    {
        ArgumentNullException.ThrowIfNull(socketFd);
        _socketFd = socketFd;
    }

    /// <inheritdoc />
    public LinuxResult<int> Send(ReadOnlySpan<byte> packet, ReadOnlySpan<BorrowedFd> fds, MsgFlags flags)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease lease = _socketFd.Borrow();
        return UnixSocket.SendMsg(lease.Fd, packet, fds, flags | MsgFlags.NoSignal);
    }

    /// <inheritdoc />
    public LinuxResult<SeqPacketRawReceive> Receive(Span<byte> packetBuffer, int maxFds, MsgFlags flags)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease lease = _socketFd.Borrow();
        var res = UnixSocket.RecvMsg(lease.Fd, packetBuffer, maxFds, flags | MsgFlags.CmsgCloExec);
        if (res.IsError)
        {
            return res.Error;
        }

        UnixRecvResult recv = res.Value;
        try
        {
            OwnedFd[] fds = recv.ReceivedFds.Count == 0 ? [] : [.. recv.ReceivedFds];
            return LinuxResult<SeqPacketRawReceive>.Success(new SeqPacketRawReceive(recv.BytesReceived, fds, recv.Flags));
        }
        catch
        {
            recv.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public LinuxResult<UCred> GetPeerCredentials()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease lease = _socketFd.Borrow();
        return UnixSocket.GetPeerCredentials(lease.Fd);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _socketFd.Dispose();
    }
}

/// <summary>
/// Bounded <c>AF_UNIX</c> <c>SOCK_SEQPACKET</c> + <c>SCM_RIGHTS</c> control-plane channel.
/// Enforces explicit fixed-endianness framing, mandatory <c>MSG_CMSG_CLOEXEC</c>,
/// <c>MSG_TRUNC</c>/<c>MSG_CTRUNC</c> rejection, nonblocking <c>EAGAIN</c> backpressure,
/// peer credential verification, and deterministic disposal of all received FDs on every error or cancellation path.
/// </summary>
public sealed class SeqPacketChannel : IDisposable
{
    /// <summary>Default maximum payload size per message (64 KiB).</summary>
    public const int DefaultMaxPayloadBytes = 64 * 1024;

    /// <summary>Hard upper bound on configurable payload size (1 MiB).</summary>
    public const int HardMaxPayloadBytes = 1024 * 1024;

    /// <summary>Default maximum number of <c>SCM_RIGHTS</c> descriptors per message.</summary>
    public const int DefaultMaxFdsPerMessage = 16;

    private readonly ISeqPacketTransport _transport;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="SeqPacketChannel"/> wrapping a Linux <c>SOCK_SEQPACKET</c> descriptor.
    /// </summary>
    /// <param name="socketFd">Connected <c>AF_UNIX</c>/<c>SOCK_SEQPACKET</c> socket descriptor.</param>
    /// <param name="maxPayloadBytes">Maximum payload bytes per packet.</param>
    /// <param name="maxFdsPerMessage">Maximum descriptors per packet.</param>
    public SeqPacketChannel(
        OwnedFd socketFd,
        int maxPayloadBytes = DefaultMaxPayloadBytes,
        int maxFdsPerMessage = DefaultMaxFdsPerMessage)
        : this(new UnixSeqPacketTransport(socketFd), maxPayloadBytes, maxFdsPerMessage)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="SeqPacketChannel"/> over a custom <see cref="ISeqPacketTransport"/>.
    /// </summary>
    /// <param name="transport">Underlying packet transport.</param>
    /// <param name="maxPayloadBytes">Maximum payload bytes per packet.</param>
    /// <param name="maxFdsPerMessage">Maximum descriptors per packet.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="transport"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when size or FD bounds are invalid.</exception>
    public SeqPacketChannel(
        ISeqPacketTransport transport,
        int maxPayloadBytes = DefaultMaxPayloadBytes,
        int maxFdsPerMessage = DefaultMaxFdsPerMessage)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (maxPayloadBytes is < 1 or > HardMaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes), maxPayloadBytes, $"Must be in 1..{HardMaxPayloadBytes}.");
        }

        if (maxFdsPerMessage is < 0 or > UnixSocket.MaxRightsFds)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFdsPerMessage), maxFdsPerMessage, $"Must be in 0..{UnixSocket.MaxRightsFds}.");
        }

        _transport = transport;
        MaxPayloadBytes = maxPayloadBytes;
        MaxFdsPerMessage = maxFdsPerMessage;
    }

    /// <summary>Gets the maximum allowed payload byte length per packet.</summary>
    public int MaxPayloadBytes { get; }

    /// <summary>Gets the maximum allowed <c>SCM_RIGHTS</c> file descriptor count per packet.</summary>
    public int MaxFdsPerMessage { get; }

    /// <summary>
    /// Creates a connected pair of nonblocking <c>AF_UNIX</c>/<c>SOCK_SEQPACKET</c> channels via <c>socketpair(2)</c>.
    /// </summary>
    public static LinuxResult<(SeqPacketChannel First, SeqPacketChannel Second)> CreatePair(
        int maxPayloadBytes = DefaultMaxPayloadBytes,
        int maxFdsPerMessage = DefaultMaxFdsPerMessage)
    {
        var pair = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.CloExec | SocketType.NonBlocking);
        if (pair.IsError)
        {
            return pair.Error;
        }

        try
        {
            var first = new SeqPacketChannel(pair.Value.First, maxPayloadBytes, maxFdsPerMessage);
            var second = new SeqPacketChannel(pair.Value.Second, maxPayloadBytes, maxFdsPerMessage);
            return LinuxResult<(SeqPacketChannel, SeqPacketChannel)>.Success((first, second));
        }
        catch
        {
            pair.Value.First.Dispose();
            pair.Value.Second.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends a framed packet with optional <c>SCM_RIGHTS</c> descriptors using nonblocking <c>MSG_DONTWAIT | MSG_NOSIGNAL</c>.
    /// Returns <see cref="SeqPacketStatus.WouldBlock"/> on <c>EAGAIN</c> without partial side effects.
    /// </summary>
    /// <param name="messageType">Application message type.</param>
    /// <param name="correlationId">Correlation/transfer identifier.</param>
    /// <param name="payload">Payload bytes (must not exceed <see cref="MaxPayloadBytes"/>).</param>
    /// <param name="fds">Optional descriptors to send via <c>SCM_RIGHTS</c>.</param>
    /// <param name="flags">Optional protocol flags.</param>
    /// <param name="error">Receives the Linux errno when <see cref="SeqPacketStatus.TransportError"/> is returned.</param>
    /// <returns>The send operation status.</returns>
    public SeqPacketStatus TrySend(
        ushort messageType,
        ulong correlationId,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<BorrowedFd> fds,
        uint flags,
        out LinuxError error)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        error = LinuxError.None;

        if (payload.Length > MaxPayloadBytes || fds.Length > MaxFdsPerMessage)
        {
            error = LinuxError.MessageTooLong;
            return SeqPacketStatus.InvalidMessage;
        }

        int totalLength = SeqPacketHeader.SerializedSize + payload.Length;
        byte[]? rented = totalLength > 1024 ? ArrayPool<byte>.Shared.Rent(totalLength) : null;
        try
        {
            Span<byte> frame = rented is not null ? rented.AsSpan(0, totalLength) : stackalloc byte[totalLength];

            var header = new SeqPacketHeader(
                SeqPacketHeader.CurrentVersion,
                messageType,
                flags,
                (uint)payload.Length,
                correlationId,
                (ushort)fds.Length);
            header.Write(frame);
            payload.CopyTo(frame.Slice(SeqPacketHeader.SerializedSize));

            LinuxResult<int> res = _transport.Send(frame, fds, MsgFlags.DontWait | MsgFlags.NoSignal);
            if (res.IsError)
            {
                error = res.Error;
                if (error == LinuxError.TryAgain)
                {
                    return SeqPacketStatus.WouldBlock;
                }

                if (error == LinuxError.BrokenPipe || error == LinuxError.ConnectionReset || error == LinuxError.NotConnected)
                {
                    return SeqPacketStatus.PeerClosed;
                }

                return SeqPacketStatus.TransportError;
            }

            if (res.Value != totalLength)
            {
                error = LinuxError.ProtocolError;
                return SeqPacketStatus.InvalidMessage;
            }

            return SeqPacketStatus.Ok;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    /// <summary>
    /// Receives and validates a single framed packet using nonblocking <c>MSG_DONTWAIT | MSG_CMSG_CLOEXEC</c>.
    /// Guarantees that ALL received file descriptors are closed on every error, rejection, or cancellation path.
    /// </summary>
    /// <param name="message">Receives the validated <see cref="SeqPacketMessage"/> when <see cref="SeqPacketStatus.Ok"/> is returned.</param>
    /// <param name="error">Receives any underlying <see cref="LinuxError"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token checked before and after reception.</param>
    /// <returns>The receive operation status.</returns>
    public SeqPacketStatus TryReceive(
        out SeqPacketMessage? message,
        out LinuxError error,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        message = null;
        error = LinuxError.None;

        if (cancellationToken.IsCancellationRequested)
        {
            return SeqPacketStatus.Canceled;
        }

        int maxPacketBytes = SeqPacketHeader.SerializedSize + MaxPayloadBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxPacketBytes);
        try
        {
            LinuxResult<SeqPacketRawReceive> rawResult = _transport.Receive(buffer.AsSpan(0, maxPacketBytes), MaxFdsPerMessage, MsgFlags.DontWait | MsgFlags.CmsgCloExec);

            if (rawResult.IsError)
            {
                error = rawResult.Error;
                if (error == LinuxError.TryAgain)
                {
                    return SeqPacketStatus.WouldBlock;
                }

                if (error == LinuxError.ConnectionReset || error == LinuxError.NotConnected)
                {
                    return SeqPacketStatus.PeerClosed;
                }

                if (error == LinuxError.MessageTooLong || error == LinuxError.BadMessage)
                {
                    return SeqPacketStatus.InvalidMessage;
                }

                return SeqPacketStatus.TransportError;
            }

            using SeqPacketRawReceive received = rawResult.Value;

            // If canceled while receiving, dispose all received FDs immediately via `using`.
            if (cancellationToken.IsCancellationRequested)
            {
                return SeqPacketStatus.Canceled;
            }

            // Reject truncation or control truncation immediately; `using` closes all received FDs.
            if ((received.Flags & (MsgFlags.Trunc | MsgFlags.ControlTrunc)) != 0)
            {
                error = LinuxError.MessageTooLong;
                return SeqPacketStatus.InvalidMessage;
            }

            // SOCK_SEQPACKET returns 0 bytes with no FDs on clean peer close.
            if (received.BytesReceived == 0 && received.ReceivedFds.Length == 0)
            {
                return SeqPacketStatus.PeerClosed;
            }

            if (received.BytesReceived < SeqPacketHeader.SerializedSize || received.BytesReceived > maxPacketBytes)
            {
                error = LinuxError.BadMessage;
                return SeqPacketStatus.InvalidMessage;
            }

            if (!SeqPacketHeader.TryRead(buffer.AsSpan(0, received.BytesReceived), MaxPayloadBytes, MaxFdsPerMessage, out SeqPacketHeader header))
            {
                error = LinuxError.BadMessage;
                return SeqPacketStatus.InvalidMessage;
            }

            int actualPayloadLength = received.BytesReceived - SeqPacketHeader.SerializedSize;
            if (actualPayloadLength != (int)header.PayloadLength)
            {
                error = LinuxError.BadMessage;
                return SeqPacketStatus.InvalidMessage;
            }

            if (received.ReceivedFds.Length != header.ExpectedFdCount)
            {
                error = LinuxError.BadMessage;
                return SeqPacketStatus.InvalidMessage;
            }

            byte[] payloadCopy = actualPayloadLength == 0
                ? []
                : buffer.AsSpan(SeqPacketHeader.SerializedSize, actualPayloadLength).ToArray();

            // Allocate the message before transferring ownership, so construction failure
            // still closes the descriptors through received.Dispose().
            message = new SeqPacketMessage(header, payloadCopy, received.ReceivedFds);
            received.TakeFds();
            return SeqPacketStatus.Ok;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Retrieves kernel peer credentials (<c>SO_PEERCRED</c>) from the underlying socket.
    /// </summary>
    public LinuxResult<UCred> GetPeerCredentials()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _transport.GetPeerCredentials();
    }

    /// <summary>
    /// Verifies that the socket's kernel peer credentials match <paramref name="expectedUid"/>,
    /// <paramref name="expectedGid"/>, and optionally <paramref name="expectedPid"/>.
    /// </summary>
    /// <param name="expectedUid">Expected peer UID.</param>
    /// <param name="expectedGid">Expected peer GID.</param>
    /// <param name="expectedPid">Optional expected peer PID (pass <see langword="null"/> to skip PID check).</param>
    /// <param name="actualCredentials">Receives the queried credentials when the query succeeded.</param>
    /// <returns><see langword="true"/> if credentials were retrieved and matched; otherwise <see langword="false"/>.</returns>
    public bool VerifyPeerCredentials(uint expectedUid, uint expectedGid, int? expectedPid, out UCred actualCredentials)
    {
        actualCredentials = default;
        var res = GetPeerCredentials();
        if (res.IsError)
        {
            return false;
        }

        actualCredentials = res.Value;
        if (actualCredentials.Uid != expectedUid || actualCredentials.Gid != expectedGid)
        {
            return false;
        }

        if (expectedPid.HasValue && actualCredentials.Pid != expectedPid.Value)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transport.Dispose();
    }
}
