using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Linux POSIX clock identifiers for <c>timerfd_create(2)</c>.
/// </summary>
public enum ClockId : int
{
    /// <summary>System-wide real-time wall clock (<c>CLOCK_REALTIME</c>).</summary>
    Realtime = 0,
    /// <summary>Monotonic clock excluding suspend time (<c>CLOCK_MONOTONIC</c>).</summary>
    Monotonic = 1,
    /// <summary>Monotonic clock including suspend time (<c>CLOCK_BOOTTIME</c>).</summary>
    BootTime = 7,
}

/// <summary>
/// Creation flags for <c>timerfd_create(2)</c>.
/// </summary>
[Flags]
public enum TimerFdFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_NONBLOCK</c> (<c>TFD_NONBLOCK</c>).</summary>
    NonBlocking = 0x800,
    /// <summary>Set <c>O_CLOEXEC</c> (<c>TFD_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Flags for <c>timerfd_settime(2)</c>.
/// </summary>
[Flags]
public enum TimerFdSetTimeFlags : int
{
    /// <summary>Relative timer value.</summary>
    Relative = 0,
    /// <summary>Interpret value as an absolute clock timestamp (<c>TFD_TIMER_ABSTIME</c>).</summary>
    AbsoluteTime = 1,
    /// <summary>Cancel timer if realtime clock undergoes discontinuous change (<c>TFD_TIMER_CANCEL_ON_SET</c>).</summary>
    CancelOnSet = 2,
}

/// <summary>
/// Linux kernel UAPI <c>struct __kernel_itimerspec</c> (32 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct KernelITimerSpec
{
    /// <summary>Periodic interval after initial expiration (<c>it_interval</c>).</summary>
    public KernelTimespec Interval;

    /// <summary>Initial expiration time (<c>it_value</c>).</summary>
    public KernelTimespec Value;
}

/// <summary>
/// Linux <c>timerfd_create(2)</c>, <c>timerfd_settime(2)</c>, and <c>timerfd_gettime(2)</c> wrappers.
/// </summary>
public static unsafe class TimerFd
{
    /// <summary>Creates a new timer file descriptor via <c>timerfd_create(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Create(ClockId clockId = ClockId.Monotonic, TimerFdFlags flags = TimerFdFlags.CloExec)
    {
        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.TimerFdCreate, (int)clockId, (int)flags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Arms or disarms a timerfd via <c>timerfd_settime(2)</c>.</summary>
    public static LinuxResult SetTime(
        BorrowedFd fd,
        in KernelITimerSpec newValue,
        TimerFdSetTimeFlags flags = TimerFdSetTimeFlags.Relative)
    {
        KernelITimerSpec local = newValue;
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.TimerFdSetTime, fd.RawFd, (int)flags, (nint)(&local), 0);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>Arms or disarms a timerfd and retrieves the previous timer settings via <c>timerfd_settime(2)</c>.</summary>
    public static LinuxResult SetTime(
        BorrowedFd fd,
        in KernelITimerSpec newValue,
        out KernelITimerSpec oldValue,
        TimerFdSetTimeFlags flags = TimerFdSetTimeFlags.Relative)
    {
        KernelITimerSpec local = newValue;
        oldValue = default;
        fixed (KernelITimerSpec* pOld = &oldValue)
        {
            nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.TimerFdSetTime, fd.RawFd, (int)flags, (nint)(&local), (nint)pOld);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Retrieves the current timer expiration settings via <c>timerfd_gettime(2)</c>.</summary>
    public static LinuxResult<KernelITimerSpec> GetTime(BorrowedFd fd)
    {
        KernelITimerSpec current = default;
        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.TimerFdGetTime, fd.RawFd, (nint)(&current));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<KernelITimerSpec>.Success(current);
    }

    /// <summary>Reads the number of timer expirations that have occurred since the last read.</summary>
    public static LinuxResult<ulong> ReadExpirations(BorrowedFd fd)
    {
        ulong expirations = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Read, fd.RawFd, (nint)(&expirations), sizeof(ulong));
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return raw == sizeof(ulong) ? LinuxResult<ulong>.Success(expirations) : LinuxError.IOError;
    }
}
