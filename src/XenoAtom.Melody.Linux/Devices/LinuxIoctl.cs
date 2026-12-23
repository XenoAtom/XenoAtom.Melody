using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Direction bits for Linux generic <c>_IOC(dir, type, nr, size)</c> encoding (identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[Flags]
public enum IoctlDirection : uint
{
    /// <summary>No data transfer (<c>_IOC_NONE</c> = 0).</summary>
    None = 0,
    /// <summary>Userspace writes to kernel (<c>_IOC_WRITE</c> = 1).</summary>
    Write = 1,
    /// <summary>Userspace reads from kernel (<c>_IOC_READ</c> = 2).</summary>
    Read = 2,
    /// <summary>Bidirectional read/write (<c>_IOC_READ | _IOC_WRITE</c> = 3).</summary>
    ReadWrite = Read | Write,
}

/// <summary>
/// Typed Linux <c>ioctl(2)</c> request encoding (<c>_IO</c>/<c>_IOR</c>/<c>_IOW</c>/<c>_IOWR</c>) and invocation helpers.
/// </summary>
public static unsafe class LinuxIoctl
{
    private const int NrShift = 0;
    private const int TypeShift = 8;
    private const int SizeShift = 16;
    private const int DirShift = 30;

    /// <summary>Encodes a Linux <c>_IOC(dir, type, nr, size)</c> request number.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The size exceeds 14 bits or the direction exceeds 2 bits.</exception>
    public static uint Ioc(IoctlDirection direction, byte type, byte nr, uint size)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)direction, (uint)IoctlDirection.ReadWrite);
        if (size > 0x3FFFu)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Linux ioctl payload size must fit in 14 bits.");
        }

        return ((uint)direction << DirShift) |
               ((uint)type << TypeShift) |
               ((uint)nr << NrShift) |
               (size << SizeShift);
    }

    /// <summary>Encodes a directionless <c>_IO(type, nr)</c> request.</summary>
    public static uint Io(byte type, byte nr) => Ioc(IoctlDirection.None, type, nr, 0);

    /// <summary>Encodes a read-from-kernel <c>_IOR(type, nr, size)</c> request.</summary>
    public static uint IoR(byte type, byte nr, uint size) => Ioc(IoctlDirection.Read, type, nr, size);

    /// <summary>Encodes a typed read-from-kernel <c>_IOR(type, nr, T)</c> request.</summary>
    public static uint IoR<T>(byte type, byte nr) where T : unmanaged =>
        IoR(type, nr, (uint)Unsafe.SizeOf<T>());

    /// <summary>Encodes a write-to-kernel <c>_IOW(type, nr, size)</c> request.</summary>
    public static uint IoW(byte type, byte nr, uint size) => Ioc(IoctlDirection.Write, type, nr, size);

    /// <summary>Encodes a typed write-to-kernel <c>_IOW(type, nr, T)</c> request.</summary>
    public static uint IoW<T>(byte type, byte nr) where T : unmanaged =>
        IoW(type, nr, (uint)Unsafe.SizeOf<T>());

    /// <summary>Encodes a bidirectional <c>_IOWR(type, nr, size)</c> request.</summary>
    public static uint IoWR(byte type, byte nr, uint size) => Ioc(IoctlDirection.ReadWrite, type, nr, size);

    /// <summary>Encodes a typed bidirectional <c>_IOWR(type, nr, T)</c> request.</summary>
    public static uint IoWR<T>(byte type, byte nr) where T : unmanaged =>
        IoWR(type, nr, (uint)Unsafe.SizeOf<T>());

    /// <summary>Invokes raw <c>ioctl(2)</c> on <paramref name="fd"/>.</summary>
    public static LinuxResult<int> Invoke(BorrowedFd fd, nuint request, nint arg = 0)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)request, arg);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
    }

    /// <summary>Invokes a typed read <c>ioctl(2)</c> into <paramref name="value"/>.</summary>
    /// <returns>EINVAL if the request's encoded size or direction does not match; otherwise the kernel result.</returns>
    public static LinuxResult InvokeRead<T>(BorrowedFd fd, uint request, out T value) where T : unmanaged
    {
        value = default;
        if (!Matches<T>(request, IoctlDirection.Read)) return LinuxError.InvalidArgument;
        fixed (T* p = &value)
        {
            return LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)request, (nint)p));
        }
    }

    /// <summary>Invokes a typed write <c>ioctl(2)</c> passing <paramref name="value"/>.</summary>
    /// <returns>EINVAL if the request's encoded size or direction does not match; otherwise the kernel result.</returns>
    public static LinuxResult InvokeWrite<T>(BorrowedFd fd, uint request, in T value) where T : unmanaged
    {
        if (!Matches<T>(request, IoctlDirection.Write)) return LinuxError.InvalidArgument;
        T local = value;
        return LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)request, (nint)(&local)));
    }

    /// <summary>Invokes a typed read/write <c>ioctl(2)</c> modifying <paramref name="value"/> in place.</summary>
    /// <returns>EINVAL if the request's encoded size or direction does not match; otherwise the kernel result.</returns>
    public static LinuxResult InvokeReadWrite<T>(BorrowedFd fd, uint request, ref T value) where T : unmanaged
    {
        if (!Matches<T>(request, IoctlDirection.ReadWrite)) return LinuxError.InvalidArgument;
        fixed (T* p = &value)
        {
            return LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)request, (nint)p));
        }
    }

    // Legacy ioctls whose encoding does not describe the payload must use Invoke explicitly.
    private static bool Matches<T>(uint request, IoctlDirection direction) where T : unmanaged =>
        (request >> DirShift) == (uint)direction && ((request >> SizeShift) & 0x3FFFu) == sizeof(T);
}
