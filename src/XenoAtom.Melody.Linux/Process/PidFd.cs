using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Process;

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
/// Linux <c>pidfd_open(2)</c>, <c>pidfd_send_signal(2)</c>, <c>waitid(P_PIDFD, ...)</c> and <c>PIDFD_GET_INFO</c> wrappers.
/// </summary>
public static unsafe class PidFd
{
    private const int P_PIDFD = 3;

    /// <summary><c>PIDFD_GET_INFO</c>: <c>_IOWR(0xFF, 11, struct pidfd_info)</c>.</summary>
    public static readonly uint IoctlGetInfo = LinuxIoctl.IoWR<PidFdInfo>(0xFF, 11);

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

    /// <summary>Reads information about the process identified by <paramref name="pidFd"/> via <c>PIDFD_GET_INFO</c>.</summary>
    /// <param name="pidFd">The pidfd.</param>
    /// <param name="request">The fields to request. The kernel can return others too.</param>
    /// <returns>The information, whose <see cref="PidFdInfo.Mask"/> tells the valid fields, or the kernel error:
    /// <c>ESRCH</c> when the process was reaped and <see cref="PidFdInfoMask.Exit"/> is not requested, or while it is being reaped.</returns>
    public static LinuxResult<PidFdInfo> GetInfo(BorrowedFd pidFd, PidFdInfoMask request)
    {
        var info = new PidFdInfo { Mask = request };
        var result = LinuxIoctl.InvokeReadWrite(pidFd, IoctlGetInfo, ref info);
        return result.IsError ? result.Error : LinuxResult<PidFdInfo>.Success(info);
    }

    /// <summary>
    /// Waits until the process identified by <paramref name="pidFd"/> was reaped, and returns how it ended. The status stays
    /// readable as long as a pidfd of the process is open.
    /// </summary>
    /// <param name="pidFd">The pidfd.</param>
    /// <param name="timeout">The longest time to wait: <see cref="TimeSpan.Zero"/> only checks, <see cref="Timeout.InfiniteTimeSpan"/> waits without limit.</param>
    /// <returns>The exit status, <see langword="null"/> when the timeout elapsed first, or the kernel error.</returns>
    /// <remarks>
    /// This is how to wait for a child spawned with <see cref="CloneFlags.AutoReap"/>. Any other child stays a zombie until its
    /// parent reaps it with <see cref="WaitId"/>, and this method does not return its status before.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>.</exception>
    public static LinuxResult<ProcessExitStatus?> WaitForExit(BorrowedFd pidFd, TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan) ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);

        // Fail before blocking on a file that is not a pidfd. ESRCH only means that the kernel is reaping the process.
        var info = GetInfo(pidFd, PidFdInfoMask.Exit);
        if (info.IsError && info.Error != LinuxError.NoSuchProcess) return info.Error;

        var reaped = WaitForReap(pidFd, timeout);
        if (reaped.IsError) return reaped.Error;
        if (!reaped.Value) return LinuxResult<ProcessExitStatus?>.Success(null);

        // The kernel records the status before it reports POLLHUP, except before Linux 6.15, which has none to give.
        info = GetInfo(pidFd, PidFdInfoMask.Exit);
        if (info.IsError && info.Error != LinuxError.NoSuchProcess) return info.Error;
        if (info.IsError || (info.Value.Mask & PidFdInfoMask.Exit) == 0) return LinuxError.OperationNotSupported;
        return LinuxResult<ProcessExitStatus?>.Success(info.Value.ExitStatus);
    }

    /// <summary>
    /// Waits until the process identified by <paramref name="pidFd"/> was reaped, without reading its exit status, so that
    /// a teardown does not depend on <c>PIDFD_GET_INFO</c>. It does not reap a normal child itself.
    /// </summary>
    /// <param name="pidFd">The pidfd.</param>
    /// <param name="timeout">The longest time to wait: <see cref="TimeSpan.Zero"/> only checks, <see cref="Timeout.InfiniteTimeSpan"/> waits without limit.</param>
    /// <returns><see langword="true"/> once the process was reaped, <see langword="false"/> when the timeout elapsed first, or the kernel error.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative and not <see cref="Timeout.InfiniteTimeSpan"/>.</exception>
    public static LinuxResult<bool> WaitForReap(BorrowedFd pidFd, TimeSpan timeout)
    {
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        if (!infinite) ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        if (!pidFd.IsValid) return LinuxError.BadFileDescriptor; // ppoll ignores negative descriptors.

        long start = Stopwatch.GetTimestamp();
        TimeSpan? remaining = infinite ? null : timeout;
        while (true)
        {
            // Request no event: POLLIN alone can just mean a zombie.
            PollFd poll = new(pidFd, PollEvents.None);
            var polled = Poll.Wait(new Span<PollFd>(ref poll), remaining);
            if (polled.IsSuccess)
            {
                if (polled.Value == 0) return LinuxResult<bool>.Success(false);
                if ((poll.ReturnedEvents & PollEvents.Invalid) != 0) return LinuxError.BadFileDescriptor;
                if ((poll.ReturnedEvents & PollEvents.HangUp) == 0) return LinuxError.IOError;
                return LinuxResult<bool>.Success(true);
            }

            if (polled.Error != LinuxError.Interrupted) return polled.Error;
            if (!infinite)
            {
                remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) return LinuxResult<bool>.Success(false);
            }
        }
    }
}
