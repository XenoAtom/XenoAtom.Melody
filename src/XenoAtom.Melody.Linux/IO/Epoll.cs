using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Event bitmask for Linux <c>epoll(7)</c>.
/// </summary>
[Flags]
public enum EpollEvents : uint
{
    /// <summary>No events.</summary>
    None = 0,
    /// <summary>Available for read (<c>EPOLLIN</c>).</summary>
    In = 0x001u,
    /// <summary>Urgent out-of-band data (<c>EPOLLPRI</c>).</summary>
    Pri = 0x002u,
    /// <summary>Available for write (<c>EPOLLOUT</c>).</summary>
    Out = 0x004u,
    /// <summary>Error condition (<c>EPOLLERR</c>).</summary>
    Err = 0x008u,
    /// <summary>Hang up (<c>EPOLLHUP</c>).</summary>
    Hup = 0x010u,
    /// <summary>Stream socket peer closed connection or shut down writing half (<c>EPOLLRDHUP</c>).</summary>
    RdHup = 0x2000u,
    /// <summary>Exclusive wakeup mode (<c>EPOLLEXCLUSIVE</c>).</summary>
    Exclusive = 1u << 28,
    /// <summary>Prevent system suspend while event is pending (<c>EPOLLWAKEUP</c>).</summary>
    WakeUp = 1u << 29,
    /// <summary>One-shot notification (<c>EPOLLONESHOT</c>).</summary>
    OneShot = 1u << 30,
    /// <summary>Edge-triggered notification (<c>EPOLLET</c>).</summary>
    EdgeTriggered = 1u << 31,
}

/// <summary>
/// Operation code for <c>epoll_ctl(2)</c>.
/// </summary>
public enum EpollControlOp : int
{
    /// <summary>Register target descriptor (<c>EPOLL_CTL_ADD</c>).</summary>
    Add = 1,
    /// <summary>Remove target descriptor (<c>EPOLL_CTL_DEL</c>).</summary>
    Delete = 2,
    /// <summary>Modify event mask for target descriptor (<c>EPOLL_CTL_MOD</c>).</summary>
    Modify = 3,
}

/// <summary>
/// Creation flags for <c>epoll_create1(2)</c>.
/// </summary>
[Flags]
public enum EpollCreateFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_CLOEXEC</c> on the epoll descriptor (<c>EPOLL_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Linux kernel UAPI <c>struct __kernel_timespec</c> (16 bytes on 64-bit platforms).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct KernelTimespec
{
    /// <summary>Seconds component (<c>tv_sec</c>).</summary>
    public long Seconds;

    /// <summary>Nanoseconds component in <c>[0..999_999_999]</c> (<c>tv_nsec</c>).</summary>
    public long Nanoseconds;

    /// <summary>
    /// Creates a <see cref="KernelTimespec"/> from a non-negative <see cref="TimeSpan"/>.
    /// </summary>
    /// <param name="duration">Non-negative duration.</param>
    /// <returns>The equivalent <see cref="KernelTimespec"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="duration"/> is negative.</exception>
    public static KernelTimespec FromTimeSpan(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration must be non-negative.");
        }

        long ticks = duration.Ticks;
        long sec = ticks / TimeSpan.TicksPerSecond;
        long nsec = (ticks % TimeSpan.TicksPerSecond) * 100;
        return new KernelTimespec { Seconds = sec, Nanoseconds = nsec };
    }
}

/// <summary>
/// Architecture-specific packed <c>struct epoll_event</c> layout for <c>x86_64</c> (12 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct EpollEventX64
{
    /// <summary>Event bitmask.</summary>
    public EpollEvents Events;

    /// <summary>User-defined 64-bit token.</summary>
    public ulong Data;
}

/// <summary>
/// Architecture-specific naturally aligned <c>struct epoll_event</c> layout for <c>aarch64</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct EpollEventArm64
{
    /// <summary>Event bitmask.</summary>
    public EpollEvents Events;

    private uint _pad;

    /// <summary>User-defined 64-bit token.</summary>
    public ulong Data;
}

/// <summary>
/// Portable epoll event entry marshaled automatically to <see cref="EpollEventX64"/> (12 bytes)
/// or <see cref="EpollEventArm64"/> (16 bytes) according to the host Linux architecture.
/// </summary>
public readonly record struct EpollEvent(EpollEvents Events, ulong Data);

/// <summary>
/// Linux <c>epoll_create1(2)</c>, <c>epoll_ctl(2)</c>, and <c>epoll_pwait2(2)</c> wrappers.
/// </summary>
public static unsafe class Epoll
{
    private const int StackEventThreshold = 64;

