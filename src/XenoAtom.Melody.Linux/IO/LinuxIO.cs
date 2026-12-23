using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.IO;

/// <summary>
/// Seek origin for <c>lseek(2)</c>.
/// </summary>
public enum SeekWhence : int
{
    /// <summary>Offset relative to start of file (<c>SEEK_SET</c>).</summary>
    Set = 0,
    /// <summary>Offset relative to current file position (<c>SEEK_CUR</c>).</summary>
    Current = 1,
    /// <summary>Offset relative to end of file (<c>SEEK_END</c>).</summary>
    End = 2,
    /// <summary>Seek to next data region (<c>SEEK_DATA</c>).</summary>
    Data = 3,
    /// <summary>Seek to next hole region (<c>SEEK_HOLE</c>).</summary>
    Hole = 4,
}

/// <summary>
/// Flags for <c>dup3(2)</c>.
/// </summary>
[Flags]
public enum DupFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set close-on-exec on the new descriptor (<c>O_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Flags for <c>close_range(2)</c>.
/// </summary>
[Flags]
public enum CloseRangeFlags : uint
{
    /// <summary>Close all descriptors in the specified range.</summary>
    None = 0,
    /// <summary>Unshare the file descriptor table before closing (<c>CLOSE_RANGE_UNSHARE</c>).</summary>
    Unshare = 2u,
    /// <summary>Set <c>O_CLOEXEC</c> on descriptors in range rather than closing immediately (<c>CLOSE_RANGE_CLOEXEC</c>).</summary>
    CloExec = 4u,
}

/// <summary>
/// Flags for <c>pipe2(2)</c>.
/// </summary>
[Flags]
public enum PipeFlags : int
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_NONBLOCK</c> on both pipe ends.</summary>
    NonBlocking = 0x800,
    /// <summary>Set <c>O_CLOEXEC</c> on both pipe ends.</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Common <c>fcntl(2)</c> commands (identical numeric values on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
public enum FcntlCommand : int
{
    /// <summary>Duplicate descriptor (<c>F_DUPFD</c>).</summary>
    DupFd = 0,
    /// <summary>Get descriptor flags (<c>F_GETFD</c>).</summary>
    GetFd = 1,
    /// <summary>Set descriptor flags (<c>F_SETFD</c>).</summary>
    SetFd = 2,
    /// <summary>Get file status flags (<c>F_GETFL</c>).</summary>
    GetFl = 3,
    /// <summary>Set file status flags (<c>F_SETFL</c>).</summary>
    SetFl = 4,
    /// <summary>Duplicate descriptor with <c>O_CLOEXEC</c> (<c>F_DUPFD_CLOEXEC</c>).</summary>
    DupFdCloExec = 1030,
    /// <summary>Set pipe buffer size (<c>F_SETPIPE_SZ</c>).</summary>
    SetPipeSize = 1031,
    /// <summary>Get pipe buffer size (<c>F_GETPIPE_SZ</c>).</summary>
    GetPipeSize = 1032,
    /// <summary>Add memfd file seals (<c>F_ADD_SEALS</c>).</summary>
    AddSeals = 1033,
    /// <summary>Get memfd file seals (<c>F_GET_SEALS</c>).</summary>
    GetSeals = 1034,
}

/// <summary>
/// Memory protection flags for <c>mmap(2)</c> and <c>mprotect(2)</c>.
/// </summary>
[Flags]
public enum MemoryProtection : int
{
    /// <summary>Pages cannot be accessed (<c>PROT_NONE</c>).</summary>
    None = 0x0,
    /// <summary>Pages may be read (<c>PROT_READ</c>).</summary>
    Read = 0x1,
    /// <summary>Pages may be written (<c>PROT_WRITE</c>).</summary>
    Write = 0x2,
    /// <summary>Pages may be executed (<c>PROT_EXEC</c>).</summary>
    Exec = 0x4,
}

/// <summary>
/// Mapping flags for <c>mmap(2)</c>.
/// </summary>
[Flags]
public enum MemoryMapFlags : int
{
    /// <summary>Share changes with other mappings and underlying file (<c>MAP_SHARED</c>).</summary>
    Shared = 0x01,
    /// <summary>Private copy-on-write mapping (<c>MAP_PRIVATE</c>).</summary>
    Private = 0x02,
    /// <summary>Share changes and strictly validate flags (<c>MAP_SHARED_VALIDATE</c>).</summary>
    SharedValidate = 0x03,
    /// <summary>Place mapping at exact address (<c>MAP_FIXED</c>).</summary>
    Fixed = 0x10,
    /// <summary>Anonymous zero-filled mapping not backed by a file (<c>MAP_ANONYMOUS</c>).</summary>
    Anonymous = 0x20,
    /// <summary>Populate page tables eagerly (<c>MAP_POPULATE</c>).</summary>
    Populate = 0x08000,
    /// <summary>Place mapping at exact address without replacing existing mappings (<c>MAP_FIXED_NOREPLACE</c>).</summary>
    FixedNoReplace = 0x100000,
}

/// <summary>
/// Flags for <c>splice(2)</c>.
/// </summary>
[Flags]
public enum SpliceFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Attempt to move pages instead of copying (<c>SPLICE_F_MOVE</c>).</summary>
    Move = 1u,
    /// <summary>Do not block on I/O (<c>SPLICE_F_NONBLOCK</c>).</summary>
    NonBlocking = 2u,
    /// <summary>Hint that more data will follow (<c>SPLICE_F_MORE</c>).</summary>
    More = 4u,
}

