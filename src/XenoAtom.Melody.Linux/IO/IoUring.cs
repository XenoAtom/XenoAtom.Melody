using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Setup flags for <c>io_uring_setup(2)</c> (<c>IORING_SETUP_*</c>).
/// </summary>
[Flags]
public enum IoUringSetupFlags : uint
{
    /// <summary>Default setup flags.</summary>
    None = 0,
    /// <summary>Perform busy-waiting for I/O completion (<c>IORING_SETUP_IOPOLL</c>).</summary>
    IoPoll = 1u << 0,
    /// <summary>Enable kernel-side submission queue polling thread (<c>IORING_SETUP_SQPOLL</c>).</summary>
    SqPoll = 1u << 1,
    /// <summary>Pin SQPOLL thread to specified CPU (<c>IORING_SETUP_SQ_AFF</c>).</summary>
    SqAff = 1u << 2,
    /// <summary>Specify custom CQ size in <see cref="IoUringParams.CqEntries"/> (<c>IORING_SETUP_CQSIZE</c>).</summary>
    CqSize = 1u << 3,
    /// <summary>Clamp requested SQ/CQ sizes instead of returning <c>EINVAL</c> (<c>IORING_SETUP_CLAMP</c>).</summary>
    Clamp = 1u << 4,
    /// <summary>Start ring disabled so restrictions can be registered before enabling (<c>IORING_SETUP_R_DISABLED</c>).</summary>
    RegisterDisabled = 1u << 6,
    /// <summary>Continue submitting SQEs after an inline error (<c>IORING_SETUP_SUBMIT_ALL</c>).</summary>
    SubmitAll = 1u << 7,
    /// <summary>Cooperative task work execution (<c>IORING_SETUP_COOP_TASKRUN</c>).</summary>
    CoopTaskRun = 1u << 8,
    /// <summary>Single issuer optimization (<c>IORING_SETUP_SINGLE_ISSUER</c>).</summary>
    SingleIssuer = 1u << 12,
    /// <summary>Defer task work until <c>io_uring_enter</c> (<c>IORING_SETUP_DEFER_TASKRUN</c>).</summary>
    DeferTaskRun = 1u << 13,
}

/// <summary>
/// Feature bits reported in <see cref="IoUringParams.Features"/> (<c>IORING_FEAT_*</c>).
/// </summary>
[Flags]
public enum IoUringFeatures : uint
{
    /// <summary>No feature bits reported.</summary>
    None = 0,
    /// <summary>SQ and CQ rings can be mapped in a single <c>mmap</c> call (<c>IORING_FEAT_SINGLE_MMAP</c>).</summary>
    SingleMmap = 1u << 0,
    /// <summary>CQEs are never dropped silently on overflow (<c>IORING_FEAT_NODROP</c>).</summary>
    NoDrop = 1u << 1,
    /// <summary>Kernel reads all SQE data synchronously during submission (<c>IORING_FEAT_SUBMIT_STABLE</c>).</summary>
    SubmitStable = 1u << 2,
    /// <summary>Relative offset <c>-1</c> uses current file position (<c>IORING_FEAT_RW_CUR_POS</c>).</summary>
    RwCurPos = 1u << 3,
    /// <summary>Async workers inherit current personality (<c>IORING_FEAT_CUR_PERSONALITY</c>).</summary>
    CurPersonality = 1u << 4,
    /// <summary>Fast poll mechanism supported (<c>IORING_FEAT_FAST_POLL</c>).</summary>
    FastPoll = 1u << 5,
    /// <summary>32-bit poll events supported (<c>IORING_FEAT_POLL_32BITS</c>).</summary>
    Poll32Bits = 1u << 6,
    /// <summary>Fixed buffer/file registration tags supported (<c>IORING_FEAT_RSRC_TAGS</c>).</summary>
    RsrcTags = 1u << 10,
}

/// <summary>
/// Flags for <c>io_uring_enter(2)</c> (<c>IORING_ENTER_*</c>).
/// </summary>
[Flags]
public enum IoUringEnterFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Wait for at least <c>min_complete</c> completions (<c>IORING_ENTER_GETEVENTS</c>).</summary>
    GetEvents = 1u << 0,
    /// <summary>Wake sleeping SQPOLL kernel thread (<c>IORING_ENTER_SQ_WAKEUP</c>).</summary>
    SqWakeup = 1u << 1,
    /// <summary>Wait for SQ ring space (<c>IORING_ENTER_SQ_WAIT</c>).</summary>
    SqWait = 1u << 2,
    /// <summary>Extended argument pointer passed in <c>arg</c> (<c>IORING_ENTER_EXT_ARG</c>).</summary>
    ExtArg = 1u << 3,
}

