// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Elf;
using ZstdSharp;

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
            using var zstd = new DecompressionStream(input);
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
              path.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Invalid relative kernel module path '{path}'.");
    }

    private static void CopyLimited(Stream input, Stream output, long limit)
    {
        var buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            if (read > limit - total) throw new InvalidDataException("Decompressed module exceeds the size limit.");
            output.Write(buffer, 0, read);
            total += read;
        }
    }
}
