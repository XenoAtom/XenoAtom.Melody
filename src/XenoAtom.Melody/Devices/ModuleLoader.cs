// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.IO.Compression;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Single dependency entry parsed from Linux <c>modules.dep</c>.
/// </summary>
/// <param name="ModuleName">Normalized module name (<c>-</c> mapped to <c>_</c>, without <c>.ko*</c> suffix).</param>
/// <param name="RelativePath">Relative path beneath <c>/lib/modules/&lt;release&gt;/</c>.</param>
/// <param name="Dependencies">Direct dependency relative paths.</param>
public sealed record ModuleDependencyEntry(
    string ModuleName,
    string RelativePath,
    IReadOnlyList<string> Dependencies);

/// <summary>
/// Result of loading a single prebuilt kernel module.
/// </summary>
/// <param name="ModulePath">Absolute path to the <c>.ko</c> file.</param>
/// <param name="Loaded">Whether the module loaded (or was already loaded via <c>EEXIST</c>).</param>
/// <param name="AlreadyLoaded">Whether the kernel reported <c>EEXIST</c>.</param>
/// <param name="Error">The Linux error if loading failed.</param>
public sealed record ModuleLoadItemResult(
    string ModulePath,
    bool Loaded,
    bool AlreadyLoaded,
    LinuxError Error);

/// <summary>
/// Aggregate report from loading Stage 1 prebuilt boot modules.
/// </summary>
/// <param name="Items">Individual module load results in execution order.</param>
public sealed record ModuleLoadReport(IReadOnlyList<ModuleLoadItemResult> Items)
{
    /// <summary>Gets a value indicating whether all attempted modules loaded cleanly.</summary>
    public bool AllSucceeded => Items.All(static i => i.Loaded);
}

/// <summary>
/// Parses Linux <c>modules.dep</c> and <c>/etc/melody/boot-modules.list</c> and loads prebuilt <c>.ko</c>
/// kernel modules via <see cref="KernelModule.FinitModule"/> while strictly preserving kernel release matching,
/// vermagic, and module signature enforcement (never passing ignore/force flags). A module gets the options that the command
/// line of the kernel has for it, such as <c>usbcore.autosuspend=-1</c>.
/// </summary>
public sealed class ModuleLoader
{
    /// <summary>Default Stage 1 boot module list path written by <c>InitramfsBuilder.AddBootModules</c>.</summary>
    public const string DefaultBootModulesListPath = "/etc/melody/boot-modules.list";

    /// <summary>Maximum uncompressed module size permitted when falling back to in-memory decompression (128 MiB).</summary>
    public const long MaximumDecompressedModuleBytes = 128L * 1024 * 1024;

    private static readonly Logger Log = LogManager.GetLogger("devices");

    private readonly Func<string, LinuxResult> _moduleLoadDelegate;
    private readonly object _cacheLock = new();
    private readonly HashSet<string> _loadedPaths = new(StringComparer.Ordinal);
    private KernelModuleDatabase? _database;
    private int _usedUserspaceDecompressionFallback;

    /// <summary>
    /// Initializes a new <see cref="ModuleLoader"/> using Linux <c>finit_module(2)</c>.
    /// </summary>
    public ModuleLoader()
    {
        _moduleLoadDelegate = path => LoadFile(path, "");
    }

    /// <summary>
    /// Initializes a new <see cref="ModuleLoader"/> with a custom loader delegate (for deterministic host tests).
    /// </summary>
    /// <param name="moduleLoadDelegate">Delegate invoked for each resolved module path.</param>
    public ModuleLoader(Func<string, LinuxResult> moduleLoadDelegate)
    {
        ArgumentNullException.ThrowIfNull(moduleLoadDelegate);
        _moduleLoadDelegate = moduleLoadDelegate;
    }

    /// <summary>Gets the options for modules of the command line. PID 1 reads them with the first module, because it creates the loader before it mounts <c>/proc</c>.</summary>
    internal ModuleOptions Options { get => field ??= ModuleOptions.Load(); init; }

    /// <summary>Gets the attached <see cref="KernelModuleDatabase"/>, if any.</summary>
    public KernelModuleDatabase? Database => Volatile.Read(ref _database);

    /// <summary>
    /// Gets a value indicating whether the running kernel rejected <c>MODULE_INIT_COMPRESSED_FILE</c>
    /// (lacking <c>CONFIG_MODULE_DECOMPRESS</c>) and <see cref="ModuleLoader"/> fell back to in-memory
    /// <c>memfd</c> decompression for <c>.ko.gz</c> modules.
    /// </summary>
    public bool UsedUserspaceDecompressionFallback => Volatile.Read(ref _usedUserspaceDecompressionFallback) != 0;