/// <summary>
/// Registration opcodes for <c>io_uring_register(2)</c> (<c>IORING_REGISTER_*</c>).
/// </summary>
public enum IoUringRegisterOp : uint
{
    /// <summary>Register fixed I/O buffers (<c>IORING_REGISTER_BUFFERS</c>).</summary>
    RegisterBuffers = 0,
    /// <summary>Unregister fixed I/O buffers (<c>IORING_UNREGISTER_BUFFERS</c>).</summary>
    UnregisterBuffers = 1,
    /// <summary>Register fixed file descriptors (<c>IORING_REGISTER_FILES</c>).</summary>
    RegisterFiles = 2,
    /// <summary>Unregister fixed file descriptors (<c>IORING_UNREGISTER_FILES</c>).</summary>
    UnregisterFiles = 3,
    /// <summary>Register eventfd for completion notifications (<c>IORING_REGISTER_EVENTFD</c>).</summary>
    RegisterEventFd = 4,
    /// <summary>Unregister eventfd (<c>IORING_UNREGISTER_EVENTFD</c>).</summary>
    UnregisterEventFd = 5,
    /// <summary>Probe supported opcodes (<c>IORING_REGISTER_PROBE</c>).</summary>
    RegisterProbe = 8,
    /// <summary>Apply ring restrictions (<c>IORING_REGISTER_RESTRICTIONS</c>).</summary>
    RegisterRestrictions = 11,
    /// <summary>Enable a ring created with <see cref="IoUringSetupFlags.RegisterDisabled"/> (<c>IORING_REGISTER_ENABLE_RINGS</c>).</summary>
    EnableRings = 12,
}

/// <summary>
/// Common <c>io_uring</c> submission queue entry opcodes (<c>IORING_OP_*</c>).
/// </summary>
public enum IoUringOpcode : byte
{
    /// <summary>No-op (<c>IORING_OP_NOP</c>).</summary>
    Nop = 0,
    /// <summary>Vectored read (<c>IORING_OP_READV</c>).</summary>
    ReadV = 1,
    /// <summary>Vectored write (<c>IORING_OP_WRITEV</c>).</summary>
    WriteV = 2,
    /// <summary>Fsync (<c>IORING_OP_FSYNC</c>).</summary>
    Fsync = 3,
    /// <summary>Read using a registered fixed buffer (<c>IORING_OP_READ_FIXED</c>).</summary>
    ReadFixed = 4,
    /// <summary>Write using a registered fixed buffer (<c>IORING_OP_WRITE_FIXED</c>).</summary>
    WriteFixed = 5,
    /// <summary>Add poll request (<c>IORING_OP_POLL_ADD</c>).</summary>
    PollAdd = 6,
    /// <summary>Remove poll request (<c>IORING_OP_POLL_REMOVE</c>).</summary>
    PollRemove = 7,
    /// <summary>Relative/absolute timeout (<c>IORING_OP_TIMEOUT</c>).</summary>
    Timeout = 11,
    /// <summary>Cancel an in-flight request (<c>IORING_OP_ASYNC_CANCEL</c>).</summary>
    AsyncCancel = 14,
    /// <summary>Close file descriptor (<c>IORING_OP_CLOSE</c>).</summary>
    Close = 19,
    /// <summary>Read into a single buffer (<c>IORING_OP_READ</c>).</summary>
    Read = 22,
    /// <summary>Write from a single buffer (<c>IORING_OP_WRITE</c>).</summary>
    Write = 23,
    /// <summary>Open file via <c>openat2</c> (<c>IORING_OP_OPENAT2</c>).</summary>
    OpenAt2 = 28,
}

/// <summary>
/// Per-SQE flags (<c>IOSQE_*</c>).
/// </summary>
[Flags]
public enum IoUringSqeFlags : byte
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Use fixed file table index instead of raw FD (<c>IOSQE_FIXED_FILE</c>).</summary>
    FixedFile = 1 << 0,
    /// <summary>Wait for prior SQEs to complete before issuing (<c>IOSQE_IO_DRAIN</c>).</summary>
    IoDrain = 1 << 1,
    /// <summary>Link this SQE with the next SQE (<c>IOSQE_IO_LINK</c>).</summary>
    IoLink = 1 << 2,
    /// <summary>Hard-link this SQE with the next SQE (<c>IOSQE_IO_HARDLINK</c>).</summary>
    IoHardLink = 1 << 3,
    /// <summary>Force asynchronous execution (<c>IOSQE_ASYNC</c>).</summary>
    Async = 1 << 4,
}

