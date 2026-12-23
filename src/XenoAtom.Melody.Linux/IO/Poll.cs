using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Event bits of <c>struct pollfd</c> (<c>uapi/asm-generic/poll.h</c>).
/// </summary>
[Flags]
public enum PollEvents : short
{
    /// <summary>No events. The kernel still reports <see cref="Error"/>, <see cref="HangUp"/> and <see cref="Invalid"/>.</summary>
    None = 0,
    /// <summary>Available for read (<c>POLLIN</c>).</summary>
    In = 0x0001,
    /// <summary>Urgent out-of-band data (<c>POLLPRI</c>).</summary>
    Priority = 0x0002,
    /// <summary>Available for write (<c>POLLOUT</c>).</summary>
    Out = 0x0004,
    /// <summary>Error condition, always reported (<c>POLLERR</c>).</summary>
    Error = 0x0008,
    /// <summary>Hang up, always reported (<c>POLLHUP</c>).</summary>
    HangUp = 0x0010,
    /// <summary>The descriptor is not open, always reported (<c>POLLNVAL</c>).</summary>
    Invalid = 0x0020,
    /// <summary>The other side of a connection has closed it, or sends nothing more (<c>POLLRDHUP</c>).</summary>
    ReadHangUp = 0x2000,
}

/// <summary>
/// Linux kernel UAPI <c>struct pollfd</c> (8 bytes).
/// </summary>
/// <param name="fd">The descriptor to poll.</param>
/// <param name="events">The requested events.</param>
[StructLayout(LayoutKind.Sequential)]
public struct PollFd(BorrowedFd fd, PollEvents events)
{
    /// <summary>The descriptor to poll (<c>fd</c>).</summary>
    public int Fd = fd.RawFd;

    /// <summary>The requested events (<c>events</c>).</summary>
    public PollEvents Events = events;

    /// <summary>The events the kernel reports (<c>revents</c>).</summary>
    public PollEvents ReturnedEvents;
}

/// <summary>
/// Linux <c>ppoll(2)</c> wrapper.
/// </summary>
public static unsafe class Poll
{
    /// <summary>Waits for events on <paramref name="fds"/> via <c>ppoll(2)</c>, with the signal mask unchanged.</summary>
    /// <param name="fds">The descriptors to poll. The caller holds a lease for each one.</param>
    /// <param name="timeout">The longest time to wait, or <see langword="null"/> to wait without limit.</param>
    /// <returns>The number of descriptors with events, 0 when the timeout elapsed, or the kernel error.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative.</exception>
    public static LinuxResult<int> Wait(Span<PollFd> fds, TimeSpan? timeout = null)
    {
        KernelTimespec ts = KernelTimespec.FromTimeSpan(timeout.GetValueOrDefault());
        fixed (PollFd* p = fds)
        {
            nint raw = LinuxSyscall.Syscall5(LinuxSyscallId.PPoll, (nint)p, fds.Length, timeout.HasValue ? (nint)(&ts) : 0, 0, 0);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }
}