    /// <summary>
    /// Attaches a <see cref="KernelModuleDatabase"/> for alias, modalias, and softdep module loading.
    /// </summary>
    public void AttachDatabase(KernelModuleDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        Volatile.Write(ref _database, database);
    }

    /// <summary>
    /// Resolves and loads a kernel module by name, relative path, or alias (including <c>pre:</c>/<c>post:</c> softdeps
    /// and <c>modules.dep</c> hard dependencies) using the attached <see cref="KernelModuleDatabase"/>.
    /// </summary>
    public ModuleLoadReport LoadByNameOrAlias(string nameOrAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrAlias);
        KernelModuleDatabase? db = Database;
        if (db is null)
        {
            return new ModuleLoadReport([]);
        }

        IReadOnlyList<string> plan = db.ResolveLoadPlan(nameOrAlias);
        return plan.Count == 0 ? new ModuleLoadReport([]) : LoadModulePaths(plan);
    }

    /// <summary>
    /// Resolves and loads all kernel modules matching a hardware <c>MODALIAS</c> string via the attached <see cref="KernelModuleDatabase"/>.
    /// </summary>
    public ModuleLoadReport LoadModalias(string modalias) => LoadByNameOrAlias(modalias);

    /// <summary>
    /// Loads the driver of a file system before it is mounted, such as <c>ext4</c> or <c>vfat</c>, with the modules that it needs, such as <c>crc32c</c>.
    /// </summary>
    /// <param name="type">The name that the kernel gives to the file system.</param>
    /// <returns>What was loaded. It is empty without a database, or when the kernel has the driver built in.</returns>
    public ModuleLoadReport LoadFileSystem(string type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ModuleLoadReport report = LoadByNameOrAlias("fs-" + type);
        return report.Items.Count != 0 ? report : LoadByNameOrAlias(type);
    }

    /// <summary>
    /// Parses a Linux <c>modules.dep</c> file into a dictionary keyed by relative path.
    /// </summary>
    /// <param name="modulesDepContent">Raw UTF-8 text of <c>modules.dep</c>.</param>
    /// <returns>Parsed <see cref="ModuleDependencyEntry"/> records.</returns>
    /// <exception cref="InvalidDataException">Thrown on malformed lines or duplicate entries.</exception>
    public static IReadOnlyList<ModuleDependencyEntry> ParseModulesDep(string modulesDepContent)
    {
        ArgumentNullException.ThrowIfNull(modulesDepContent);
        var entries = new List<ModuleDependencyEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? pending = null;

        using var reader = new StringReader(modulesDepContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = pending is not null ? pending + rawLine : rawLine;
            if (line.EndsWith('\\'))
            {
                pending = line[..^1];
                continue;
            }

            pending = null;
            line = line.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                throw new InvalidDataException($"Malformed modules.dep line (missing ':'): '{line}'.");
            }

            string relPath = line[..colon].Trim();
            ValidateRelativeModulePath(relPath);

            if (!seen.Add(relPath))
            {
                throw new InvalidDataException($"Duplicate modules.dep entry '{relPath}'.");
            }

            string depsPart = line[(colon + 1)..].Trim();
            string[] deps = depsPart.Length == 0
                ? []
                : depsPart.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (string dep in deps)
            {
                ValidateRelativeModulePath(dep);
            }

            entries.Add(new ModuleDependencyEntry(NormalizeModuleName(relPath), relPath, deps));
        }

        if (pending is not null)
        {
            throw new InvalidDataException("Unterminated line continuation in modules.dep.");
        }

        return entries;
    }

    /// <summary>
    /// Resolves topological load order for <paramref name="requestedModules"/> from parsed <c>modules.dep</c> entries,
    /// guaranteeing dependencies appear strictly before dependents and rejecting dependency cycles.
    /// </summary>
    public static IReadOnlyList<ModuleDependencyEntry> ResolveLoadOrder(
        IReadOnlyList<ModuleDependencyEntry> entries,
        IEnumerable<string> requestedModules,
        bool ignoreMissing = false)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(requestedModules);

        var byPath = new Dictionary<string, ModuleDependencyEntry>(StringComparer.Ordinal);
        var byName = new Dictionary<string, ModuleDependencyEntry>(StringComparer.Ordinal);
        foreach (ModuleDependencyEntry e in entries)
        {
            byPath[e.RelativePath] = e;
            byName[e.ModuleName] = e;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<ModuleDependencyEntry>();

        void Visit(ModuleDependencyEntry entry)
        {
            if (visited.Contains(entry.RelativePath))
            {
                return;
            }

            if (!visiting.Add(entry.RelativePath))
            {
                throw new InvalidDataException($"Circular kernel module dependency involving '{entry.RelativePath}'.");
            }

            foreach (string depPath in entry.Dependencies)
            {
                if (!byPath.TryGetValue(depPath, out ModuleDependencyEntry? depEntry))
                {
                    throw new InvalidDataException($"Module '{entry.RelativePath}' depends on missing module '{depPath}'.");
                }

                Visit(depEntry);
            }

            visiting.Remove(entry.RelativePath);
            visited.Add(entry.RelativePath);
            ordered.Add(entry);
        }

        foreach (string req in requestedModules)
        {
            if (string.IsNullOrWhiteSpace(req))
            {
                continue;
            }

            string trimmed = req.Trim().TrimStart('/');
            if (!byPath.TryGetValue(trimmed, out ModuleDependencyEntry? entry))
            {
                string norm = NormalizeModuleName(trimmed);
                byName.TryGetValue(norm, out entry);
            }

            if (entry is null)
            {
                if (ignoreMissing)
                {
                    continue;
                }

                throw new InvalidDataException($"Requested kernel module '{req}' was not found in modules.dep.");
            }

            Visit(entry);
        }

        return ordered;
    }

    /// <summary>
    /// Loads every module listed in <paramref name="bootModulesListPath"/> (one absolute <c>.ko</c> path per line).
    /// </summary>
    public ModuleLoadReport LoadFromBootList(string bootModulesListPath = DefaultBootModulesListPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bootModulesListPath);
        if (!File.Exists(bootModulesListPath))
        {
            return new ModuleLoadReport([]);
        }

        string[] lines = File.ReadAllLines(bootModulesListPath, Encoding.UTF8);
        var paths = new List<string>(lines.Length);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            paths.Add(line);
        }

        return LoadModulePaths(paths);
    }

    /// <summary>
    /// Resolves and loads requested modules from <paramref name="modulesRootDirectory"/> (typically <c>/lib/modules/&lt;release&gt;</c>)
    /// using its <c>modules.dep</c> dependency graph.
    /// </summary>
    public ModuleLoadReport LoadWithDependencies(
        string modulesRootDirectory,
        IEnumerable<string> requestedModules,
        bool ignoreMissing = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRootDirectory);
        ArgumentNullException.ThrowIfNull(requestedModules);

        string depPath = Path.Combine(modulesRootDirectory, "modules.dep");
        if (!File.Exists(depPath))
        {
            return new ModuleLoadReport([]);
        }

        IReadOnlyList<ModuleDependencyEntry> entries = ParseModulesDep(File.ReadAllText(depPath, Encoding.UTF8));
        IReadOnlyList<ModuleDependencyEntry> plan = ResolveLoadOrder(entries, requestedModules, ignoreMissing);

        string root = modulesRootDirectory.TrimEnd('/', '\\');
        var paths = new List<string>(plan.Count);
        foreach (ModuleDependencyEntry item in plan)
        {
            paths.Add($"{root}/{item.RelativePath}");
        }

        return LoadModulePaths(paths);
    }

    /// <summary>
    /// Sequentially loads the specified absolute <c>.ko</c> module paths.
    /// Treats <see cref="LinuxError.FileExists"/> (<c>EEXIST</c>) as idempotent success.
    /// </summary>
    public ModuleLoadReport LoadModulePaths(IEnumerable<string> modulePaths)
    {
        ArgumentNullException.ThrowIfNull(modulePaths);
        var results = new List<ModuleLoadItemResult>();

        foreach (string path in modulePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\0'))
            {
                results.Add(new ModuleLoadItemResult(path, false, false, LinuxError.InvalidArgument));
                continue;
            }

            bool alreadyCached;
            lock (_cacheLock)
            {
                alreadyCached = _loadedPaths.Contains(path);
            }

            if (alreadyCached)
            {
                results.Add(new ModuleLoadItemResult(path, true, AlreadyLoaded: true, LinuxError.None));
                continue;
            }

            LinuxResult res = _moduleLoadDelegate(path);
            if (res.IsSuccess)
            {
                lock (_cacheLock)
                {
                    _loadedPaths.Add(path);
                }

                results.Add(new ModuleLoadItemResult(path, true, AlreadyLoaded: false, LinuxError.None));
            }
            else if (res.Error == LinuxError.FileExists)
            {
                lock (_cacheLock)
                {
                    _loadedPaths.Add(path);
                }

                results.Add(new ModuleLoadItemResult(path, true, AlreadyLoaded: true, LinuxError.None));
            }
            else
            {
                results.Add(new ModuleLoadItemResult(path, false, AlreadyLoaded: false, res.Error));
            }
        }

        return new ModuleLoadReport(results);
    }

    /// <summary>
    /// Loads one module that has no dependency, with parameters.
    /// </summary>
    /// <param name="modulePath">The absolute path of the module.</param>
    /// <param name="parameters">The parameters, such as <c>name=value</c>, separated by spaces. Those of the command line of the kernel follow, and win.</param>
    /// <returns>The result of the kernel: <see cref="LinuxError.FileExists"/> if the module is already loaded.</returns>
    /// <exception cref="ArgumentException"><paramref name="modulePath"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="parameters"/> is null.</exception>
    public LinuxResult LoadFile(string modulePath, string parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulePath);
        ArgumentNullException.ThrowIfNull(parameters);
        string options = Options.Get(modulePath);
        if (options.Length == 0) return LoadSingleModuleViaFinit(modulePath, Encoding.UTF8.GetBytes(parameters));

        LinuxResult result = LoadSingleModuleViaFinit(modulePath, Encoding.UTF8.GetBytes(parameters.Length == 0 ? options : $"{parameters} {options}"));
        string module = NormalizeModuleName(modulePath);
        if (result.IsSuccess) Log.Info($"The module '{module}' got the options '{options}' of the kernel command line.");
        else if (result.Error != LinuxError.FileExists) Log.Warn($"The module '{module}' does not start with the options '{options}' of the kernel command line: {result.Error}");
        return result;
    }

    /// <summary>
    /// Loads one module of the running kernel that has no dependency, with parameters. It needs no database, so it also works before
    /// the devices are initialized.
    /// </summary>
    /// <param name="kernelRelease">The release of the running kernel.</param>
    /// <param name="relativePath">The path in the folder of this release, such as <c>kernel/fs/efivarfs/efivarfs.ko</c>. The file can also be compressed.</param>
    /// <param name="parameters">The parameters, such as <c>name=value</c>, separated by spaces.</param>
    /// <returns>Success, also for a module that is already loaded, <see cref="LinuxError.NoSuchFileOrDirectory"/> when the kernel has no such module, or the error of the kernel.</returns>
    /// <exception cref="ArgumentException">A path is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="parameters"/> is null.</exception>
    public LinuxResult LoadFromKernel(string kernelRelease, string relativePath, string parameters = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelRelease);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        string path = $"/lib/modules/{kernelRelease}/{relativePath}";
        string? file = new[] { path, path + ".gz", path + ".zst", path + ".xz" }.FirstOrDefault(File.Exists);
        if (file is null) return LinuxError.NoSuchFileOrDirectory;
        LinuxResult loaded = LoadFile(file, parameters);
        return loaded.Error == LinuxError.FileExists ? LinuxResult.Success : loaded;
    }

    /// <summary>
    /// Normalizes a module filename or relative path (strips directory and <c>.ko*</c> extension, maps <c>-</c> to <c>_</c>).
    /// </summary>
    public static string NormalizeModuleName(string moduleNameOrPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleNameOrPath);
        int slash = moduleNameOrPath.LastIndexOf('/');
        string name = slash >= 0 ? moduleNameOrPath[(slash + 1)..] : moduleNameOrPath;

        if (name.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^6];
        }
        else if (name.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^7];
        }
        else if (name.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^6];
        }
        else if (name.EndsWith(".ko", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }

        return name.Replace('-', '_');
    }

    private static void ValidateRelativeModulePath(string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath) ||
            relPath.StartsWith('/') ||
            relPath.Contains('\\') ||
            relPath.Contains("..", StringComparison.Ordinal) ||
            relPath.Contains('\0'))
        {
            throw new InvalidDataException($"Invalid relative module path '{relPath}' in modules.dep.");
        }
    }

    private LinuxResult LoadSingleModuleViaFinit(string modulePath, byte[] parameters)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return LinuxError.OperationNotSupported;
        }

        // Open read-only without following symlinks and with O_CLOEXEC.
        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NoFollow);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(modulePath), in how);
        if (openRes.IsError)
        {
            return openRes.Error;
        }

        using OwnedFd moduleFd = openRes.Value;
        using FdLease lease = moduleFd.Borrow();

        // Never set IgnoreVerMagic or IgnoreModVersions — preserve kernel release & signature enforcement!
        bool isGzip = modulePath.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase);
        bool isZstd = modulePath.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase);
        bool isCompressed = isGzip || isZstd ||
            modulePath.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase);

        ModuleInitFlags flags = isCompressed ? ModuleInitFlags.CompressedFile : ModuleInitFlags.None;
        LinuxResult result = KernelModule.FinitModule(lease.Fd, parameters, flags);

        // Primary contract: kernel supports CONFIG_MODULE_DECOMPRESS (MODULE_INIT_COMPRESSED_FILE).
        // Compatibility fallback: if a distro kernel (e.g. Alpine linux-lts) ships .ko.gz or .ko.zst
        // without CONFIG_MODULE_DECOMPRESS=y, finit_module returns EOPNOTSUPP or EINVAL.
        // Stream-decompress into a sealed read-only memfd and load via finit_module without touching disk.
        if ((isGzip || isZstd) && result.IsError &&
            (result.Error == LinuxError.OperationNotSupported || result.Error == LinuxError.InvalidArgument))
        {
            LinuxResult fallbackResult = LoadCompressedModuleViaMemFd(modulePath, isZstd, parameters);
            if (fallbackResult.IsSuccess || fallbackResult.Error == LinuxError.FileExists)
            {
                Volatile.Write(ref _usedUserspaceDecompressionFallback, 1);
            }

            return fallbackResult;
        }

        return result;
    }

    private static LinuxResult LoadCompressedModuleViaMemFd(string modulePath, bool isZstd, byte[] parameters)
    {
        var memRes = MemFd.Create("melody-kmod"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing | MemFdFlags.NoExecSeal);
        if (memRes.IsError)
        {
            // Retry without MFD_NOEXEC_SEAL on older kernels.
            memRes = MemFd.Create("melody-kmod"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing);
            if (memRes.IsError)
            {
                return memRes.Error;
            }
        }

        OwnedFd? writableMemFd = memRes.Value;
        OwnedFd? roMemFd = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using (FdLease writeLease = writableMemFd.Borrow())
            {
                using var compressedStream = new FileStream(modulePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using Stream decompressor = isZstd
                    ? new ZstandardStream(compressedStream, CompressionMode.Decompress)
                    : new GZipStream(compressedStream, CompressionMode.Decompress);

                long totalWritten = 0;
                bool checkedElf = false;
                int read;
                while ((read = decompressor.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (!checkedElf)
                    {
                        if (read < 4 || buffer[0] != 0x7F || buffer[1] != (byte)'E' || buffer[2] != (byte)'L' || buffer[3] != (byte)'F')
                        {
                            return LinuxError.ExecFormatError;
                        }

                        checkedElf = true;
                    }

                    if (read > MaximumDecompressedModuleBytes - totalWritten)
                    {
                        return LinuxError.FileTooLarge;
                    }

                    int offset = 0;
                    while (offset < read)
                    {
                        var writeRes = LinuxIO.Write(writeLease.Fd, buffer.AsSpan(offset, read - offset));
                        if (writeRes.IsError)
                        {
                            if (writeRes.Error == LinuxError.Interrupted)
                            {
                                continue;
                            }

                            return writeRes.Error;
                        }

                        offset += writeRes.Value;
                        totalWritten += writeRes.Value;
                    }
                }

                if (!checkedElf)
                {
                    return LinuxError.ExecFormatError;
                }

                // Seal the in-memory module before reopening read-only.
                _ = MemFd.AddSeals(writeLease.Fd, FileSeals.Write | FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal);

                // kernel_read_file() inside finit_module calls deny_write_access(file), which returns ETXTBSY
                // if any writable FD to the memfd remains open. Reopen /proc/self/fd/<N> O_RDONLY first,
                // then close the writable memfd before calling finit_module(2).
                string procFdPath = $"/proc/self/fd/{writeLease.Fd.RawFd}";
                OpenHow roHow = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec);
                var roRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(procFdPath), in roHow);
                if (roRes.IsError)
                {
                    return roRes.Error;
                }

                roMemFd = roRes.Value;
            }

            writableMemFd.Dispose();
            writableMemFd = null;

            using (roMemFd)
            using (FdLease roLease = roMemFd.Borrow())
            {
                return KernelModule.FinitModule(roLease.Fd, parameters, ModuleInitFlags.None);
            }
        }
        catch (InvalidDataException)
        {
            return LinuxError.ExecFormatError;
        }
        catch (IOException)
        {
            return LinuxError.IOError;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            writableMemFd?.Dispose();
            roMemFd?.Dispose();
        }
    }
}
