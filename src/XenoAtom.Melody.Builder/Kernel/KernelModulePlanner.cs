// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Kernel;

/// <summary>
/// Represents a single resolved kernel module entry from <c>modules.dep</c>.
/// </summary>
/// <param name="ModuleName">Normalized module name (hyphens normalized to underscores, without extension).</param>
/// <param name="RelativePath">Relative path inside <c>/lib/modules/&lt;release&gt;/</c> as recorded in <c>modules.dep</c>.</param>
/// <param name="Dependencies">Direct dependency relative paths as recorded in <c>modules.dep</c>.</param>
public sealed record KernelModuleDepEntry(
    string ModuleName,
    string RelativePath,
    IReadOnlyList<string> Dependencies);

/// <summary>
/// Represents a packaged kernel module preserved in its original kernel format (<c>.ko</c>, <c>.ko.gz</c>, <c>.ko.zst</c>, or <c>.ko.xz</c>)
/// without build-time decompression.
/// </summary>
/// <param name="ModuleName">Normalized module name.</param>
/// <param name="RelativePath">Relative path inside <c>/lib/modules/&lt;release&gt;/</c> matching <c>modules.dep</c>.</param>
/// <param name="Data">Original module payload bytes.</param>
public sealed record PackagedKernelModule(
    string ModuleName,
    string RelativePath,
    byte[] Data);

/// <summary>
/// Complete self-consistent kernel module package for an initramfs image: compressed modules preserved verbatim
/// plus filtered <c>modules.dep</c>, <c>modules.alias</c>, <c>modules.softdep</c>, <c>modules.builtin</c>,
/// <c>modules.order</c>, and optional explicit early boot module paths.
/// </summary>
public sealed class KernelModulePackageSet
{
    /// <summary>Gets the kernel release string (for example <c>6.12.120-0-lts</c>).</summary>
    public required string KernelRelease { get; init; }

    /// <summary>Gets the ordered packaged modules preserved in their original compressed/uncompressed format.</summary>
    public required IReadOnlyList<PackagedKernelModule> Modules { get; init; }

    /// <summary>Gets the filtered <c>modules.dep</c> content matching <see cref="Modules"/>.</summary>
    public required string ModulesDepContent { get; init; }

    /// <summary>Gets the filtered <c>modules.alias</c> content targeting <see cref="Modules"/> and built-ins.</summary>
    public required string ModulesAliasContent { get; init; }

    /// <summary>Gets the filtered <c>modules.softdep</c> content for <see cref="Modules"/>.</summary>
    public required string ModulesSoftDepContent { get; init; }

    /// <summary>Gets the kernel's <c>modules.builtin</c> content.</summary>
    public required string ModulesBuiltinContent { get; init; }

    /// <summary>Gets the filtered <c>modules.order</c> content matching <see cref="Modules"/>.</summary>
    public required string ModulesOrderContent { get; init; }

    /// <summary>
    /// Gets optional explicit early boot module relative paths written to <c>/etc/melody/boot-modules.list</c>
    /// (empty when relying solely on plug-and-play <c>MODALIAS</c> coldplug and on-demand filesystem loading).
    /// </summary>
    public IReadOnlyList<string> EarlyBootModuleRelativePaths { get; init; } = [];
}

/// <summary>
/// Represents a host-decompressed kernel module ready to be packed into initramfs for <c>finit_module</c>.
/// </summary>
/// <param name="ModuleName">Normalized module name.</param>
/// <param name="SourceRelativePath">Original relative path from <c>modules.dep</c> (possibly <c>.ko.gz</c> or <c>.ko.zst</c>).</param>
/// <param name="UncompressedRelativePath">Normalized relative path ending in <c>.ko</c>.</param>
/// <param name="Data">Uncompressed ELF kernel module bytes.</param>
public sealed record PreparedKernelModule(
    string ModuleName,
    string SourceRelativePath,
    string UncompressedRelativePath,
    byte[] Data);