/// <summary>
/// Linux kernel UAPI <c>struct iovec</c> (16 bytes on 64-bit platforms).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IoVec
{
    /// <summary>Starting address of the buffer (<c>iov_base</c>).</summary>
    public nint Base;

    /// <summary>Length of the buffer in bytes (<c>iov_len</c>).</summary>
    public nuint Length;
}

/// <summary>
/// Owned RAII wrapper around a Linux <c>mmap(2)</c> virtual memory region.
/// </summary>
public sealed unsafe class MemoryMapping : IDisposable
{
    private nint _address;
    private readonly nuint _length;

    internal MemoryMapping(nint address, nuint length)
    {
        _address = address;
        _length = length;
    }

    /// <summary>Gets the mapped base address, or <c>0</c> if disposed.</summary>
    public nint Address
    {
        get
        {
            nint address = Volatile.Read(ref _address);
            return address == -1 ? 0 : address;
        }
    }

    /// <summary>Gets the mapped byte length.</summary>
    public nuint Length => _length;

    /// <summary>Gets a value indicating whether the mapping is still active.</summary>
    public bool IsMapped => Volatile.Read(ref _address) != -1;

    /// <summary>
    /// Returns a <see cref="Span{T}"/> view over the mapped memory (requires length &lt;= <see cref="int.MaxValue"/>).
    /// Keep this owner alive and do not dispose it while the returned span or address is in use.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the mapping has been unmapped.</exception>
    /// <exception cref="OverflowException">Thrown if <see cref="Length"/> exceeds <see cref="int.MaxValue"/>.</exception>
    public Span<byte> AsSpan()
    {
        nint addr = Volatile.Read(ref _address);
        if (addr == -1)
        {
            throw new ObjectDisposedException(nameof(MemoryMapping));
        }

        return new Span<byte>((void*)addr, checked((int)_length));
    }

