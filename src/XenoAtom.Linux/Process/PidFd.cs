using System.Runtime.InteropServices;

namespace XenoAtom.Linux.Process;

/// <summary>
/// Flags for <c>pidfd_open(2)</c>.
/// </summary>
[Flags]
public enum PidFdOpenFlags : uint
{
    /// <summary>No flags (kernel automatically sets <c>O_CLOEXEC</c> on pidfds).</summary>
    None = 0,
    /// <summary>Return a non-blocking pidfd (<c>PIDFD_NONBLOCK</c>).</summary>
    NonBlocking = 0x800u,
}

/// <summary>
/// Options bitmask for <c>waitid(2)</c>.
/// </summary>
[Flags]
public enum WaitIdOptions : int
{
    /// <summary>Wait for children that have terminated (<c>WEXITED</c>).</summary>
    Exited = 4,
    /// <summary>Wait for children stopped by signals (<c>WSTOPPED</c>).</summary>
    Stopped = 2,
    /// <summary>Wait for stopped children resumed by <c>SIGCONT</c> (<c>WCONTINUED</c>).</summary>
    Continued = 8,
    /// <summary>Return immediately if no child has changed state (<c>WNOHANG</c>).</summary>
    NoHang = 1,
    /// <summary>Leave the child in a waitable state (<c>WNOWAIT</c>).</summary>
    NoWait = 0x01000000,
}

/// <summary>
/// Signal code reported in <see cref="SigInfo.Code"/> for <c>SIGCHLD</c> wait results.
/// </summary>
public enum ChildWaitCode : int
{
    /// <summary>No waitable child state (for example with <see cref="WaitIdOptions.NoHang"/>).</summary>
    None = 0,
    /// <summary>Child exited normally (<c>CLD_EXITED</c>).</summary>
    Exited = 1,
    /// <summary>Child was killed by a signal (<c>CLD_KILLED</c>).</summary>
    Killed = 2,
    /// <summary>Child terminated abnormally and dumped core (<c>CLD_DUMPED</c>).</summary>
    Dumped = 3,
    /// <summary>Traced child trapped (<c>CLD_TRAPPED</c>).</summary>
    Trapped = 4,
    /// <summary>Child stopped by signal (<c>CLD_STOPPED</c>).</summary>
    Stopped = 5,
    /// <summary>Stopped child continued (<c>CLD_CONTINUED</c>).</summary>
    Continued = 6,
}

/// <summary>
/// Linux kernel UAPI <c>siginfo_t</c> (128 bytes, identical size on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
public unsafe struct SigInfo
{
    /// <summary>Signal number (<c>si_signo</c>).</summary>
    [FieldOffset(0)]
    public int SignalNumber;

    /// <summary>Errno value (<c>si_errno</c>).</summary>
    [FieldOffset(4)]
    public int ErrorNumber;

    /// <summary>Signal code (<c>si_code</c>).</summary>
    [FieldOffset(8)]
    public int Code;

    /// <summary>Sending / child process PID (<c>_sifields._sigchld._pid</c> at offset 16 on 64-bit Linux).</summary>
    [FieldOffset(16)]
    public int Pid;

    /// <summary>Real UID of sending / child process (<c>_uid</c> at offset 20).</summary>
    [FieldOffset(20)]
    public uint Uid;

    /// <summary>Exit value or terminating signal (<c>_status</c> at offset 24).</summary>
    [FieldOffset(24)]
    public int Status;

    // Anchors struct alignment to 8 bytes to match the 64-bit Linux kernel siginfo_t ABI on x86_64 and aarch64.
    [FieldOffset(120)]
    private readonly long _alignmentAnchor;

    /// <summary>Gets the child wait code interpretation of <see cref="Code"/>.</summary>
    public readonly ChildWaitCode ChildCode => (ChildWaitCode)Code;
}

/// <summary>
/// Linux <c>pidfd_open(2)</c>, <c>pidfd_send_signal(2)</c>, and <c>waitid(P_PIDFD, ...)</c> wrappers.
/// </summary>
public static unsafe class PidFd
{
    private const int P_PIDFD = 3;

    /// <summary>Opens a process file descriptor for <paramref name="pid"/> via <c>pidfd_open(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Open(int pid, PidFdOpenFlags flags = PidFdOpenFlags.None)
    {
        if (pid <= 0)
        {
            return LinuxError.InvalidArgument;
        }

        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.PidFdOpen, pid, (nint)(uint)flags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Sends a signal to the process identified by <paramref name="pidFd"/> via <c>pidfd_send_signal(2)</c>.</summary>
    public static LinuxResult SendSignal(BorrowedFd pidFd, int signal, uint flags = 0)
    {
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PidFdSendSignal, pidFd.RawFd, signal, 0, (nint)flags);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>Waits on the child process identified by <paramref name="pidFd"/> via <c>waitid(P_PIDFD, ...)</c>.</summary>
    public static LinuxResult<SigInfo> WaitId(BorrowedFd pidFd, WaitIdOptions options = WaitIdOptions.Exited)
    {
        SigInfo info = default;
        nint raw = LinuxSyscall.Syscall5(
            LinuxSyscallId.WaitId,
            P_PIDFD,
            pidFd.RawFd,
            (nint)(&info),
            (int)options,
            0);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<SigInfo>.Success(info);
    }
}
