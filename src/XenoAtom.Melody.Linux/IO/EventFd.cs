namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Creation flags for <c>eventfd2(2)</c>.
/// </summary>
[Flags]
public enum EventFdFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Provide semaphore-like semantics on read (<c>EFD_SEMAPHORE</c>).</summary>
    Semaphore = 0x1,
    /// <summary>Set <c>O_NONBLOCK</c> (<c>EFD_NONBLOCK</c>).</summary>
    NonBlocking = 0x800,
    /// <summary>Set <c>O_CLOEXEC</c> (<c>EFD_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Linux <c>eventfd2(2)</c> wrappers for lightweight inter-thread and inter-process wakeups.
/// </summary>
public static unsafe class EventFd
{
    /// <summary>Creates a new eventfd object via <c>eventfd2(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Create(uint initialValue = 0, EventFdFlags flags = EventFdFlags.CloExec)
    {
        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.EventFd2, (nint)initialValue, (int)flags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Reads the 64-bit event counter from an eventfd.</summary>
    public static LinuxResult<ulong> Read(BorrowedFd fd)
    {
        ulong value = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Read, fd.RawFd, (nint)(&value), sizeof(ulong));
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return raw == sizeof(ulong) ? LinuxResult<ulong>.Success(value) : LinuxError.IOError;
    }

    /// <summary>Adds <paramref name="increment"/> to the 64-bit event counter.</summary>
    public static LinuxResult Write(BorrowedFd fd, ulong increment = 1)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Write, fd.RawFd, (nint)(&increment), sizeof(ulong));
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return raw == sizeof(ulong) ? LinuxResult.Success : LinuxError.IOError;
    }
}