    /// <summary>Unmaps the region via <c>munmap(2)</c>. Safe to call multiple times.</summary>
    public void Dispose()
    {
        nint addr = Interlocked.Exchange(ref _address, -1);
        if (addr != -1)
        {
            _ = LinuxIO.Munmap(addr, _length);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Finalizer ensuring unmapped regions are released if not disposed explicitly.</summary>
    ~MemoryMapping()
    {
        nint addr = Interlocked.Exchange(ref _address, -1);
        if (addr != -1)
        {
            _ = LinuxIO.Munmap(addr, _length);
        }
    }
}

/// <summary>
/// Core Linux I/O, descriptor management, pipe, and memory mapping system call wrappers.
/// </summary>
public static unsafe class LinuxIO
{
    /// <summary>Reads up to <paramref name="buffer"/> length bytes from <paramref name="fd"/> via <c>read(2)</c>.</summary>
    public static LinuxResult<int> Read(BorrowedFd fd, Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return LinuxResult<int>.Success(0);
        }

        fixed (byte* p = buffer)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Read, fd.RawFd, (nint)p, buffer.Length);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>Writes bytes from <paramref name="buffer"/> to <paramref name="fd"/> via <c>write(2)</c>.</summary>
    public static LinuxResult<int> Write(BorrowedFd fd, ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return LinuxResult<int>.Success(0);
        }

        fixed (byte* p = buffer)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Write, fd.RawFd, (nint)p, buffer.Length);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>Reads bytes at an explicit file offset without changing the file position via <c>pread64(2)</c>.</summary>
    public static LinuxResult<int> PRead(BorrowedFd fd, Span<byte> buffer, long offset)
    {
        if (offset < 0)
        {
            return LinuxError.InvalidArgument;
        }

        if (buffer.IsEmpty)
        {
            return LinuxResult<int>.Success(0);
        }

        fixed (byte* p = buffer)
        {
            nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PRead64, fd.RawFd, (nint)p, buffer.Length, (nint)offset);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>Writes bytes at an explicit file offset without changing the file position via <c>pwrite64(2)</c>.</summary>
    public static LinuxResult<int> PWrite(BorrowedFd fd, ReadOnlySpan<byte> buffer, long offset)
    {
        if (offset < 0)
        {
            return LinuxError.InvalidArgument;
        }

        if (buffer.IsEmpty)
        {
            return LinuxResult<int>.Success(0);
        }

        fixed (byte* p = buffer)
        {
            nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PWrite64, fd.RawFd, (nint)p, buffer.Length, (nint)offset);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>Repositions the read/write file offset via <c>lseek(2)</c>.</summary>
    public static LinuxResult<long> LSeek(BorrowedFd fd, long offset, SeekWhence whence)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.LSeek, fd.RawFd, (nint)offset, (int)whence);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<long>.Success(raw);
    }