/// <summary>
/// Linux kernel UAPI <c>struct io_sqring_offsets</c> (40 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoUringSqRingOffsets
{
    /// <summary>Byte offset of ring head (<c>head</c>).</summary>
    public uint Head;
    /// <summary>Byte offset of ring tail (<c>tail</c>).</summary>
    public uint Tail;
    /// <summary>Byte offset of ring mask (<c>ring_mask</c>).</summary>
    public uint RingMask;
    /// <summary>Byte offset of ring entry count (<c>ring_entries</c>).</summary>
    public uint RingEntries;
    /// <summary>Byte offset of SQ flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Byte offset of dropped SQE count (<c>dropped</c>).</summary>
    public uint Dropped;
    /// <summary>Byte offset of SQ indirection array (<c>array</c>).</summary>
    public uint Array;
    /// <summary>Reserved.</summary>
    public uint Resv1;
    /// <summary>User-supplied ring address when using <c>IORING_SETUP_NO_MMAP</c>.</summary>
    public ulong UserAddr;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_cqring_offsets</c> (40 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoUringCqRingOffsets
{
    /// <summary>Byte offset of ring head (<c>head</c>).</summary>
    public uint Head;
    /// <summary>Byte offset of ring tail (<c>tail</c>).</summary>
    public uint Tail;
    /// <summary>Byte offset of ring mask (<c>ring_mask</c>).</summary>
    public uint RingMask;
    /// <summary>Byte offset of ring entry count (<c>ring_entries</c>).</summary>
    public uint RingEntries;
    /// <summary>Byte offset of CQ overflow count (<c>overflow</c>).</summary>
    public uint Overflow;
    /// <summary>Byte offset of CQE array (<c>cqes</c>).</summary>
    public uint Cqes;
    /// <summary>Byte offset of CQ flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Reserved.</summary>
    public uint Resv1;
    /// <summary>User-supplied ring address when using <c>IORING_SETUP_NO_MMAP</c>.</summary>
    public ulong UserAddr;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_uring_params</c> (120 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct IoUringParams
{
    /// <summary>Allocated SQ entries (<c>sq_entries</c>).</summary>
    public uint SqEntries;
    /// <summary>Requested/allocated CQ entries (<c>cq_entries</c>).</summary>
    public uint CqEntries;
    /// <summary>Setup flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>SQPOLL thread CPU affinity (<c>sq_thread_cpu</c>).</summary>
    public uint SqThreadCpu;
    /// <summary>SQPOLL thread idle timeout in milliseconds (<c>sq_thread_idle</c>).</summary>
    public uint SqThreadIdle;
    /// <summary>Supported kernel features bitmask (<c>features</c>).</summary>
    public uint Features;
    /// <summary>Existing ring FD for <c>IORING_SETUP_ATTACH_WQ</c> (<c>wq_fd</c>).</summary>
    public uint WqFd;
    private fixed uint _resv[3];
    /// <summary>Submission queue ring offsets (<c>sq_off</c>).</summary>
    public IoUringSqRingOffsets SqOff;
    /// <summary>Completion queue ring offsets (<c>cq_off</c>).</summary>
    public IoUringCqRingOffsets CqOff;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_uring_sqe</c> (64 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoUringSqe
{
    /// <summary>Operation code (<c>opcode</c>).</summary>
    public IoUringOpcode Opcode;
    /// <summary>Per-SQE flags (<c>flags</c>).</summary>
    public IoUringSqeFlags Flags;
    /// <summary>I/O priority (<c>ioprio</c>).</summary>
    public ushort IoPrio;
    /// <summary>Target file descriptor or fixed file index (<c>fd</c>).</summary>
    public int Fd;
    /// <summary>File offset or secondary address (<c>off</c> / <c>addr2</c>).</summary>
    public ulong Off;
    /// <summary>Buffer pointer or primary address (<c>addr</c>).</summary>
    public ulong Addr;
    /// <summary>Buffer length or iovec count (<c>len</c>).</summary>
    public uint Len;
    /// <summary>Operation-specific flags (<c>rw_flags</c>, <c>cancel_flags</c>, <c>fsync_flags</c>, etc.).</summary>
    public uint OpFlags;
    /// <summary>Opaque user token copied into the matching <see cref="IoUringCqe"/> (<c>user_data</c>).</summary>
    public ulong UserData;
    /// <summary>Fixed buffer index or buffer group (<c>buf_index</c> / <c>buf_group</c>).</summary>
    public ushort BufIndex;
    /// <summary>Registered personality ID (<c>personality</c>).</summary>
    public ushort Personality;
    /// <summary>Splice FD / fixed file index / option length (<c>splice_fd_in</c> / <c>file_index</c>).</summary>
    public int SpliceFdIn;
    /// <summary>Extended address 3 or option value (<c>addr3</c>).</summary>
    public ulong Addr3;
    /// <summary>Reserved padding (<c>__pad2</c>).</summary>
    public ulong Pad2;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_uring_cqe</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoUringCqe
{
    /// <summary>User token supplied in <see cref="IoUringSqe.UserData"/> (<c>user_data</c>).</summary>
    public ulong UserData;
    /// <summary>Result of the operation (&gt;= 0 or negative errno) (<c>res</c>).</summary>
    public int Res;
    /// <summary>Completion flags (<c>flags</c>).</summary>
    public uint Flags;

    /// <summary>Gets a value indicating whether <see cref="Res"/> indicates a kernel error.</summary>
    public readonly bool IsError => Res < 0;

    /// <summary>Gets the positive <see cref="LinuxError"/> when <see cref="IsError"/> is <see langword="true"/>.</summary>
    public readonly LinuxError Error => Res < 0 ? new LinuxError(-Res) : LinuxError.None;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_uring_probe_op</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoUringProbeOp
{
    /// <summary>Opcode index (<c>op</c>).</summary>
    public byte Op;
    /// <summary>Reserved.</summary>
    public byte Resv;
    /// <summary>Flags (<c>IO_URING_OP_SUPPORTED = 1</c>).</summary>
    public ushort Flags;
    /// <summary>Reserved.</summary>
    public uint Resv2;

    /// <summary>Gets a value indicating whether the opcode is supported by the running kernel.</summary>
    public readonly bool IsSupported => (Flags & 1) != 0;
}

/// <summary>
/// Linux kernel UAPI <c>struct io_uring_probe</c> header (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct IoUringProbeHeader
{
    /// <summary>Last opcode supported by the kernel (<c>last_op</c>).</summary>
    public byte LastOp;
    /// <summary>Number of <see cref="IoUringProbeOp"/> entries following this header (<c>ops_len</c>).</summary>
    public byte OpsLen;
    /// <summary>Reserved.</summary>
    public ushort Resv;
    private fixed uint _resv2[3];
}

/// <summary>
/// Pure C# Linux <c>io_uring</c> SQ/CQ ring implementation with explicit acquire/release ordering
/// for both <c>x86_64</c> and <c>aarch64</c>, feature/opcode probing, fixed resource registration,
/// cancellation, and safe fallback when <c>io_uring</c> is unavailable.
/// </summary>
/// <remarks>
/// Instance operations, including disposal, must not overlap; overlapping calls throw
/// <see cref="InvalidOperationException"/> instead of racing unmapped memory.
/// Raw SQEs do not transfer ownership of buffers or descriptors. Drain terminal completions
/// (not just cancellation acknowledgements) before releasing their resources or disposing the ring.
/// Closing a ring is not a synchronous kernel cancellation barrier.
/// </remarks>
public sealed unsafe class IoUring : IDisposable
{
    private const long IoringOffSqRing = 0;
    private const long IoringOffCqRing = 0x8000000L;
    private const long IoringOffSqes = 0x10000000L;
    private const uint IoringSqNeedWakeup = 1u << 0;
    private const uint IoringSqCqOverflow = 1u << 1;
    private const uint IoringSqTaskRun = 1u << 2;

    private OwnedFd? _ringFd;
    private nint _sqRingPtr;
    private nuint _sqRingSize;
    private nint _cqRingPtr;
    private nuint _cqRingSize;
    private bool _singleMmap;
    private nint _sqesPtr;
    private nuint _sqesSize;

    private uint* _sqHead;
    private uint* _sqTail;
    private uint* _sqFlags;
    private uint* _sqDropped;
    private uint* _sqArray;
    private uint _sqMask;
    private uint _sqEntries;
    private uint _sqPendingHead;
    private uint _sqPendingTail;

    private uint* _cqHead;
    private uint* _cqTail;
    private uint* _cqOverflow;
    private IoUringCqe* _cqes;
    private uint _cqMask;
    private uint _cqEntries;

    private int _disposed;
    private int _active;

    private IoUring(
        OwnedFd ringFd,
        in IoUringParams @params,
        nint sqRingPtr,
        nuint sqRingSize,
        nint cqRingPtr,
        nuint cqRingSize,
        bool singleMmap,
        nint sqesPtr,
        nuint sqesSize)
    {
        _ringFd = ringFd;
        Features = (IoUringFeatures)@params.Features;
        SetupFlags = (IoUringSetupFlags)@params.Flags;
        _sqRingPtr = sqRingPtr;
        _sqRingSize = sqRingSize;
        _cqRingPtr = cqRingPtr;
        _cqRingSize = cqRingSize;
        _singleMmap = singleMmap;
        _sqesPtr = sqesPtr;
        _sqesSize = sqesSize;

        byte* sqBase = (byte*)sqRingPtr;
        _sqHead = (uint*)(sqBase + @params.SqOff.Head);
        _sqTail = (uint*)(sqBase + @params.SqOff.Tail);
        _sqMask = *(uint*)(sqBase + @params.SqOff.RingMask);
        _sqEntries = *(uint*)(sqBase + @params.SqOff.RingEntries);
        _sqFlags = (uint*)(sqBase + @params.SqOff.Flags);
        _sqDropped = (uint*)(sqBase + @params.SqOff.Dropped);
        _sqArray = (uint*)(sqBase + @params.SqOff.Array);
        _sqPendingHead = Volatile.Read(ref *_sqTail);
        _sqPendingTail = _sqPendingHead;

        byte* cqBase = (byte*)cqRingPtr;
        _cqHead = (uint*)(cqBase + @params.CqOff.Head);
        _cqTail = (uint*)(cqBase + @params.CqOff.Tail);
        _cqMask = *(uint*)(cqBase + @params.CqOff.RingMask);
        _cqEntries = *(uint*)(cqBase + @params.CqOff.RingEntries);
        _cqOverflow = (uint*)(cqBase + @params.CqOff.Overflow);
        _cqes = (IoUringCqe*)(cqBase + @params.CqOff.Cqes);
    }

    /// <summary>Gets the feature flags reported by the kernel during ring creation.</summary>
    public IoUringFeatures Features { get; }

    /// <summary>Gets the setup flags active on this ring.</summary>
    public IoUringSetupFlags SetupFlags { get; }

    /// <summary>Gets the number of submission queue entries.</summary>
    public uint SubmissionQueueEntries => _sqEntries;

    /// <summary>Gets the number of completion queue entries.</summary>
    public uint CompletionQueueEntries => _cqEntries;

    /// <summary>Gets the number of locally queued SQEs not yet published to the kernel.</summary>
    public uint UnsubmittedCount
    {
        get { using var operation = EnterOperation(); return unchecked(_sqPendingTail - _sqPendingHead); }
    }

    /// <summary>Gets a value indicating whether the completion queue currently has kernel-buffered overflow entries.</summary>
    public bool HasCompletionOverflow
    {
        get { using var operation = EnterOperation(); return (Volatile.Read(ref *_sqFlags) & IoringSqCqOverflow) != 0; }
    }

    /// <summary>Gets the cumulative count of dropped SQEs reported by the kernel.</summary>
    public uint DroppedSubmissions
    {
        get { using var operation = EnterOperation(); return Volatile.Read(ref *_sqDropped); }
    }

    /// <summary>Gets the cumulative count of CQ overflows reported by the kernel.</summary>
    public uint CompletionOverflows
    {
        get { using var operation = EnterOperation(); return Volatile.Read(ref *_cqOverflow); }
    }

    /// <summary>
    /// Low-level wrapper for <c>io_uring_setup(2)</c>.
    /// </summary>
    public static LinuxResult<OwnedFd> SetupRaw(uint entries, ref IoUringParams @params)
    {
        fixed (IoUringParams* p = &@params)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.IoUringSetup, (nint)entries, (nint)p);
            return LinuxError.TryGetError(raw, out var err)
                ? err
                : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
        }
    }

    /// <summary>
    /// Low-level wrapper for <c>io_uring_enter(2)</c>.
    /// </summary>
    public static LinuxResult<int> EnterRaw(
        BorrowedFd ringFd,
        uint toSubmit,
        uint minComplete,
        IoUringEnterFlags flags,
        nint sigOrExtArg = 0,
        nuint size = 0)
    {
        nint raw = LinuxSyscall.Syscall6(
            LinuxSyscallId.IoUringEnter,
            ringFd.RawFd,
            (nint)toSubmit,
            (nint)minComplete,
            (nint)(uint)flags,
            sigOrExtArg,
            (nint)size);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<int>.Success((int)raw);
    }

    /// <summary>
    /// Low-level wrapper for <c>io_uring_register(2)</c>.
    /// </summary>
    public static LinuxResult<int> RegisterRaw(BorrowedFd ringFd, IoUringRegisterOp opcode, nint arg, uint nrArgs)
    {
        nint raw = LinuxSyscall.Syscall4(
            LinuxSyscallId.IoUringRegister,
            ringFd.RawFd,
            (nint)(uint)opcode,
            arg,
            (nint)nrArgs);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<int>.Success((int)raw);
    }

    /// <summary>
    /// Creates and maps a new <see cref="IoUring"/> instance. Returns a <see cref="LinuxError"/> (for example,
    /// <see cref="LinuxError.FunctionNotImplemented"/> or <see cref="LinuxError.OperationNotPermitted"/>) when
    /// <c>io_uring</c> is unavailable so callers can cleanly fall back to <see cref="Epoll"/>.
    /// </summary>
    /// <param name="entries">Requested SQ entry count (rounded up by the kernel to a power of two).</param>
    /// <param name="flags">Optional <c>IORING_SETUP_*</c> flags.</param>
    /// <returns>An initialized <see cref="IoUring"/> or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<IoUring> TryCreate(uint entries = 64, IoUringSetupFlags flags = IoUringSetupFlags.None)
    {
        const IoUringSetupFlags supported = IoUringSetupFlags.IoPoll | IoUringSetupFlags.SqPoll |
            IoUringSetupFlags.SqAff | IoUringSetupFlags.Clamp | IoUringSetupFlags.RegisterDisabled |
            IoUringSetupFlags.SubmitAll | IoUringSetupFlags.CoopTaskRun |
            IoUringSetupFlags.SingleIssuer | IoUringSetupFlags.DeferTaskRun;
        // Other modes can change SQE/CQE sizes, remove the SQ array or disable mmap.
        // CqSize requires a parameter that this convenience factory does not accept.
        if (entries == 0 || (flags & ~supported) != 0)
        {
            return LinuxError.InvalidArgument;
        }

        var @params = new IoUringParams { Flags = (uint)flags };
        var setupRes = SetupRaw(entries, ref @params);
        if (setupRes.IsError)
        {
            return setupRes.Error;
        }

        OwnedFd ringFd = setupRes.Value;
        nint sqRingPtr = 0;
        nuint sqRingSize = 0;
        nint cqRingPtr = 0;
        nuint cqRingSize = 0;
        nint sqesPtr = 0;
        nuint sqesSize = 0;
        bool singleMmap = ((IoUringFeatures)@params.Features & IoUringFeatures.SingleMmap) != 0;

        try
        {
            using var lease = ringFd.Borrow();

            sqRingSize = (nuint)(@params.SqOff.Array + (@params.SqEntries * (uint)sizeof(uint)));
            cqRingSize = (nuint)(@params.CqOff.Cqes + (@params.CqEntries * (uint)sizeof(IoUringCqe)));

            if (singleMmap)
            {
                if (cqRingSize > sqRingSize)
                {
                    sqRingSize = cqRingSize;
                }

                cqRingSize = sqRingSize;
            }

            var sqMap = LinuxIO.Mmap(
                0,
                sqRingSize,
                MemoryProtection.Read | MemoryProtection.Write,
                MemoryMapFlags.Shared | MemoryMapFlags.Populate,
                lease.Fd,
                IoringOffSqRing);
            if (sqMap.IsError)
            {
                ringFd.Dispose();
                return sqMap.Error;
            }

            sqRingPtr = sqMap.Value;

            if (singleMmap)
            {
                cqRingPtr = sqRingPtr;
            }
            else
            {
                var cqMap = LinuxIO.Mmap(
                    0,
                    cqRingSize,
                    MemoryProtection.Read | MemoryProtection.Write,
                    MemoryMapFlags.Shared | MemoryMapFlags.Populate,
                    lease.Fd,
                    IoringOffCqRing);
                if (cqMap.IsError)
                {
                    _ = LinuxIO.Munmap(sqRingPtr, sqRingSize);
                    ringFd.Dispose();
                    return cqMap.Error;
                }

                cqRingPtr = cqMap.Value;
            }

            sqesSize = (nuint)(@params.SqEntries * (uint)sizeof(IoUringSqe));
            var sqesMap = LinuxIO.Mmap(
                0,
                sqesSize,
                MemoryProtection.Read | MemoryProtection.Write,
                MemoryMapFlags.Shared | MemoryMapFlags.Populate,
                lease.Fd,
                IoringOffSqes);
            if (sqesMap.IsError)
            {
                if (!singleMmap && cqRingPtr != 0)
                {
                    _ = LinuxIO.Munmap(cqRingPtr, cqRingSize);
                }

                _ = LinuxIO.Munmap(sqRingPtr, sqRingSize);
                ringFd.Dispose();
                return sqesMap.Error;
            }

            sqesPtr = sqesMap.Value;

            return LinuxResult<IoUring>.Success(new IoUring(
                ringFd,
                in @params,
                sqRingPtr,
                sqRingSize,
                cqRingPtr,
                cqRingSize,
                singleMmap,
                sqesPtr,
                sqesSize));
        }
        catch
        {
            if (sqesPtr != 0) _ = LinuxIO.Munmap(sqesPtr, sqesSize);
            if (!singleMmap && cqRingPtr != 0) _ = LinuxIO.Munmap(cqRingPtr, cqRingSize);
            if (sqRingPtr != 0) _ = LinuxIO.Munmap(sqRingPtr, sqRingSize);
            ringFd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Probes whether the running kernel supports the specified <see cref="IoUringOpcode"/> on this ring.
    /// </summary>
    public LinuxResult<bool> ProbeOpcode(IoUringOpcode opcode)
    {
        using var operation = EnterOperation();
        int opsLen = (int)opcode + 1;
        int totalBytes = sizeof(IoUringProbeHeader) + (opsLen * sizeof(IoUringProbeOp));
        byte[] buffer = new byte[totalBytes];

        using var lease = _ringFd!.Borrow();
        fixed (byte* pBuf = buffer)
        {
            var res = RegisterRaw(lease.Fd, IoUringRegisterOp.RegisterProbe, (nint)pBuf, (uint)opsLen);
            if (res.IsError)
            {
                return res.Error;
            }

            var header = *(IoUringProbeHeader*)pBuf;
            if ((byte)opcode > header.LastOp || (byte)opcode >= header.OpsLen)
            {
                return LinuxResult<bool>.Success(false);
            }

            var ops = (IoUringProbeOp*)(pBuf + sizeof(IoUringProbeHeader));
            return LinuxResult<bool>.Success(ops[(int)opcode].IsSupported);
        }
    }

    /// <summary>
    /// Registers pinned native buffers for fixed-buffer I/O (<c>IORING_REGISTER_BUFFERS</c>).
    /// Callers must keep memory pinned until every operation using it has terminally completed
    /// and <see cref="UnregisterBuffers"/> has succeeded. <see cref="Dispose"/> is not a completion barrier.
    /// </summary>
    public LinuxResult RegisterBuffers(ReadOnlySpan<IoVec> buffers)
    {
        using var operation = EnterOperation();
        if (buffers.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        using var lease = _ringFd!.Borrow();
        fixed (IoVec* pVecs = buffers)
        {
            var res = RegisterRaw(lease.Fd, IoUringRegisterOp.RegisterBuffers, (nint)pVecs, (uint)buffers.Length);
            return res.IsError ? res.Error : LinuxResult.Success;
        }
    }

    /// <summary>Unregisters previously registered fixed buffers.</summary>
    public LinuxResult UnregisterBuffers()
    {
        using var operation = EnterOperation();
        using var lease = _ringFd!.Borrow();
        var res = RegisterRaw(lease.Fd, IoUringRegisterOp.UnregisterBuffers, 0, 0);
        return res.IsError ? res.Error : LinuxResult.Success;
    }

    /// <summary>
    /// Registers a fixed file descriptor table (<c>IORING_REGISTER_FILES</c>).
    /// Callers must lease each raw descriptor for the duration of this call. On success
    /// the kernel owns its own references until unregistration and pending operations finish.
    /// </summary>
    public LinuxResult RegisterFiles(ReadOnlySpan<int> fileDescriptors)
    {
        using var operation = EnterOperation();
        if (fileDescriptors.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        using var lease = _ringFd!.Borrow();
        fixed (int* pFds = fileDescriptors)
        {
            var res = RegisterRaw(lease.Fd, IoUringRegisterOp.RegisterFiles, (nint)pFds, (uint)fileDescriptors.Length);
            return res.IsError ? res.Error : LinuxResult.Success;
        }
    }

    /// <summary>Unregisters previously registered fixed file descriptors.</summary>
    public LinuxResult UnregisterFiles()
    {
        using var operation = EnterOperation();
        using var lease = _ringFd!.Borrow();
        var res = RegisterRaw(lease.Fd, IoUringRegisterOp.UnregisterFiles, 0, 0);
        return res.IsError ? res.Error : LinuxResult.Success;
    }

    /// <summary>
    /// Attempts to enqueue a raw <see cref="IoUringSqe"/> into the submission queue.
    /// Returns <see langword="false"/> if the submission queue is currently full (backpressure).
    /// </summary>
    public bool TryQueueSqe(in IoUringSqe sqe)
    {
        using var operation = EnterOperation();

        // Acquire load of SQ head ensures kernel consumption is observed before reusing the SQE slot.
        uint head = Volatile.Read(ref *_sqHead);
        uint next = unchecked(_sqPendingTail + 1);
        if (unchecked(next - head) > _sqEntries)
        {
            return false;
        }

        uint index = _sqPendingTail & _sqMask;
        ((IoUringSqe*)_sqesPtr)[index] = sqe;
        _sqArray[index] = index;
        _sqPendingTail = next;
        return true;
    }

    /// <summary>Enqueues an <c>IORING_OP_NOP</c> request.</summary>
    public bool TryQueueNop(ulong userData) =>
        TryQueueSqe(new IoUringSqe
        {
            Opcode = IoUringOpcode.Nop,
            Fd = -1,
            UserData = userData,
        });

    /// <summary>
    /// Enqueues an <c>IORING_OP_READ</c> request. The caller MUST keep <paramref name="pinnedBuffer"/> pinned
    /// and the file descriptor alive until the terminal CQE is observed.
    /// </summary>
    public bool TryQueueRead(BorrowedFd fd, nint pinnedBuffer, uint length, ulong offset, ulong userData) =>
        TryQueueSqe(new IoUringSqe
        {
            Opcode = IoUringOpcode.Read,
            Fd = fd.RawFd,
            Addr = (ulong)pinnedBuffer,
            Len = length,
            Off = offset,
            UserData = userData,
        });

    /// <summary>
    /// Enqueues an <c>IORING_OP_WRITE</c> request. The caller MUST keep <paramref name="pinnedBuffer"/> pinned
    /// and the file descriptor alive until the terminal CQE is observed.
    /// </summary>
    public bool TryQueueWrite(BorrowedFd fd, nint pinnedBuffer, uint length, ulong offset, ulong userData) =>
        TryQueueSqe(new IoUringSqe
        {
            Opcode = IoUringOpcode.Write,
            Fd = fd.RawFd,
            Addr = (ulong)pinnedBuffer,
            Len = length,
            Off = offset,
            UserData = userData,
        });

    /// <summary>
    /// Enqueues an <c>IORING_OP_ASYNC_CANCEL</c> request targeting <paramref name="targetUserData"/>.
    /// </summary>
    public bool TryQueueAsyncCancel(ulong targetUserData, ulong cancelUserData, uint cancelFlags = 0) =>
        TryQueueSqe(new IoUringSqe
        {
            Opcode = IoUringOpcode.AsyncCancel,
            Fd = -1,
            Addr = targetUserData,
            OpFlags = cancelFlags,
            UserData = cancelUserData,
        });

    /// <summary>
    /// Publishes all queued SQEs with release memory ordering (safe on <c>aarch64</c> and <c>x86_64</c>)
    /// and submits them to the kernel via <c>io_uring_enter(2)</c>.
    /// </summary>
    /// <param name="minComplete">Optional minimum number of completions to wait for (<c>0</c> = submit only).</param>
    /// <returns>The enter result, or the pending submission count when SQPOLL needs no syscall.
    /// SQPOLL consumption is asynchronous; use CQEs to observe completion.</returns>
    public LinuxResult<int> SubmitAndWait(uint minComplete = 0)
    {
        using var operation = EnterOperation();
        if (minComplete > _cqEntries) return LinuxError.InvalidArgument;

        uint toSubmit = PublishSubmissions();
        IoUringEnterFlags enterFlags = IoUringEnterFlags.None;
        bool sqPoll = (SetupFlags & IoUringSetupFlags.SqPoll) != 0;
        // Store/load barrier before observing ANY SQPOLL flags after publishing tail.
        if (sqPoll) Interlocked.MemoryBarrier();
        uint sqFlags = Volatile.Read(ref *_sqFlags);

        if (minComplete > 0 || (sqFlags & (IoringSqCqOverflow | IoringSqTaskRun)) != 0)
        {
            enterFlags |= IoUringEnterFlags.GetEvents;
        }

        if (sqPoll)
        {
            if ((sqFlags & IoringSqNeedWakeup) != 0)
            {
                enterFlags |= IoUringEnterFlags.SqWakeup;
            }
            else if (enterFlags == IoUringEnterFlags.None)
            {
                return LinuxResult<int>.Success((int)toSubmit);
            }
        }

        if (toSubmit == 0 && minComplete == 0 && enterFlags == IoUringEnterFlags.None)
        {
            return LinuxResult<int>.Success(0);
        }

        using var lease = _ringFd!.Borrow();
        return EnterRaw(lease.Fd, toSubmit, minComplete, enterFlags);
    }

    /// <summary>
    /// Attempts to dequeue a single completion queue entry using acquire/release ordering.
    /// </summary>
    /// <param name="cqe">Receives the dequeued completion entry when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if a completion was available; otherwise <see langword="false"/>.</returns>
    public bool TryDequeueCompletion(out IoUringCqe cqe)
    {
        using var operation = EnterOperation();

        uint head = *_cqHead;
        // Acquire load of CQ tail guarantees CQE payload writes by the kernel are visible before reading (ARM64).
        uint tail = Volatile.Read(ref *_cqTail);
        if (head == tail)
        {
            cqe = default;
            return false;
        }

        cqe = _cqes[head & _cqMask];

        // Release store of CQ head guarantees CQE reads complete before the kernel can reuse this slot (ARM64).
        Volatile.Write(ref *_cqHead, unchecked(head + 1));
        return true;
    }

    /// <summary>
    /// Drains up to <paramref name="destination"/> length completions into <paramref name="destination"/> in a single head update.
    /// </summary>
    public int DequeueCompletions(Span<IoUringCqe> destination)
    {
        using var operation = EnterOperation();
        if (destination.IsEmpty)
        {
            return 0;
        }

        uint head = *_cqHead;
        uint tail = Volatile.Read(ref *_cqTail);
        uint available = unchecked(tail - head);
        if (available == 0)
        {
            return 0;
        }

        int count = (int)Math.Min(available, (uint)destination.Length);
        for (int i = 0; i < count; i++)
        {
            destination[i] = _cqes[unchecked(head + (uint)i) & _cqMask];
        }

        Volatile.Write(ref *_cqHead, unchecked(head + (uint)count));
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint PublishSubmissions()
    {
        uint pending = unchecked(_sqPendingTail - _sqPendingHead);
        if (pending > 0)
        {
            // Release store of SQ tail guarantees all SQE & sq_array writes are visible before the kernel sees the new tail (ARM64).
            Volatile.Write(ref *_sqTail, _sqPendingTail);
            _sqPendingHead = _sqPendingTail;
        }

        // Published entries can remain unconsumed after a short/error return from enter.
        // Retry the entire outstanding range, not just entries published by this call.
        return unchecked(_sqPendingTail - Volatile.Read(ref *_sqHead));
    }

    private Operation EnterOperation()
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("IoUring operations, including disposal, must not overlap.");
        if (Volatile.Read(ref _disposed) != 0)
        {
            Volatile.Write(ref _active, 0);
            throw new ObjectDisposedException(nameof(IoUring));
        }
        return new Operation(this);
    }

    private readonly ref struct Operation(IoUring ring)
    {
        public void Dispose() => Volatile.Write(ref ring._active, 0);
    }

    /// <summary>Unmaps all SQ/CQ ring memory regions and closes the <c>io_uring</c> file descriptor.</summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        using var operation = EnterOperation();
        Volatile.Write(ref _disposed, 1);

        if (_sqesPtr != 0)
        {
            _ = LinuxIO.Munmap(_sqesPtr, _sqesSize);
            _sqesPtr = 0;
        }

        if (!_singleMmap && _cqRingPtr != 0)
        {
            _ = LinuxIO.Munmap(_cqRingPtr, _cqRingSize);
            _cqRingPtr = 0;
        }

        if (_sqRingPtr != 0)
        {
            _ = LinuxIO.Munmap(_sqRingPtr, _sqRingSize);
            _sqRingPtr = 0;
            if (_singleMmap)
            {
                _cqRingPtr = 0;
            }
        }

        _ringFd?.Dispose();
        _ringFd = null;
        GC.SuppressFinalize(this);
    }

    /// <summary>Finalizer ensuring ring mappings and descriptors are released.</summary>
    ~IoUring()
    {
        Dispose();
    }
}
