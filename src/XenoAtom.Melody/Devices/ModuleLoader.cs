// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;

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
/// vermagic, and module signature enforcement (never passing ignore/force flags).
/// </summary>
public sealed class ModuleLoader
{
    /// <summary>Default Stage 1 boot module list path written by <c>InitramfsBuilder.AddBootModules</c>.</summary>
    public const string DefaultBootModulesListPath = "/etc/melody/boot-modules.list";

    private readonly Func<string, LinuxResult> _moduleLoadDelegate;

    /// <summary>
    /// Initializes a new <see cref="ModuleLoader"/> using Linux <c>finit_module(2)</c>.
    /// </summary>
    public ModuleLoader()
        : this(LoadSingleModuleViaFinit)
    {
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

            LinuxResult res = _moduleLoadDelegate(path);
            if (res.IsSuccess)
            {
                results.Add(new ModuleLoadItemResult(path, true, AlreadyLoaded: false, LinuxError.None));
            }
            else if (res.Error == LinuxError.FileExists)
            {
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

    private static LinuxResult LoadSingleModuleViaFinit(string modulePath)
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
        ModuleInitFlags flags = ModuleInitFlags.None;
        if (modulePath.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase) ||
            modulePath.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase) ||
            modulePath.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase))
        {
            flags = ModuleInitFlags.CompressedFile;
        }

        return KernelModule.FinitModule(lease.Fd, ReadOnlySpan<byte>.Empty, flags);
    }
}