    /// <summary>Truncates or extends a file to <paramref name="length"/> bytes via <c>ftruncate(2)</c>.</summary>
    public static LinuxResult Ftruncate(BorrowedFd fd, long length)
    {
        if (length < 0)
        {
            return LinuxError.InvalidArgument;
        }

        return LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.Ftruncate, fd.RawFd, (nint)length));
    }

    /// <summary>Duplicates <paramref name="oldFd"/> onto exact descriptor <paramref name="newFd"/> via <c>dup3(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Dup3(BorrowedFd oldFd, int newFd, DupFlags flags = DupFlags.CloExec)
    {
        if (newFd < 0)
        {
            return LinuxError.BadFileDescriptor;
        }

        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Dup3, oldFd.RawFd, newFd, (int)flags);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Closes or marks <c>O_CLOEXEC</c> all file descriptors in <c>[first..last]</c> via <c>close_range(2)</c>.</summary>
    public static LinuxResult CloseRange(uint first, uint last, CloseRangeFlags flags = CloseRangeFlags.None) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.CloseRange, (nint)first, (nint)last, (nint)(uint)flags));

    /// <summary>Creates a unidirectional pipe via <c>pipe2(2)</c> with <see cref="PipeFlags.CloExec"/> by default.</summary>
    public static LinuxResult<(OwnedFd ReadEnd, OwnedFd WriteEnd)> Pipe2(PipeFlags flags = PipeFlags.CloExec)
    {
        int* fds = stackalloc int[2];
        fds[0] = -1;
        fds[1] = -1;
        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.Pipe2, (nint)fds, (int)flags);
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return LinuxResult<(OwnedFd, OwnedFd)>.Success((new OwnedFd(fds[0]), new OwnedFd(fds[1])));
    }

    /// <summary>Invokes <c>fcntl(2)</c> on <paramref name="fd"/>.</summary>
    public static LinuxResult<nint> Fcntl(BorrowedFd fd, FcntlCommand command, nint arg = 0)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Fcntl, fd.RawFd, (int)command, arg);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
    }

    /// <summary>
    /// Maps files or anonymous memory into the process address space via <c>mmap(2)</c>.
    /// Recognizes only the Linux kernel error range <c>[-4095..-1]</c> so valid high-bit virtual addresses succeed.
    /// </summary>
    public static LinuxResult<nint> Mmap(
        nint address,
        nuint length,
        MemoryProtection protection,
        MemoryMapFlags flags,
        BorrowedFd fd,
        long offset = 0)
    {
        if (length == 0)
        {
            return LinuxError.InvalidArgument;
        }

        nint raw = LinuxSyscall.Syscall6(
            LinuxSyscallId.Mmap,
            address,
            (nint)length,
            (int)protection,
            (int)flags,
            fd.RawFd,
            (nint)offset);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
    }

    /// <summary>Maps memory via <c>mmap(2)</c> and returns an owned <see cref="MemoryMapping"/> that unmaps on disposal.</summary>
    public static LinuxResult<MemoryMapping> MapOwned(
        nuint length,
        MemoryProtection protection,
        MemoryMapFlags flags,
        BorrowedFd fd,
        long offset = 0)
    {
        var res = Mmap(0, length, protection, flags, fd, offset);
        return res.IsError ? res.Error : LinuxResult<MemoryMapping>.Success(new MemoryMapping(res.Value, length));
    }

    /// <summary>Unmaps a previously mapped memory region via <c>munmap(2)</c>.</summary>
    public static LinuxResult Munmap(nint address, nuint length) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.Munmap, address, (nint)length));

    /// <summary>Changes protection flags on a memory mapping via <c>mprotect(2)</c>.</summary>
    public static LinuxResult Mprotect(nint address, nuint length, MemoryProtection protection) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Mprotect, address, (nint)length, (int)protection));

    /// <summary>Moves data between a pipe and another descriptor without copying through userspace via <c>splice(2)</c>.</summary>
    public static LinuxResult<nint> Splice(
        BorrowedFd fdIn,
        BorrowedFd fdOut,
        nuint length,
        SpliceFlags flags = SpliceFlags.None)
    {
        nint raw = LinuxSyscall.Syscall6(
            LinuxSyscallId.Splice,
            fdIn.RawFd,
            0,
            fdOut.RawFd,
            0,
            (nint)length,
            (nint)(uint)flags);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
    }

    /// <summary>Moves data with explicit input/output offsets via <c>splice(2)</c>.</summary>
    public static LinuxResult<nint> Splice(
        BorrowedFd fdIn,
        ref long offsetIn,
        BorrowedFd fdOut,
        ref long offsetOut,
        nuint length,
        SpliceFlags flags = SpliceFlags.None)
    {
        fixed (long* pIn = &offsetIn)
        fixed (long* pOut = &offsetOut)
        {
            nint raw = LinuxSyscall.Syscall6(
                LinuxSyscallId.Splice,
                fdIn.RawFd,
                (nint)pIn,
                fdOut.RawFd,
                (nint)pOut,
                (nint)length,
                (nint)(uint)flags);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
        }
    }

    /// <summary>Performs an in-kernel copy between two file descriptors via <c>copy_file_range(2)</c>.</summary>
    public static LinuxResult<nint> CopyFileRange(
        BorrowedFd fdIn,
        BorrowedFd fdOut,
        nuint length,
        uint flags = 0)
    {
        nint raw = LinuxSyscall.Syscall6(
            LinuxSyscallId.CopyFileRange,
            fdIn.RawFd,
            0,
            fdOut.RawFd,
            0,
            (nint)length,
            (nint)flags);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
    }

    /// <summary>Performs an in-kernel copy with explicit offsets via <c>copy_file_range(2)</c>.</summary>
    public static LinuxResult<nint> CopyFileRange(
        BorrowedFd fdIn,
        ref long offsetIn,
        BorrowedFd fdOut,
        ref long offsetOut,
        nuint length,
        uint flags = 0)
    {
        fixed (long* pIn = &offsetIn)
        fixed (long* pOut = &offsetOut)
        {
            nint raw = LinuxSyscall.Syscall6(
                LinuxSyscallId.CopyFileRange,
                fdIn.RawFd,
                (nint)pIn,
                fdOut.RawFd,
                (nint)pOut,
                (nint)length,
                (nint)flags);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
        }
    }
}
