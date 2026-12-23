namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Flags for <c>finit_module(2)</c>.
/// </summary>
[Flags]
public enum ModuleInitFlags : int
{
    /// <summary>No flags (uncompressed ELF kernel module).</summary>
    None = 0,
    /// <summary>Ignore symbol version hashes (<c>MODULE_INIT_IGNORE_MODVERSIONS</c>).</summary>
    IgnoreModVersions = 1,
    /// <summary>Ignore kernel version magic (<c>MODULE_INIT_IGNORE_VERMAGIC</c>).</summary>
    IgnoreVerMagic = 2,
    /// <summary>Module file is compressed (e.g. zstd/xz/gzip) and should be decompressed in-kernel (<c>MODULE_INIT_COMPRESSED_FILE</c>).</summary>
    CompressedFile = 4,
}

/// <summary>
/// Flags for <c>delete_module(2)</c>.
/// </summary>
[Flags]
public enum DeleteModuleFlags : int
{
    /// <summary>Standard unload.</summary>
    None = 0,
    /// <summary>Fail immediately with <c>EWOULDBLOCK</c> if module is in use (<c>O_NONBLOCK</c>).</summary>
    NonBlocking = 0x800,
    /// <summary>Force unload (<c>O_TRUNC</c>).</summary>
    Force = 0x200,
}

/// <summary>
/// Linux kernel module loading and unloading wrappers (<c>finit_module(2)</c>, <c>delete_module(2)</c>).
/// </summary>
public static unsafe class KernelModule
{
    /// <summary>
    /// Loads a kernel module directly from an open file descriptor via <c>finit_module(2)</c>.
    /// </summary>
    /// <param name="moduleFd">Open file descriptor referencing the module image.</param>
    /// <param name="paramValues">Optional UTF-8 space-separated module parameters (empty for none).</param>
    /// <param name="flags">Module initialization flags (for example <see cref="ModuleInitFlags.CompressedFile"/>).</param>
    /// <returns><see cref="LinuxResult.Success"/> on success or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult FinitModule(
        BorrowedFd moduleFd,
        ReadOnlySpan<byte> paramValues = default,
        ModuleInitFlags flags = ModuleInitFlags.None)
    {
        if (!LinuxPath.TryValidate(paramValues, allowEmpty: true, out var err))
        {
            return err;
        }

        Span<byte> buf = paramValues.Length < 512
            ? stackalloc byte[512]
            : new byte[paramValues.Length + 1];
        paramValues.CopyTo(buf);
        buf[paramValues.Length] = 0;

        fixed (byte* pParams = buf)
        {
            nint raw = LinuxSyscall.Syscall3(
                LinuxSyscallId.FinitModule,
                moduleFd.RawFd,
                (nint)pParams,
                (int)flags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Unloads a loaded kernel module by name via <c>delete_module(2)</c>.
    /// </summary>
    public static LinuxResult DeleteModule(ReadOnlySpan<byte> moduleName, DeleteModuleFlags flags = DeleteModuleFlags.NonBlocking)
    {
        if (!LinuxPath.TryValidate(moduleName, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = stackalloc byte[Math.Min(moduleName.Length + 1, 256)];
        if (moduleName.Length >= 256)
        {
            return LinuxError.NameTooLong;
        }

        moduleName.CopyTo(buf);
        buf[moduleName.Length] = 0;

        fixed (byte* pName = buf)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.DeleteModule, (nint)pName, (int)flags);
            return LinuxResult.FromRaw(raw);
        }
    }
}
