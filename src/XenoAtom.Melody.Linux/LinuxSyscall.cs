using System.Reflection;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux;

/// <summary>
/// Low-level P/Invoke bindings to the freestanding <c>libxenoatom_melody_linux.so</c> native shim.
/// </summary>
public static unsafe partial class LinuxSyscall
{
    /// <summary>
    /// Logical library name used for <see cref="LibraryImportAttribute"/> resolution.
    /// </summary>
    public const string LibraryName = "xenoatom_melody_linux";

    /// <summary>
    /// Expected ABI version exported by <c>xenolinux_abi_version</c>. It goes up with every change of an exported function or
    /// of a structure, together with <c>XENOLINUX_ABI_VERSION</c>: a library with another version is not used.
    /// </summary>
    public const uint ExpectedAbiVersion = 4u;

    private static string? _explicitLibraryPath;

    static LinuxSyscall()
    {
        NativeLibrary.SetDllImportResolver(typeof(LinuxSyscall).Assembly, ResolveNativeLibrary);
    }

    /// <summary>
    /// Configures an explicit file path to <c>libxenoatom_melody_linux.so</c> for the <see cref="DllImportResolver"/>.
    /// Failure to load a configured path does not fall back to another library.
    /// Must be called before the first native syscall invocation.
    /// </summary>
    /// <param name="libraryPath">Full path to <c>libxenoatom_melody_linux.so</c>, or <see langword="null"/> to use default search order.</param>
    public static void SetNativeLibraryPath(string? libraryPath)
    {
        Volatile.Write(ref _explicitLibraryPath, libraryPath);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        string? explicitPath = Volatile.Read(ref _explicitLibraryPath);
        if (!string.IsNullOrEmpty(explicitPath))
        {
            return CheckVersion(NativeLibrary.Load(explicitPath), explicitPath);
        }

        string? envPath = Environment.GetEnvironmentVariable("XENOATOM_MELODY_LINUX_SHIM_PATH");
        if (!string.IsNullOrEmpty(envPath))
        {
            return CheckVersion(NativeLibrary.Load(envPath), envPath);
        }

        if (NativeLibrary.TryLoad("libxenoatom_melody_linux.so", assembly, searchPath, out IntPtr defaultHandle))
        {
            return CheckVersion(defaultHandle, "libxenoatom_melody_linux.so");
        }

        if (NativeLibrary.TryLoad("libxenoatom_melody_linux.so.1", assembly, searchPath, out IntPtr versionedHandle))
        {
            return CheckVersion(versionedHandle, "libxenoatom_melody_linux.so.1");
        }

        string rid = LinuxRuntimeInfo.CurrentArchitecture switch
        {
            LinuxArchitecture.X64 => "linux-x64",
            LinuxArchitecture.Arm64 => "linux-arm64",
            _ => string.Empty,
        };

        string baseDir = AppContext.BaseDirectory;
        ReadOnlySpan<string> candidates = string.IsNullOrEmpty(rid)
            ?
            [
                Path.Combine(baseDir, "libxenoatom_melody_linux.so"),
                "/usr/lib/melody/libxenoatom_melody_linux.so",
                "/lib/libxenoatom_melody_linux.so",
            ]
            :
            [
                Path.Combine(baseDir, "libxenoatom_melody_linux.so"),
                Path.Combine(baseDir, "runtimes", rid, "native", "libxenoatom_melody_linux.so"),
                "/usr/lib/melody/libxenoatom_melody_linux.so",
                "/lib/libxenoatom_melody_linux.so",
            ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr candidateHandle))
            {
                return CheckVersion(candidateHandle, candidate);
            }
        }

        return IntPtr.Zero;
    }

    // An old copy in an output folder would otherwise refuse each structure that has changed, with nothing but EINVAL.
    private static IntPtr CheckVersion(IntPtr library, string path)
    {
        uint? version = NativeLibrary.TryGetExport(library, "xenolinux_abi_version", out IntPtr function) ? ((delegate* unmanaged<uint>)function)() : null;
        if (version == ExpectedAbiVersion)
        {
            return library;
        }

        throw new DllNotFoundException($"The native library '{path}' has {(version is null ? "no interface" : $"version {version} of the interface")}, and XenoAtom.Melody.Linux needs version {ExpectedAbiVersion}. " +
            "It is probably an old copy: delete it and build again, or name a library of the same sources in XENOATOM_MELODY_LINUX_SHIM_PATH.");
    }

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_abi_version")]
    private static partial uint NativeAbiVersion();

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall0")]
    private static partial nint NativeSyscall0(nint nr);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall1")]
    private static partial nint NativeSyscall1(nint nr, nint a1);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall2")]
    private static partial nint NativeSyscall2(nint nr, nint a1, nint a2);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall3")]
    private static partial nint NativeSyscall3(nint nr, nint a1, nint a2, nint a3);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall4")]
    private static partial nint NativeSyscall4(nint nr, nint a1, nint a2, nint a3, nint a4);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall5")]
    private static partial nint NativeSyscall5(nint nr, nint a1, nint a2, nint a3, nint a4, nint a5);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_syscall6")]
    private static partial nint NativeSyscall6(nint nr, nint a1, nint a2, nint a3, nint a4, nint a5, nint a6);

    [LibraryImport(LibraryName, EntryPoint = "xenolinux_spawn")]
    internal static partial int NativeSpawn(void* spec, void* outResult);

    /// <summary>
    /// Queries the ABI version reported by the loaded native shim.
    /// </summary>
    /// <returns>The native shim ABI version.</returns>
    public static uint GetAbiVersion() => NativeAbiVersion();

    /// <summary>Invokes a 0-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall0(LinuxSyscallId id) => NativeSyscall0(SyscallNumbers.GetNumber(id));

    /// <summary>Invokes a 1-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall1(LinuxSyscallId id, nint a1) => NativeSyscall1(SyscallNumbers.GetNumber(id), a1);

    /// <summary>Invokes a 2-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall2(LinuxSyscallId id, nint a1, nint a2) => NativeSyscall2(SyscallNumbers.GetNumber(id), a1, a2);

    /// <summary>Invokes a 3-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall3(LinuxSyscallId id, nint a1, nint a2, nint a3) => NativeSyscall3(SyscallNumbers.GetNumber(id), a1, a2, a3);

    /// <summary>Invokes a 4-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall4(LinuxSyscallId id, nint a1, nint a2, nint a3, nint a4) => NativeSyscall4(SyscallNumbers.GetNumber(id), a1, a2, a3, a4);

    /// <summary>Invokes a 5-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall5(LinuxSyscallId id, nint a1, nint a2, nint a3, nint a4, nint a5) => NativeSyscall5(SyscallNumbers.GetNumber(id), a1, a2, a3, a4, a5);

    /// <summary>Invokes a 6-argument Linux kernel syscall and returns the raw kernel result.</summary>
    public static nint Syscall6(LinuxSyscallId id, nint a1, nint a2, nint a3, nint a4, nint a5, nint a6) => NativeSyscall6(SyscallNumbers.GetNumber(id), a1, a2, a3, a4, a5, a6);

    /// <summary>Invokes a raw 0-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall0(nint nr) => NativeSyscall0(nr);

    /// <summary>Invokes a raw 1-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall1(nint nr, nint a1) => NativeSyscall1(nr, a1);

    /// <summary>Invokes a raw 2-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall2(nint nr, nint a1, nint a2) => NativeSyscall2(nr, a1, a2);

    /// <summary>Invokes a raw 3-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall3(nint nr, nint a1, nint a2, nint a3) => NativeSyscall3(nr, a1, a2, a3);

    /// <summary>Invokes a raw 4-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall4(nint nr, nint a1, nint a2, nint a3, nint a4) => NativeSyscall4(nr, a1, a2, a3, a4);

    /// <summary>Invokes a raw 5-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall5(nint nr, nint a1, nint a2, nint a3, nint a4, nint a5) => NativeSyscall5(nr, a1, a2, a3, a4, a5);

    /// <summary>Invokes a raw 6-argument syscall by numeric syscall number.</summary>
    public static nint RawSyscall6(nint nr, nint a1, nint a2, nint a3, nint a4, nint a5, nint a6) => NativeSyscall6(nr, a1, a2, a3, a4, a5, a6);

    /// <summary>
    /// Closes a raw file descriptor directly via <c>close(2)</c>.
    /// </summary>
    /// <param name="rawFd">The numeric file descriptor to close.</param>
    /// <returns>The raw kernel return value.</returns>
    public static nint CloseRaw(int rawFd) => Syscall1(LinuxSyscallId.Close, rawFd);
}
