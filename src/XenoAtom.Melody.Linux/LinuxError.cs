namespace XenoAtom.Melody.Linux;

/// <summary>
/// Represents a Linux kernel errno value (positive integer) returned from raw kernel syscalls.
/// </summary>
/// <param name="Code">The positive Linux errno number (for example, <c>2</c> for <c>ENOENT</c>).</param>
public readonly record struct LinuxError(int Code) : ISpanFormattable
{
    /// <summary>
    /// Maximum positive Linux errno encoded in raw kernel syscall return values (<c>[-4095..-1]</c>).
    /// </summary>
    public const int MaxKernelErrno = 4095;

    /// <summary>No error (<c>0</c>).</summary>
    public static readonly LinuxError None = new(0);

    /// <summary>Operation not permitted (<c>EPERM</c> = 1).</summary>
    public static readonly LinuxError OperationNotPermitted = new(1);

    /// <summary>No such file or directory (<c>ENOENT</c> = 2).</summary>
    public static readonly LinuxError NoSuchFileOrDirectory = new(2);

    /// <summary>No such process (<c>ESRCH</c> = 3).</summary>
    public static readonly LinuxError NoSuchProcess = new(3);

    /// <summary>Interrupted system call (<c>EINTR</c> = 4).</summary>
    public static readonly LinuxError Interrupted = new(4);

    /// <summary>Input/output error (<c>EIO</c> = 5).</summary>
    public static readonly LinuxError IOError = new(5);

    /// <summary>No such device or address (<c>ENXIO</c> = 6).</summary>
    public static readonly LinuxError NoSuchDeviceOrAddress = new(6);

    /// <summary>Argument list too long (<c>E2BIG</c> = 7).</summary>
    public static readonly LinuxError ArgumentListTooLong = new(7);

    /// <summary>Exec format error (<c>ENOEXEC</c> = 8).</summary>
    public static readonly LinuxError ExecFormatError = new(8);

    /// <summary>Bad file descriptor (<c>EBADF</c> = 9).</summary>
    public static readonly LinuxError BadFileDescriptor = new(9);

    /// <summary>No child processes (<c>ECHILD</c> = 10).</summary>
    public static readonly LinuxError NoChildProcesses = new(10);

    /// <summary>Resource temporarily unavailable / try again (<c>EAGAIN</c> / <c>EWOULDBLOCK</c> = 11).</summary>
    public static readonly LinuxError TryAgain = new(11);

    /// <summary>Cannot allocate memory (<c>ENOMEM</c> = 12).</summary>
    public static readonly LinuxError OutOfMemory = new(12);

    /// <summary>Permission denied (<c>EACCES</c> = 13).</summary>
    public static readonly LinuxError PermissionDenied = new(13);

    /// <summary>Bad address (<c>EFAULT</c> = 14).</summary>
    public static readonly LinuxError BadAddress = new(14);

    /// <summary>Device or resource busy (<c>EBUSY</c> = 16).</summary>
    public static readonly LinuxError Busy = new(16);

    /// <summary>File exists (<c>EEXIST</c> = 17).</summary>
    public static readonly LinuxError FileExists = new(17);

    /// <summary>Invalid cross-device link (<c>EXDEV</c> = 18).</summary>
    public static readonly LinuxError CrossDeviceLink = new(18);

    /// <summary>No such device (<c>ENODEV</c> = 19).</summary>
    public static readonly LinuxError NoSuchDevice = new(19);

    /// <summary>Not a directory (<c>ENOTDIR</c> = 20).</summary>
    public static readonly LinuxError NotADirectory = new(20);

    /// <summary>Is a directory (<c>EISDIR</c> = 21).</summary>
    public static readonly LinuxError IsADirectory = new(21);

    /// <summary>Invalid argument (<c>EINVAL</c> = 22).</summary>
    public static readonly LinuxError InvalidArgument = new(22);

    /// <summary>Too many open files in system (<c>ENFILE</c> = 23).</summary>
    public static readonly LinuxError FileTableOverflow = new(23);

    /// <summary>Too many open files (<c>EMFILE</c> = 24).</summary>
    public static readonly LinuxError TooManyOpenFiles = new(24);

    /// <summary>Inappropriate ioctl for device (<c>ENOTTY</c> = 25).</summary>
    public static readonly LinuxError InappropriateIoctl = new(25);

    /// <summary>File too large (<c>EFBIG</c> = 27).</summary>
    public static readonly LinuxError FileTooLarge = new(27);

    /// <summary>No space left on device (<c>ENOSPC</c> = 28).</summary>
    public static readonly LinuxError NoSpaceLeft = new(28);

    /// <summary>Illegal seek (<c>ESPIPE</c> = 29).</summary>
    public static readonly LinuxError IllegalSeek = new(29);

    /// <summary>Read-only file system (<c>EROFS</c> = 30).</summary>
    public static readonly LinuxError ReadOnlyFileSystem = new(30);

    /// <summary>Broken pipe (<c>EPIPE</c> = 32).</summary>
    public static readonly LinuxError BrokenPipe = new(32);

    /// <summary>Numerical result out of range (<c>ERANGE</c> = 34).</summary>
    public static readonly LinuxError OutOfRange = new(34);

    /// <summary>File name too long (<c>ENAMETOOLONG</c> = 36).</summary>
    public static readonly LinuxError NameTooLong = new(36);

    /// <summary>Function not implemented (<c>ENOSYS</c> = 38).</summary>
    public static readonly LinuxError FunctionNotImplemented = new(38);

    /// <summary>Directory not empty (<c>ENOTEMPTY</c> = 39).</summary>
    public static readonly LinuxError DirectoryNotEmpty = new(39);

    /// <summary>Too many levels of symbolic links (<c>ELOOP</c> = 40).</summary>
    public static readonly LinuxError TooManySymbolicLinks = new(40);

    /// <summary>No message of desired type (<c>ENOMSG</c> = 42).</summary>
    public static readonly LinuxError NoMessage = new(42);

    /// <summary>Protocol error (<c>EPROTO</c> = 71).</summary>
    public static readonly LinuxError ProtocolError = new(71);

    /// <summary>Bad message (<c>EBADMSG</c> = 74).</summary>
    public static readonly LinuxError BadMessage = new(74);

    /// <summary>Value too large for defined data type (<c>EOVERFLOW</c> = 75).</summary>
    public static readonly LinuxError Overflow = new(75);

    /// <summary>Socket operation on non-socket (<c>ENOTSOCK</c> = 88).</summary>
    public static readonly LinuxError NotASocket = new(88);

    /// <summary>Message too long (<c>EMSGSIZE</c> = 90).</summary>
    public static readonly LinuxError MessageTooLong = new(90);

    /// <summary>Protocol not available (<c>ENOPROTOOPT</c> = 92).</summary>
    public static readonly LinuxError ProtocolNotAvailable = new(92);

    /// <summary>Protocol not supported (<c>EPROTONOSUPPORT</c> = 93).</summary>
    public static readonly LinuxError ProtocolNotSupported = new(93);

    /// <summary>Operation not supported (<c>EOPNOTSUPP</c> = 95).</summary>
    public static readonly LinuxError OperationNotSupported = new(95);

    /// <summary>Address family not supported (<c>EAFNOSUPPORT</c> = 97).</summary>
    public static readonly LinuxError AddressFamilyNotSupported = new(97);

    /// <summary>Address already in use (<c>EADDRINUSE</c> = 98).</summary>
    public static readonly LinuxError AddressInUse = new(98);

    /// <summary>Cannot assign requested address (<c>EADDRNOTAVAIL</c> = 99).</summary>
    public static readonly LinuxError AddressNotAvailable = new(99);

    /// <summary>Software caused connection abort (<c>ECONNABORTED</c> = 103).</summary>
    public static readonly LinuxError ConnectionAborted = new(103);

    /// <summary>Connection reset by peer (<c>ECONNRESET</c> = 104).</summary>
    public static readonly LinuxError ConnectionReset = new(104);

    /// <summary>No buffer space available (<c>ENOBUFS</c> = 105).</summary>
    public static readonly LinuxError NoBufferSpace = new(105);

    /// <summary>Transport endpoint is already connected (<c>EISCONN</c> = 106).</summary>
    public static readonly LinuxError AlreadyConnected = new(106);

    /// <summary>Transport endpoint is not connected (<c>ENOTCONN</c> = 107).</summary>
    public static readonly LinuxError NotConnected = new(107);

    /// <summary>Connection timed out (<c>ETIMEDOUT</c> = 110).</summary>
    public static readonly LinuxError TimedOut = new(110);

    /// <summary>Connection refused (<c>ECONNREFUSED</c> = 111).</summary>
    public static readonly LinuxError ConnectionRefused = new(111);

    /// <summary>Operation now in progress (<c>EINPROGRESS</c> = 115).</summary>
    public static readonly LinuxError InProgress = new(115);

    /// <summary>Operation canceled (<c>ECANCELED</c> = 125).</summary>
    public static readonly LinuxError Canceled = new(125);

    /// <summary>
    /// Gets the symbolic POSIX/Linux errno name when known, or <c>ERRNO_&lt;Code&gt;</c>.
    /// </summary>
    public string Name => Code switch
    {
        0 => "NONE",
        1 => "EPERM",
        2 => "ENOENT",
        3 => "ESRCH",
        4 => "EINTR",
        5 => "EIO",
        6 => "ENXIO",
        7 => "E2BIG",
        8 => "ENOEXEC",
        9 => "EBADF",
        10 => "ECHILD",
        11 => "EAGAIN",
        12 => "ENOMEM",
        13 => "EACCES",
        14 => "EFAULT",
        16 => "EBUSY",
        17 => "EEXIST",
        18 => "EXDEV",
        19 => "ENODEV",
        20 => "ENOTDIR",
        21 => "EISDIR",
        22 => "EINVAL",
        23 => "ENFILE",
        24 => "EMFILE",
        25 => "ENOTTY",
        27 => "EFBIG",
        28 => "ENOSPC",
        29 => "ESPIPE",
        30 => "EROFS",
        32 => "EPIPE",
        34 => "ERANGE",
        36 => "ENAMETOOLONG",
        38 => "ENOSYS",
        39 => "ENOTEMPTY",
        40 => "ELOOP",
        42 => "ENOMSG",
        71 => "EPROTO",
        74 => "EBADMSG",
        75 => "EOVERFLOW",
        88 => "ENOTSOCK",
        90 => "EMSGSIZE",
        92 => "ENOPROTOOPT",
        93 => "EPROTONOSUPPORT",
        95 => "EOPNOTSUPP",
        97 => "EAFNOSUPPORT",
        98 => "EADDRINUSE",
        99 => "EADDRNOTAVAIL",
        104 => "ECONNRESET",
        105 => "ENOBUFS",
        106 => "EISCONN",
        107 => "ENOTCONN",
        110 => "ETIMEDOUT",
        111 => "ECONNREFUSED",
        115 => "EINPROGRESS",
        125 => "ECANCELED",
        _ => $"ERRNO_{Code}",
    };

    /// <summary>
    /// Determines whether a raw Linux kernel syscall return value lies in the kernel error range <c>[-4095..-1]</c>.
    /// Valid high-bit virtual memory addresses (such as from <c>mmap</c>) return <see langword="false"/>.
    /// </summary>
    /// <param name="rawResult">The raw signed integer return value from a kernel syscall.</param>
    /// <returns><see langword="true"/> if <paramref name="rawResult"/> encodes a kernel errno; otherwise <see langword="false"/>.</returns>
    public static bool IsErrorReturn(nint rawResult) =>
        (nuint)rawResult >= unchecked((nuint)(-(nint)MaxKernelErrno));

    /// <summary>
    /// Attempts to decode a raw Linux kernel syscall return value into a <see cref="LinuxError"/>.
    /// </summary>
    /// <param name="rawResult">The raw signed integer return value from a kernel syscall.</param>
    /// <param name="error">When this method returns <see langword="true"/>, receives the positive Linux errno.</param>
    /// <returns><see langword="true"/> if <paramref name="rawResult"/> encodes an error; otherwise <see langword="false"/>.</returns>
    public static bool TryGetError(nint rawResult, out LinuxError error)
    {
        if (IsErrorReturn(rawResult))
        {
            error = new LinuxError((int)(-rawResult));
            return true;
        }

        error = default;
        return false;
    }

    /// <summary>
    /// Returns a formatted representation of the Linux error.
    /// </summary>
    public override string ToString() => $"{Name} ({Code})";

    /// <inheritdoc />
    /// <remarks>The format and the provider are ignored.</remarks>
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <inheritdoc />
    /// <remarks>The format and the provider are ignored.</remarks>
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider) =>
        destination.TryWrite($"{Name} ({Code})", out charsWritten);
}
