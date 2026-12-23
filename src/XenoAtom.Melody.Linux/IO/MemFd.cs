namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Creation flags for <c>memfd_create(2)</c>.
/// </summary>
[Flags]
public enum MemFdFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_CLOEXEC</c> on the returned memfd (<c>MFD_CLOEXEC</c>).</summary>
    CloExec = 0x0001u,
    /// <summary>Allow sealing operations via <c>F_ADD_SEALS</c> (<c>MFD_ALLOW_SEALING</c>).</summary>
    AllowSealing = 0x0002u,
    /// <summary>Back the file with hugetlbfs (<c>MFD_HUGETLB</c>).</summary>
    HugeTlb = 0x0004u,
    /// <summary>Create non-executable memfd with <c>F_SEAL_EXEC</c> applied (<c>MFD_NOEXEC_SEAL</c>, Linux 6.3+).</summary>
    NoExecSeal = 0x0008u,
    /// <summary>Explicitly allow executable bits (<c>MFD_EXEC</c>).</summary>
    Exec = 0x0010u,
}

/// <summary>
/// File seal bitmask used with <c>fcntl(F_ADD_SEALS)</c> and <c>fcntl(F_GET_SEALS)</c>.
/// </summary>
[Flags]
public enum FileSeals : int
{
    /// <summary>No seals applied.</summary>
    None = 0,
    /// <summary>Prevent adding any further seals (<c>F_SEAL_SEAL</c>); always apply last.</summary>
    Seal = 0x0001,
    /// <summary>Prevent shrinking the file (<c>F_SEAL_SHRINK</c>).</summary>
    Shrink = 0x0002,
    /// <summary>Prevent growing the file (<c>F_SEAL_GROW</c>).</summary>
    Grow = 0x0004,
    /// <summary>Prevent all writes to the file; fails if writable shared mappings still exist (<c>F_SEAL_WRITE</c>).</summary>
    Write = 0x0008,
    /// <summary>Prevent future writes and new writable shared mappings (<c>F_SEAL_FUTURE_WRITE</c>).</summary>
    FutureWrite = 0x0010,
    /// <summary>Prevent modifying file execute permission bits (<c>F_SEAL_EXEC</c>).</summary>
    Exec = 0x0020,
}

/// <summary>
/// Linux <c>memfd_create(2)</c> and file sealing wrappers.
/// </summary>
public static unsafe class MemFd
{
    private const int MaxMemFdNameLength = 249; // Linux NAME_MAX (255) - strlen("memfd:") (6)

    /// <summary>
    /// Creates an anonymous memory-backed file descriptor via <c>memfd_create(2)</c>.
    /// </summary>
    /// <param name="name">Diagnostic UTF-8 name (maximum 249 bytes, no NUL bytes).</param>
    /// <param name="flags">Creation flags (recommended: <c>CloExec | AllowSealing | NoExecSeal</c>).</param>
    /// <returns>An <see cref="OwnedFd"/> on success or a <see cref="LinuxError"/> on failure.</returns>
    public static LinuxResult<OwnedFd> Create(
        ReadOnlySpan<byte> name,
        MemFdFlags flags = MemFdFlags.CloExec | MemFdFlags.AllowSealing | MemFdFlags.NoExecSeal)
    {
        if (name.IsEmpty || name.Length > MaxMemFdNameLength || name.IndexOf((byte)0) >= 0)
        {
            return LinuxError.InvalidArgument;
        }

        Span<byte> buf = stackalloc byte[MaxMemFdNameLength + 1];
        name.CopyTo(buf);
        buf[name.Length] = 0;

        fixed (byte* pName = buf)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.MemFdCreate, (nint)pName, (nint)(uint)flags);
            return LinuxError.TryGetError(raw, out var err)
                ? err
                : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
        }
    }

    /// <summary>Adds file seals to a memfd via <c>fcntl(F_ADD_SEALS)</c>.</summary>
    public static LinuxResult AddSeals(BorrowedFd fd, FileSeals seals) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Fcntl, fd.RawFd, (int)FcntlCommand.AddSeals, (int)seals));

    /// <summary>Retrieves active file seals on a memfd via <c>fcntl(F_GET_SEALS)</c>.</summary>
    public static LinuxResult<FileSeals> GetSeals(BorrowedFd fd)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Fcntl, fd.RawFd, (int)FcntlCommand.GetSeals, 0);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<FileSeals>.Success((FileSeals)(int)raw);
    }
}