/// <summary>
/// Parses Linux <c>modules.dep</c>, resolves transitive Stage 1 boot module dependencies in topological load order,
/// and host-decompresses <c>.ko.gz</c> / <c>.ko.zst</c> modules into plain <c>.ko</c> binaries so PID 1 can call
/// <c>finit_module</c> without depending on kernel-side decompression configuration.
/// </summary>
public sealed class KernelModulePlanner
{
    /// <summary>Maximum uncompressed size of one module (128 MiB).</summary>
    public const long MaximumModuleBytes = 128L * 1024 * 1024;
    private readonly Dictionary<string, KernelModuleDepEntry> _byRelativePath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KernelModuleDepEntry> _byModuleName = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new <see cref="KernelModulePlanner"/> from parsed <c>modules.dep</c> entries.
    /// </summary>
    /// <param name="entries">Parsed entries.</param>
    public KernelModulePlanner(IEnumerable<KernelModuleDepEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var entry in entries)
        {
            ValidateModulePath(entry.RelativePath);
            foreach (var dependency in entry.Dependencies) ValidateModulePath(dependency);
            if (entry.ModuleName != ExtractNormalizedModuleName(entry.RelativePath) ||
                !_byRelativePath.TryAdd(entry.RelativePath, entry) || !_byModuleName.TryAdd(entry.ModuleName, entry))
            {
                throw new InvalidDataException($"Duplicate or inconsistent kernel module '{entry.RelativePath}'.");
            }
        }
    }

    /// <summary>
    /// Gets all indexed entries from <c>modules.dep</c>.
    /// </summary>
    public IReadOnlyCollection<KernelModuleDepEntry> Entries => _byRelativePath.Values;

    /// <summary>
    /// Validates that a raw module payload matches the expected magic header for its filename extension
    /// (<c>.ko</c> ELF, <c>.ko.gz</c> gzip, <c>.ko.zst</c> zstd, or <c>.ko.xz</c> xz) without decompressing it.
    /// </summary>
    public static void ValidateModulePayloadMagic(string relativePath, ReadOnlySpan<byte> data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ValidateModulePath(relativePath);
        if (data.Length > MaximumModuleBytes)
        {
            throw new InvalidDataException($"Kernel module '{relativePath}' exceeds maximum size ({MaximumModuleBytes} bytes).");
        }

        if (relativePath.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase))
        {
            if (data.Length < 2 || data[0] != 0x1F || data[1] != 0x8B)
            {
                throw new InvalidDataException($"Gzip kernel module '{relativePath}' does not start with gzip magic bytes.");
            }
        }
        else if (relativePath.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase))
        {
            if (data.Length < 4 || data[0] != 0x28 || data[1] != 0xB5 || data[2] != 0x2F || data[3] != 0xFD)
            {
                throw new InvalidDataException($"Zstd kernel module '{relativePath}' does not start with zstd magic bytes.");
            }
        }
        else if (relativePath.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase))
        {
            if (data.Length < 6 || data[0] != 0xFD || data[1] != 0x37 || data[2] != 0x7A || data[3] != 0x58 || data[4] != 0x5A || data[5] != 0x00)
            {
                throw new InvalidDataException($"XZ kernel module '{relativePath}' does not start with xz magic bytes.");
            }
        }
        else if (relativePath.EndsWith(".ko", StringComparison.OrdinalIgnoreCase))
        {
            if (!ElfInspector.IsElf(data))
            {
                throw new InvalidDataException($"Uncompressed kernel module '{relativePath}' does not start with valid ELF magic bytes.");
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported kernel module format '{relativePath}'.");
        }
    }

    /// <summary>
    /// Builds a productized <see cref="KernelModulePackageSet"/> directly from an extracted kernel
    /// <see cref="UnixInMemoryFileSystem"/> using <c>mkinitfs</c>-style <paramref name="features"/> and optional
    /// explicit <paramref name="explicitBootModules"/>, preserving compressed <c>.ko.*</c> payloads verbatim
    /// and emitting filtered <c>modules.dep</c>, <c>modules.alias</c>, <c>modules.softdep</c>,
    /// <c>modules.builtin</c>, and <c>modules.order</c> metadata.
    /// </summary>
    public static KernelModulePackageSet BuildPackageSet(
        UnixInMemoryFileSystem kernelFs,
        string kernelRelease,
        IEnumerable<string> features,
        IEnumerable<string>? explicitBootModules = null)
    {
        ArgumentNullException.ThrowIfNull(kernelFs);
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelRelease);
        ArgumentNullException.ThrowIfNull(features);

        var moduleRoot = $"/lib/modules/{kernelRelease.Trim('/')}/";
        var depText = Encoding.UTF8.GetString(ReadRequiredFile(kernelFs, moduleRoot + "modules.dep"));
        var aliasText = TryReadTextFile(kernelFs, moduleRoot + "modules.alias") ?? string.Empty;
        var softDepText = TryReadTextFile(kernelFs, moduleRoot + "modules.softdep") ?? string.Empty;
        var builtinText = TryReadTextFile(kernelFs, moduleRoot + "modules.builtin") ?? string.Empty;
        var orderText = TryReadTextFile(kernelFs, moduleRoot + "modules.order") ?? string.Empty;

        var planner = Parse(depText);
        var builtins = ParseBuiltins(builtinText);
        var aliasesByPattern = ParseAliases(aliasText);
        var softDepsByModule = ParseSoftDeps(softDepText);

        var requestedNames = new List<string>();
        var featurePatterns = InitramfsFeatureCatalog.ExpandFeaturePatterns(features);
        foreach (var entry in planner.Entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            if (builtins.Contains(entry.ModuleName))
            {
                continue;
            }

            foreach (var pattern in featurePatterns)
            {
                if (InitramfsFeatureCatalog.MatchesModulePattern(pattern, entry.RelativePath))
                {
                    requestedNames.Add(entry.RelativePath);
                    break;
                }
            }
        }

        var explicitList = new List<string>();
        if (explicitBootModules is not null)
        {
            foreach (var mod in explicitBootModules)
            {
                if (string.IsNullOrWhiteSpace(mod))
                {
                    continue;
                }

                var norm = ExtractNormalizedModuleName(mod);
                if (!builtins.Contains(norm))
                {
                    requestedNames.Add(mod);
                    explicitList.Add(mod);
                }
            }
        }

        // Iteratively expand both hard dependencies (modules.dep) and soft dependencies (modules.softdep via modules.alias).
        var selectedByPath = new Dictionary<string, KernelModuleDepEntry>(StringComparer.Ordinal);
        var orderedClosure = new List<KernelModuleDepEntry>();
        var frontier = new Queue<string>(requestedNames);

        while (frontier.Count > 0)
        {
            var batch = new List<string>();
            while (frontier.Count > 0)
            {
                batch.Add(frontier.Dequeue());
            }

            // Explicit boot modules must exist; feature globs already matched existing paths.
            var resolved = planner.ResolveLoadOrder(batch, ignoreMissing: false);
            foreach (var entry in resolved)
            {
                if (!selectedByPath.TryAdd(entry.RelativePath, entry))
                {
                    continue;
                }

                orderedClosure.Add(entry);

                // Expand softdeps (e.g. "softdep ext4 pre: crc32c" -> resolves alias "crc32c" -> crc32c_generic / crc32c_intel).
                if (softDepsByModule.TryGetValue(entry.ModuleName, out var softTargets))
                {
                    foreach (var softTarget in softTargets)
                    {
                        var normSoft = ExtractNormalizedModuleName(softTarget);
                        if (builtins.Contains(normSoft))
                        {
                            continue;
                        }

                        if (planner.TryLookup(softTarget, out var directSoft) && directSoft is not null)
                        {
                            if (!selectedByPath.ContainsKey(directSoft.RelativePath))
                            {
                                frontier.Enqueue(directSoft.RelativePath);
                            }
                        }

                        // Resolve exact alias matches in modules.alias (e.g. "alias crc32c crc32c_generic").
                        foreach (var (pattern, targetMod) in aliasesByPattern)
                        {
                            if (!string.Equals(pattern, softTarget, StringComparison.Ordinal) &&
                                !string.Equals(pattern, "crypto-" + softTarget, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (builtins.Contains(targetMod))
                            {
                                continue;
                            }

                            if (planner.TryLookup(targetMod, out var aliasEntry) && aliasEntry is not null &&
                                !selectedByPath.ContainsKey(aliasEntry.RelativePath))
                            {
                                frontier.Enqueue(aliasEntry.RelativePath);
                            }
                        }
                    }
                }
            }
        }

        // Package every selected module verbatim without host decompression.
        var packagedModules = new List<PackagedKernelModule>(orderedClosure.Count);
        var includedNames = new HashSet<string>(StringComparer.Ordinal);
        var includedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in orderedClosure)
        {
            var payload = ReadRequiredFile(kernelFs, moduleRoot + entry.RelativePath);
            ValidateModulePayloadMagic(entry.RelativePath, payload);
            packagedModules.Add(new PackagedKernelModule(entry.ModuleName, entry.RelativePath, payload));
            includedNames.Add(entry.ModuleName);
            includedPaths.Add(entry.RelativePath);
        }

        // Filter modules.dep, modules.alias, modules.softdep, modules.order to the exact packaged closure.
        var filteredDep = new StringBuilder();
        foreach (var entry in orderedClosure.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            filteredDep.Append(entry.RelativePath).Append(':');
            if (entry.Dependencies.Count > 0)
            {
                foreach (var dep in entry.Dependencies)
                {
                    filteredDep.Append(' ').Append(dep);
                }
            }

            filteredDep.Append('\n');
        }

        var filteredAlias = new StringBuilder("# Aliases filtered for Melody initramfs\n");
        foreach (var (pattern, targetMod) in aliasesByPattern)
        {
            if (includedNames.Contains(targetMod))
            {
                filteredAlias.Append("alias ").Append(pattern).Append(' ').Append(targetMod).Append('\n');
            }
        }

        var filteredSoftDep = new StringBuilder("# Soft dependencies filtered for Melody initramfs\n");
        using (var sr = new StringReader(softDepText))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#') continue;
                var toks = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (toks.Length >= 3 && string.Equals(toks[0], "softdep", StringComparison.Ordinal))
                {
                    var modName = ExtractNormalizedModuleName(toks[1]);
                    if (includedNames.Contains(modName))
                    {
                        filteredSoftDep.Append(trimmed).Append('\n');
                    }
                }
            }
        }

        var filteredOrder = new StringBuilder();
        using (var sr = new StringReader(orderText))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var modName = ExtractNormalizedModuleName(trimmed);
                if (includedNames.Contains(modName))
                {
                    filteredOrder.Append(trimmed).Append('\n');
                }
            }
        }

        var earlyBootPaths = explicitList.Count == 0
            ? Array.Empty<string>()
            : planner.ResolveLoadOrder(explicitList, ignoreMissing: false).Select(e => e.RelativePath).ToArray();

        return new KernelModulePackageSet
        {
            KernelRelease = kernelRelease,
            Modules = packagedModules,
            ModulesDepContent = filteredDep.ToString(),
            ModulesAliasContent = filteredAlias.ToString(),
            ModulesSoftDepContent = filteredSoftDep.ToString(),
            ModulesBuiltinContent = builtinText,
            ModulesOrderContent = filteredOrder.ToString(),
            EarlyBootModuleRelativePaths = earlyBootPaths,
        };
    }

    private static byte[] ReadRequiredFile(UnixInMemoryFileSystem fs, string path)
    {
        if (!fs.TryGetEntry(path, out var entry) || entry is not UnixFile file)
        {
            throw new InvalidDataException($"Missing required kernel file '{path}'.");
        }

        if (file.Content.Data is byte[] rawBytes)
        {
            return rawBytes;
        }

        using var ms = new MemoryStream();
        file.Content.CopyTo(ms);
        return ms.ToArray();
    }

    private static string? TryReadTextFile(UnixInMemoryFileSystem fs, string path)
    {
        if (!fs.TryGetEntry(path, out var entry) || entry is not UnixFile file)
        {
            return null;
        }

        if (file.Content.Data is byte[] rawBytes)
        {
            return Encoding.UTF8.GetString(rawBytes);
        }

        using var ms = new MemoryStream();
        file.Content.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static HashSet<string> ParseBuiltins(string content)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var sr = new StringReader(content);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0 && trimmed[0] != '#')
            {
                set.Add(ExtractNormalizedModuleName(trimmed));
            }
        }

        return set;
    }

    private static List<(string Pattern, string ModuleName)> ParseAliases(string content)
    {
        var result = new List<(string, string)>();
        using var sr = new StringReader(content);
        string? rawLine;
        while ((rawLine = sr.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || !line.StartsWith("alias", StringComparison.Ordinal) || line.Length <= 5 || !char.IsWhiteSpace(line[5]))
            {
                continue;
            }

            var rest = line[5..].Trim();
            var lastSpace = rest.LastIndexOfAny([' ', '\t']);
            if (lastSpace <= 0 || lastSpace >= rest.Length - 1) continue;
            var pattern = rest[..lastSpace].Trim();
            var mod = ExtractNormalizedModuleName(rest[(lastSpace + 1)..].Trim());
            if (pattern.Length > 0 && mod.Length > 0)
            {
                result.Add((pattern, mod));
            }
        }

        return result;
    }

    private static Dictionary<string, List<string>> ParseSoftDeps(string content)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var sr = new StringReader(content);
        string? rawLine;
        while ((rawLine = sr.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var toks = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (toks.Length < 3 || !string.Equals(toks[0], "softdep", StringComparison.Ordinal)) continue;

            var modName = ExtractNormalizedModuleName(toks[1]);
            if (!map.TryGetValue(modName, out var deps))
            {
                deps = [];
                map[modName] = deps;
            }

            for (int i = 2; i < toks.Length; i++)
            {
                if (toks[i] is "pre:" or "post:") continue;
                deps.Add(toks[i]);
            }
        }

        return map;
    }

    /// <summary>
    /// Gets the number of indexed modules in <c>modules.dep</c>.
    /// </summary>
    public int Count => _byRelativePath.Count;

    /// <summary>
    /// Parses a <c>modules.dep</c> text file into a <see cref="KernelModulePlanner"/>.
    /// </summary>
    /// <param name="modulesDepContent">Raw UTF-8 text of <c>modules.dep</c>.</param>
    /// <returns>The populated <see cref="KernelModulePlanner"/>.</returns>
    public static KernelModulePlanner Parse(string modulesDepContent)
    {
        ArgumentNullException.ThrowIfNull(modulesDepContent);
        using var reader = new StringReader(modulesDepContent);
        return Parse(reader);
    }

    /// <summary>
    /// Parses a <c>modules.dep</c> stream via a <see cref="TextReader"/>.
    /// </summary>
    /// <param name="reader">Text reader over <c>modules.dep</c>.</param>
    /// <returns>The populated <see cref="KernelModulePlanner"/>.</returns>
    public static KernelModulePlanner Parse(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var entries = new List<KernelModuleDepEntry>();
        string? pending = null;

        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = pending is not null ? pending + rawLine : rawLine;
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

            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                throw new InvalidDataException($"Malformed modules.dep line (missing ':'): '{line}'.");
            }

            var relPath = line[..colonIndex].Trim();
            var depsPart = line[(colonIndex + 1)..].Trim();
            var deps = depsPart.Length == 0
                ? Array.Empty<string>()
                : depsPart.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var modName = ExtractNormalizedModuleName(relPath);
            entries.Add(new KernelModuleDepEntry(modName, relPath, deps));
        }

        if (pending is not null) throw new InvalidDataException("Unterminated modules.dep continuation.");
        return new KernelModulePlanner(entries);
    }

    /// <summary>
    /// Resolves the transitive dependency graph for the requested boot modules in topological load order
    /// (dependencies appear strictly before any module that depends on them).
    /// </summary>
    /// <param name="requestedModules">Module names (e.g. <c>virtio_pci</c>, <c>virtio-blk</c>), filenames, or relative paths.</param>
    /// <param name="ignoreMissing">When <see langword="true"/>, missing requested modules (e.g. built-in drivers) are skipped instead of throwing.</param>
    /// <returns>Ordered list of <see cref="KernelModuleDepEntry"/> records to load sequentially.</returns>
    /// <exception cref="InvalidDataException">Thrown if a dependency cycle is detected or a required module is missing.</exception>
    public IReadOnlyList<KernelModuleDepEntry> ResolveLoadOrder(
        IEnumerable<string> requestedModules,
        bool ignoreMissing = false)
    {
        ArgumentNullException.ThrowIfNull(requestedModules);

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<KernelModuleDepEntry>();

        void Visit(KernelModuleDepEntry entry)
        {
            if (visited.Contains(entry.RelativePath))
            {
                return;
            }

            if (!visiting.Add(entry.RelativePath))
            {
                throw new InvalidDataException($"Circular kernel module dependency detected involving '{entry.RelativePath}'.");
            }

            foreach (var depRelPath in entry.Dependencies)
            {
                if (!_byRelativePath.TryGetValue(depRelPath, out var depEntry))
                {
                    throw new InvalidDataException(
                        $"Kernel module '{entry.RelativePath}' depends on missing module '{depRelPath}' not present in modules.dep.");
                }

                Visit(depEntry);
            }

            visiting.Remove(entry.RelativePath);
            visited.Add(entry.RelativePath);
            ordered.Add(entry);
        }

        foreach (var req in requestedModules)
        {
            if (string.IsNullOrWhiteSpace(req))
            {
                continue;
            }

            if (!TryLookup(req, out var entry) || entry is null)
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
    /// Resolves and host-decompresses all requested modules and their transitive dependencies from a module root directory.
    /// </summary>
    /// <param name="modulesRootDirectory">Path to <c>/lib/modules/&lt;release&gt;</c> extracted on disk.</param>
    /// <param name="requestedModules">Requested boot module names.</param>
    /// <param name="ignoreMissing">Whether to skip missing requested modules (for built-in drivers).</param>
    /// <returns>Ordered list of uncompressed <see cref="PreparedKernelModule"/> records.</returns>
    public IReadOnlyList<PreparedKernelModule> PrepareModulesFromDirectory(
        string modulesRootDirectory,
        IEnumerable<string> requestedModules,
        bool ignoreMissing = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRootDirectory);
        var plan = ResolveLoadOrder(requestedModules, ignoreMissing);
        var result = new List<PreparedKernelModule>(plan.Count);

        var fullRoot = Path.GetFullPath(modulesRootDirectory);
        HostPathSafety.RejectLinks(fullRoot);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        foreach (var entry in plan)
        {
            var hostPath = Path.GetFullPath(Path.Combine(fullRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            HostPathSafety.RejectLinks(hostPath);
            if (!hostPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Module relative path '{entry.RelativePath}' escapes module root '{fullRoot}'.");
            }

            if (!File.Exists(hostPath))
            {
                throw new FileNotFoundException($"Kernel module file not found: '{hostPath}'.", hostPath);
            }

            if (new FileInfo(hostPath).Length > MaximumModuleBytes)
                throw new InvalidDataException($"Kernel module '{entry.RelativePath}' exceeds the size limit.");
            var rawBytes = File.ReadAllBytes(hostPath);
            result.Add(DecompressModule(entry.RelativePath, rawBytes, validateElfMagic: true));
        }

        return result;
    }

    /// <summary>
    /// Decompresses a <c>.ko</c>, <c>.ko.gz</c>, or <c>.ko.zst</c> kernel module buffer into plain uncompressed <c>.ko</c> bytes.
    /// </summary>
    /// <param name="relativePath">Original module relative path (used to detect compression suffix).</param>
    /// <param name="compressedOrRawBytes">Raw module file bytes.</param>
    /// <param name="validateElfMagic">When <see langword="true"/>, verifies the decompressed output starts with the ELF magic header.</param>
    /// <returns>The prepared uncompressed <see cref="PreparedKernelModule"/>.</returns>
    /// <exception cref="InvalidDataException">Thrown if the extension is unsupported or decompression fails validation.</exception>
    public static PreparedKernelModule DecompressModule(
        string relativePath,
        byte[] compressedOrRawBytes,
        bool validateElfMagic = true)
        => DecompressModule(relativePath, compressedOrRawBytes, validateElfMagic, MaximumModuleBytes);

    /// <summary>Decompresses a module with an explicit uncompressed size limit.</summary>
    /// <param name="relativePath">Relative module path.</param>
    /// <param name="compressedOrRawBytes">Module bytes.</param>
    /// <param name="validateElfMagic">Whether to validate ELF magic.</param>
    /// <param name="maximumBytes">Maximum decompressed byte count.</param>
    /// <returns>The prepared module.</returns>
    /// <exception cref="InvalidDataException">The path, payload, or size is invalid.</exception>
    public static PreparedKernelModule DecompressModule(
        string relativePath, byte[] compressedOrRawBytes, bool validateElfMagic, long maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(compressedOrRawBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        ValidateModulePath(relativePath);

        byte[] outputBytes;
        string uncompressedPath;

        if (relativePath.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var input = new MemoryStream(compressedOrRawBytes, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            CopyLimited(gzip, output, maximumBytes);
            outputBytes = output.ToArray();
            uncompressedPath = relativePath[..^3];
        }
        else if (relativePath.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase))
        {
            using var input = new MemoryStream(compressedOrRawBytes, writable: false);
            using var zstd = new ZstandardStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            CopyLimited(zstd, output, maximumBytes);
            outputBytes = output.ToArray();
            uncompressedPath = relativePath[..^4];
        }
        else if (relativePath.EndsWith(".ko", StringComparison.OrdinalIgnoreCase))
        {
            if (compressedOrRawBytes.LongLength > maximumBytes) throw new InvalidDataException("Module exceeds the size limit.");
            outputBytes = compressedOrRawBytes;
            uncompressedPath = relativePath;
        }
        else
        {
            throw new InvalidDataException(
                $"Unsupported kernel module compression format for '{relativePath}'. Expected .ko, .ko.gz, or .ko.zst.");
        }

        if (validateElfMagic && !ElfInspector.IsElf(outputBytes))
        {
            throw new InvalidDataException(
                $"Decompressed kernel module '{relativePath}' does not start with valid ELF magic bytes.");
        }

        var modName = ExtractNormalizedModuleName(uncompressedPath);
        return new PreparedKernelModule(modName, relativePath, uncompressedPath, outputBytes);
    }

    /// <summary>
    /// Normalizes a module name or path (stripping directories and <c>.ko*</c> suffixes, mapping <c>-</c> to <c>_</c>).
    /// </summary>
    /// <param name="moduleNameOrPath">Module name, filename, or relative path.</param>
    /// <returns>Normalized module identifier.</returns>
    public static string ExtractNormalizedModuleName(string moduleNameOrPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleNameOrPath);
        var lastSlash = moduleNameOrPath.LastIndexOf('/');
        var name = lastSlash >= 0 ? moduleNameOrPath[(lastSlash + 1)..] : moduleNameOrPath;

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

    private bool TryLookup(string request, out KernelModuleDepEntry? entry)
    {
        var trimmed = request.Trim().TrimStart('/');
        if (_byRelativePath.TryGetValue(trimmed, out entry))
        {
            return true;
        }

        var normalized = ExtractNormalizedModuleName(trimmed);
        return _byModuleName.TryGetValue(normalized, out entry);
    }

    internal static void ValidateModulePath(string path)
    {
        var normalized = ApkExtractor.ValidateAndNormalizeEntryPath(path);
        HostPathSafety.ValidatePortablePath(path);
        if (normalized[1..] != path || path.Any(char.IsWhiteSpace) ||
            !(path.EndsWith(".ko", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Invalid relative kernel module path '{path}'.");
    }

    private static void CopyLimited(Stream input, Stream output, long limit)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (read > limit - total) throw new InvalidDataException("Decompressed module exceeds the size limit.");
                output.Write(buffer, 0, read);
                total += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
