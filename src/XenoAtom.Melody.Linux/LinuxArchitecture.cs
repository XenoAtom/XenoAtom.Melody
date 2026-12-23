using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux;

/// <summary>
/// Supported 64-bit little-endian Linux CPU architectures.
/// </summary>
public enum LinuxArchitecture
{
    /// <summary>
    /// Unknown or unsupported architecture.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// 64-bit x86 (<c>x86_64</c>).
    /// </summary>
    X64 = 1,

    /// <summary>
    /// 64-bit ARM (<c>aarch64</c>).
    /// </summary>
    Arm64 = 2,
}

/// <summary>
/// Provides runtime platform, architecture, and page-size metadata for Linux UAPI operations.
/// </summary>
public static class LinuxRuntimeInfo
{
    /// <summary>
    /// Gets a value indicating whether the current process is executing on Linux.
    /// </summary>
    public static bool IsLinux => OperatingSystem.IsLinux();

    /// <summary>
    /// Gets the current process architecture mapped to <see cref="LinuxArchitecture"/>.
    /// </summary>
    public static LinuxArchitecture CurrentArchitecture => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => LinuxArchitecture.X64,
        Architecture.Arm64 => LinuxArchitecture.Arm64,
        _ => LinuxArchitecture.Unknown,
    };

    /// <summary>
    /// Gets a value indicating whether the current host is a supported 64-bit little-endian Linux target.
    /// </summary>
    public static bool IsSupportedLinuxTarget =>
        IsLinux &&
        BitConverter.IsLittleEndian &&
        CurrentArchitecture is LinuxArchitecture.X64 or LinuxArchitecture.Arm64;

    /// <summary>
    /// Gets the OS memory page size in bytes. Always query this value instead of assuming 4 KiB, especially on ARM64.
    /// </summary>
    public static int PageSize => Environment.SystemPageSize;
}