    /// <summary>Creates a new epoll instance via <c>epoll_create1(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Create(EpollCreateFlags flags = EpollCreateFlags.CloExec)
    {
        nint raw = LinuxSyscall.Syscall1(LinuxSyscallId.EpollCreate1, (int)flags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Adds, modifies, or deletes a watched descriptor via <c>epoll_ctl(2)</c>.</summary>
    public static LinuxResult Control(BorrowedFd epollFd, EpollControlOp op, BorrowedFd targetFd, EpollEvent ev = default)
    {
        if (op == EpollControlOp.Delete)
        {
            return LinuxResult.FromRaw(LinuxSyscall.Syscall4(LinuxSyscallId.EpollCtl, epollFd.RawFd, (int)op, targetFd.RawFd, 0));
        }

        if (LinuxRuntimeInfo.CurrentArchitecture == LinuxArchitecture.Arm64)
        {
            var native = new EpollEventArm64 { Events = ev.Events, Data = ev.Data };
            return LinuxResult.FromRaw(LinuxSyscall.Syscall4(LinuxSyscallId.EpollCtl, epollFd.RawFd, (int)op, targetFd.RawFd, (nint)(&native)));
        }
        else
        {
            var native = new EpollEventX64 { Events = ev.Events, Data = ev.Data };
            return LinuxResult.FromRaw(LinuxSyscall.Syscall4(LinuxSyscallId.EpollCtl, epollFd.RawFd, (int)op, targetFd.RawFd, (nint)(&native)));
        }
    }

    /// <summary>Adds a watched descriptor to an epoll instance.</summary>
    public static LinuxResult Add(BorrowedFd epollFd, BorrowedFd targetFd, EpollEvents events, ulong userData) =>
        Control(epollFd, EpollControlOp.Add, targetFd, new EpollEvent(events, userData));

    /// <summary>Modifies the event mask and token for a registered descriptor.</summary>
    public static LinuxResult Modify(BorrowedFd epollFd, BorrowedFd targetFd, EpollEvents events, ulong userData) =>
        Control(epollFd, EpollControlOp.Modify, targetFd, new EpollEvent(events, userData));

    /// <summary>Removes a watched descriptor from an epoll instance.</summary>
    public static LinuxResult Delete(BorrowedFd epollFd, BorrowedFd targetFd) =>
        Control(epollFd, EpollControlOp.Delete, targetFd);

    /// <summary>
    /// Waits for events with nanosecond timeout precision via <c>epoll_pwait2(2)</c>.
    /// Pass <see langword="null"/> for <paramref name="timeout"/> to wait indefinitely.
    /// </summary>
    public static LinuxResult<int> Wait(
        BorrowedFd epollFd,
        Span<EpollEvent> events,
        KernelTimespec? timeout = null,
        KernelSigSet? sigMask = null)
    {
        if (events.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        KernelTimespec ts = timeout.GetValueOrDefault();
        KernelTimespec* pTs = timeout.HasValue ? &ts : null;

        KernelSigSet mask = sigMask.GetValueOrDefault();
        KernelSigSet* pMask = sigMask.HasValue ? &mask : null;

        int maxEvents = events.Length;

        if (LinuxRuntimeInfo.CurrentArchitecture == LinuxArchitecture.Arm64)
        {
            Span<EpollEventArm64> nativeBuf = maxEvents <= StackEventThreshold
                ? stackalloc EpollEventArm64[maxEvents]
                : new EpollEventArm64[maxEvents];

            fixed (EpollEventArm64* pNative = nativeBuf)
            {
                nint raw = LinuxSyscall.Syscall6(
                    LinuxSyscallId.EpollPWait2,
                    epollFd.RawFd,
                    (nint)pNative,
                    maxEvents,
                    (nint)pTs,
                    (nint)pMask,
                    sizeof(KernelSigSet));
                if (LinuxError.TryGetError(raw, out var err))
                {
                    return err;
                }

                int count = (int)raw;
                for (int i = 0; i < count; i++)
                {
                    events[i] = new EpollEvent(nativeBuf[i].Events, nativeBuf[i].Data);
                }

                return LinuxResult<int>.Success(count);
            }
        }
        else
        {
            Span<EpollEventX64> nativeBuf = maxEvents <= StackEventThreshold
                ? stackalloc EpollEventX64[maxEvents]
                : new EpollEventX64[maxEvents];

            fixed (EpollEventX64* pNative = nativeBuf)
            {
                nint raw = LinuxSyscall.Syscall6(
                    LinuxSyscallId.EpollPWait2,
                    epollFd.RawFd,
                    (nint)pNative,
                    maxEvents,
                    (nint)pTs,
                    (nint)pMask,
                    sizeof(KernelSigSet));
                if (LinuxError.TryGetError(raw, out var err))
                {
                    return err;
                }

                int count = (int)raw;
                for (int i = 0; i < count; i++)
                {
                    events[i] = new EpollEvent(nativeBuf[i].Events, nativeBuf[i].Data);
                }

                return LinuxResult<int>.Success(count);
            }
        }
    }
}
