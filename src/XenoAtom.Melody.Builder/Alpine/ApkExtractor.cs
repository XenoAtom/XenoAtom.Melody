// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Alpine;

/// <summary>
/// Options controlling secure extraction of Alpine <c>.apk</c> packages.
/// </summary>
public sealed class ApkExtractionOptions
{
    /// <summary>
    /// Default maximum decompressed archive size (512 MiB) to guard against decompression bombs.
    /// </summary>
    public const long DefaultMaxDecompressedBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Gets or sets whether documentation, man pages, and C header trees
    /// (<c>/usr/include</c>, <c>/usr/share/doc</c>, <c>/usr/share/man</c>, <c>/usr/share/info</c>, <c>/usr/share/gtk-doc</c>)
    /// are stripped during extraction. Defaults to <see langword="true"/>.
    /// </summary>
    public bool StripDocumentationAndHeaders { get; set; } = true;

    /// <summary>
    /// Gets or sets whether absolute symlink targets (starting with <c>/</c>) are permitted.
    /// Defaults to <see langword="false"/> to reject absolute escape symlinks by default.
    /// </summary>
    public bool AllowAbsoluteSymlinks { get; set; }

    /// <summary>
    /// Gets or sets whether duplicate file/symlink entries may overwrite existing entries.
    /// Defaults to <see langword="false"/> so conflicting duplicate entries are rejected.
    /// </summary>
    public bool AllowOverwrite { get; set; }

    /// <summary>
    /// Gets or sets the maximum permitted decompressed byte count for a single <c>.apk</c> archive.
    /// </summary>
    public long MaxDecompressedBytes { get; set; } = DefaultMaxDecompressedBytes;
}

/// <summary>
/// Summary report produced by <see cref="ApkExtractor"/>.
/// </summary>
public sealed class ApkExtractionReport
{
    /// <summary>
    /// Gets the list of extracted filesystem paths (normalized absolute Unix paths).
    /// </summary>
    public List<string> ExtractedPaths { get; } = [];

    /// <summary>
    /// Gets the list of stripped paths (such as headers and documentation).
    /// </summary>
    public List<string> StrippedPaths { get; } = [];

    /// <summary>
    /// Gets the list of skipped Alpine control/signature entries (never extracted or executed).
    /// </summary>
    public List<string> SkippedControlEntries { get; } = [];

    /// <summary>
    /// Gets the number of tar streams processed inside the concatenated <c>.apk</c>.
    /// </summary>
    public int TarStreamCount { get; internal set; }
}

/// <summary>
/// Extracts multi-stream Alpine <c>.apk</c> archives (concatenated gzip streams containing signature,
/// control metadata, and payload tar streams) into a <see cref="UnixInMemoryFileSystem"/> or a staged host directory,
/// enforcing strict archive security checks and never executing package install scripts.
/// </summary>
public static class ApkExtractor
{
    private static readonly string[] StrippedPrefixes =
    [
        "/usr/include",
        "/usr/share/doc",
        "/usr/share/man",
        "/usr/share/info",
        "/usr/share/gtk-doc",
    ];

    /// <summary>
    /// Extracts a multi-stream <c>.apk</c> archive into a <see cref="UnixInMemoryFileSystem"/>.
    /// </summary>
    /// <param name="apkStream">Stream positioned at the start of the <c>.apk</c> archive.</param>
    /// <param name="fileSystem">Target in-memory Unix filesystem.</param>
    /// <param name="options">Optional extraction and security options.</param>
    /// <returns>An <see cref="ApkExtractionReport"/> summarizing extracted, stripped, and skipped entries.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="apkStream"/> or <paramref name="fileSystem"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown on malformed archives, path traversal, escaping symlinks, or conflicting duplicates.</exception>
    public static ApkExtractionReport ExtractToFileSystem(
        Stream apkStream,
        UnixInMemoryFileSystem fileSystem,
        ApkExtractionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(apkStream);
        ArgumentNullException.ThrowIfNull(fileSystem);

        options ??= new ApkExtractionOptions();
        var report = new ApkExtractionReport();

        using var decompressed = DecompressConcatenatedGzip(apkStream, options.MaxDecompressedBytes);
        ProcessDecompressedTarStreams(decompressed, report, entry =>
        {
            ExtractEntryToMemoryFileSystem(entry, fileSystem, options, report);
        });

        return report;
    }

    /// <summary>
    /// Extracts a multi-stream <c>.apk</c> archive into a staged directory on the host filesystem.
    /// Absolute symlinks are always rejected for host extraction regardless of <see cref="ApkExtractionOptions.AllowAbsoluteSymlinks"/>.
    /// </summary>
    /// <param name="apkStream">Stream positioned at the start of the <c>.apk</c> archive.</param>
    /// <param name="destinationDirectory">Root directory on disk where payload files will be staged.</param>
    /// <param name="options">Optional extraction and security options.</param>
    /// <returns>An <see cref="ApkExtractionReport"/> summarizing extracted, stripped, and skipped entries.</returns>
    public static ApkExtractionReport ExtractToDirectory(
        Stream apkStream,
        string destinationDirectory,
        ApkExtractionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(apkStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        options ??= new ApkExtractionOptions();
        var fullDestRoot = Path.GetFullPath(destinationDirectory);
        HostPathSafety.RejectLinks(fullDestRoot);
        Directory.CreateDirectory(fullDestRoot);

        var strictHostOptions = new ApkExtractionOptions
        {
            StripDocumentationAndHeaders = options.StripDocumentationAndHeaders,
            AllowAbsoluteSymlinks = false, // Never permit absolute symlinks on host disk extraction.
            AllowOverwrite = options.AllowOverwrite,
            MaxDecompressedBytes = options.MaxDecompressedBytes,
        };

        var report = new ApkExtractionReport();
        var createdEntries = new Dictionary<string, TarEntryType>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var symlinkDirs = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        using var decompressed = DecompressConcatenatedGzip(apkStream, strictHostOptions.MaxDecompressedBytes);
        ProcessDecompressedTarStreams(decompressed, report, entry =>
        {
            ExtractEntryToHostDirectory(entry, fullDestRoot, strictHostOptions, createdEntries, symlinkDirs, report);
        });

        // Validate the completed link graph before creating any host links. A
        // lexically safe target can still escape via another link followed by '..'.
        foreach (var (path, target) in symlinkDirs)
            ValidateHostSymlinkGraph(fullDestRoot, path, target, symlinkDirs);
        foreach (var (path, target) in symlinkDirs)
        {
            var destination = Path.Combine(fullDestRoot, path[1..].Replace('/', Path.DirectorySeparatorChar));
            HostPathSafety.RejectLinks(destination);
            File.CreateSymbolicLink(destination, target);
        }

        return report;
    }

    internal static void ProcessDecompressedTarStreams(
        Stream decompressed,
        ApkExtractionReport report,
        Action<TarEntry> onEntry)
    {
        long offset = 0;
        Span<byte> block = stackalloc byte[512];

        while (offset < decompressed.Length)
        {
            decompressed.Position = offset;
            var read = ReadUpTo(decompressed, block);
            if (read == 0)
            {
                break;
            }

            if (IsAllZero(block[..read]))
            {
                offset += read;
                continue;
            }

            using var slice = new OffsetReadStream(decompressed, offset);
            using var tarReader = new TarReader(slice, leaveOpen: true);

            report.TarStreamCount++;
            while (tarReader.GetNextEntry(copyData: false) is { } entry)
            {
                onEntry(entry);
            }

            var consumed = slice.Position;
            if (consumed <= 0)
            {
                throw new InvalidDataException($"Corrupt tar stream at decompressed offset {offset}.");
            }

            offset += AlignUp512(consumed);
        }
    }

    private static void ExtractEntryToMemoryFileSystem(
        TarEntry entry,
        UnixInMemoryFileSystem fs,
        ApkExtractionOptions options,
        ApkExtractionReport report)
    {
        if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
        {
            return;
        }

        var normalizedPath = ValidateAndNormalizeEntryPath(entry.Name);
        if (IsAlpineControlEntry(normalizedPath))
        {
            report.SkippedControlEntries.Add(entry.Name);
            return;
        }

        if (normalizedPath == "/")
        {
            return;
        }

        if (options.StripDocumentationAndHeaders && IsStrippedPath(normalizedPath))
        {
            report.StrippedPaths.Add(normalizedPath);
            return;
        }

        EnsureNoSymlinkAncestorInMemory(fs, normalizedPath);

        var mode = (UnixFileMode)((int)entry.Mode & 0x0FFF);
        var uid = entry.Uid >= 0 ? (uint)entry.Uid : 0u;
        var gid = entry.Gid >= 0 ? (uint)entry.Gid : 0u;
        var mtime = entry.ModificationTime >= DateTimeOffset.UnixEpoch
            ? entry.ModificationTime
            : DateTimeOffset.UnixEpoch;

        switch (entry.EntryType)
        {
            case TarEntryType.Directory:
            {
                if (fs.TryGetEntry(normalizedPath, out var existing))
                {
                    if (existing is not UnixDirectory)
                    {
                        throw new InvalidDataException(
                            $"Conflicting duplicate entry at '{normalizedPath}': cannot replace existing {existing.FileKind} with Directory.");
                    }

                    existing.Mode = mode;
                    existing.Uid = uid;
                    existing.Gid = gid;
                    existing.LastModifiedTime = mtime;
                }
                else
                {
                    var dir = fs.CreateDirectory(normalizedPath, createIntermediateDirectories: true);
                    dir.Mode = mode;
                    dir.Uid = uid;
                    dir.Gid = gid;
                    dir.LastModifiedTime = mtime;
                    report.ExtractedPaths.Add(normalizedPath);
                }

                break;
            }

            case TarEntryType.RegularFile:
            case TarEntryType.V7RegularFile:
            {
                CheckDuplicateInMemory(fs, normalizedPath, options.AllowOverwrite);
                byte[] data;
                if (entry.DataStream is not null)
                {
                    using var ms = new MemoryStream();
                    entry.DataStream.CopyTo(ms);
                    data = ms.ToArray();
                }
                else
                {
                    data = [];
                }

                var file = fs.CreateFile(normalizedPath, new UnixFileContent(data), createIntermediateDirectories: true);
                file.Mode = mode;
                file.Uid = uid;
                file.Gid = gid;
                file.LastModifiedTime = mtime;
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            case TarEntryType.SymbolicLink:
            {
                ValidateSymlinkTarget(normalizedPath, entry.LinkName, options.AllowAbsoluteSymlinks);
                CheckDuplicateInMemory(fs, normalizedPath, options.AllowOverwrite);

                var link = fs.CreateSymbolicLink(normalizedPath, entry.LinkName, createIntermediateDirectories: true);
                link.Mode = mode;
                link.Uid = uid;
                link.Gid = gid;
                link.LastModifiedTime = mtime;
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            case TarEntryType.HardLink:
            {
                var targetPath = ValidateAndNormalizeEntryPath(entry.LinkName);
                EnsureNoSymlinkAncestorInMemory(fs, targetPath);
                CheckDuplicateInMemory(fs, normalizedPath, options.AllowOverwrite);

                if (!fs.TryGetEntry(targetPath, out var targetEntry) || targetEntry is not UnixFile)
                {
                    throw new InvalidDataException(
                        $"Invalid hardlink '{normalizedPath}' -> '{entry.LinkName}': target '{targetPath}' does not exist or is a directory.");
                }

                fs.CreateHardLink(normalizedPath, targetEntry, createIntermediateDirectories: true);
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            case TarEntryType.CharacterDevice:
            case TarEntryType.BlockDevice:
            {
                throw new InvalidDataException(
                    $"Disallowed device node '{normalizedPath}' ({entry.EntryType}) inside APK archive.");
            }

            default:
                throw new InvalidDataException(
                    $"Unsupported tar entry type '{entry.EntryType}' for '{normalizedPath}' inside APK archive.");
        }
    }

    private static void ExtractEntryToHostDirectory(
        TarEntry entry,
        string fullDestRoot,
        ApkExtractionOptions options,
        Dictionary<string, TarEntryType> createdEntries,
        Dictionary<string, string> symlinkPaths,
        ApkExtractionReport report)
    {
        if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
        {
            return;
        }

        var normalizedPath = ValidateAndNormalizeEntryPath(entry.Name);
        if (IsAlpineControlEntry(normalizedPath))
        {
            report.SkippedControlEntries.Add(entry.Name);
            return;
        }

        if (normalizedPath == "/")
        {
            return;
        }

        if (options.StripDocumentationAndHeaders && IsStrippedPath(normalizedPath))
        {
            report.StrippedPaths.Add(normalizedPath);
            return;
        }

        // Reject writing through any previously extracted symlink ancestor.
        var parentCheck = GetParentUnixPath(normalizedPath);
        while (parentCheck != "/")
        {
            if (symlinkPaths.ContainsKey(parentCheck))
            {
                throw new InvalidDataException(
                    $"Security violation: entry '{normalizedPath}' traverses through symlink ancestor '{parentCheck}'.");
            }

            parentCheck = GetParentUnixPath(parentCheck);
        }

        var relativeHostPath = normalizedPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        HostPathSafety.ValidatePortablePath(normalizedPath.TrimStart('/'));
        var destFullPath = Path.GetFullPath(Path.Combine(fullDestRoot, relativeHostPath));
        HostPathSafety.RejectLinks(destFullPath);

        var rootWithSep = fullDestRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullDestRoot
            : fullDestRoot + Path.DirectorySeparatorChar;
        if (!destFullPath.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Path traversal rejected: '{entry.Name}' resolved outside destination root '{fullDestRoot}'.");
        }

        if (HostPathSafety.Exists(destFullPath) &&
            (entry.EntryType != TarEntryType.Directory || !Directory.Exists(destFullPath)) &&
            (!options.AllowOverwrite || Directory.Exists(destFullPath)))
        {
            throw new InvalidDataException($"Conflicting existing host entry at '{normalizedPath}'.");
        }

        switch (entry.EntryType)
        {
            case TarEntryType.Directory:
            {
                if (createdEntries.TryGetValue(normalizedPath, out var existingType) && existingType != TarEntryType.Directory)
                {
                    throw new InvalidDataException(
                        $"Conflicting duplicate entry at '{normalizedPath}': existing {existingType} vs Directory.");
                }

                Directory.CreateDirectory(destFullPath);
                if (createdEntries.TryAdd(normalizedPath, TarEntryType.Directory))
                {
                    report.ExtractedPaths.Add(normalizedPath);
                }

                break;
            }

            case TarEntryType.RegularFile:
            case TarEntryType.V7RegularFile:
            {
                if (createdEntries.ContainsKey(normalizedPath) && !options.AllowOverwrite)
                {
                    throw new InvalidDataException($"Conflicting duplicate entry at '{normalizedPath}'.");
                }

                var parentDir = Path.GetDirectoryName(destFullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                // Unlink instead of truncating: an existing file may be a host hardlink.
                if (options.AllowOverwrite && File.Exists(destFullPath))
                {
                    File.Delete(destFullPath);
                }
                using (var fs = new FileStream(destFullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    entry.DataStream?.CopyTo(fs);
                }

                createdEntries[normalizedPath] = TarEntryType.RegularFile;
                symlinkPaths.Remove(normalizedPath);
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            case TarEntryType.SymbolicLink:
            {
                ValidateSymlinkTarget(normalizedPath, entry.LinkName, options.AllowAbsoluteSymlinks);
                if (createdEntries.ContainsKey(normalizedPath) && !options.AllowOverwrite)
                {
                    throw new InvalidDataException($"Conflicting duplicate entry at '{normalizedPath}'.");
                }

                var parentDir = Path.GetDirectoryName(destFullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (File.Exists(destFullPath))
                {
                    File.Delete(destFullPath);
                }

                // Never substitute a .symlink sidecar: it can collide with real payload
                // files and silently produces a different filesystem.
                HostPathSafety.ValidatePortablePath(entry.LinkName);
                symlinkPaths[normalizedPath] = entry.LinkName;
                createdEntries[normalizedPath] = TarEntryType.SymbolicLink;
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            case TarEntryType.HardLink:
            {
                var targetNormalized = ValidateAndNormalizeEntryPath(entry.LinkName);
                if (createdEntries.ContainsKey(normalizedPath) && !options.AllowOverwrite)
                {
                    throw new InvalidDataException($"Conflicting duplicate entry at '{normalizedPath}'.");
                }

                var targetHost = Path.GetFullPath(Path.Combine(fullDestRoot, targetNormalized.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
                HostPathSafety.ValidatePortablePath(targetNormalized.TrimStart('/'));
                HostPathSafety.RejectLinks(targetHost);
                if (symlinkPaths.ContainsKey(targetNormalized) ||
                    symlinkPaths.Keys.Any(p => targetNormalized.StartsWith(p + "/", StringComparison.Ordinal)))
                    throw new InvalidDataException("Hardlink target traverses an archive symlink.");
                if (!targetHost.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) || !File.Exists(targetHost))
                {
                    throw new InvalidDataException(
                        $"Invalid hardlink '{normalizedPath}' -> '{entry.LinkName}': target does not exist inside destination root.");
                }

                var parentDir = Path.GetDirectoryName(destFullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (string.Equals(targetHost, destFullPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    throw new InvalidDataException("A hardlink cannot replace its own target.");
                }
                if (options.AllowOverwrite && File.Exists(destFullPath))
                {
                    File.Delete(destFullPath);
                }
                File.Copy(targetHost, destFullPath, overwrite: false);
                createdEntries[normalizedPath] = TarEntryType.RegularFile;
                symlinkPaths.Remove(normalizedPath);
                report.ExtractedPaths.Add(normalizedPath);
                break;
            }

            default:
                throw new InvalidDataException($"Unsupported or disallowed tar entry type '{entry.EntryType}' for '{normalizedPath}'.");
        }
    }

    private static void ValidateHostSymlinkGraph(string root, string path, string target, Dictionary<string, string> links)
    {
        var resolved = GetParentUnixPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        var pending = new LinkedList<string>(target.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var followed = 0;
        while (pending.First is { } node)
        {
            pending.RemoveFirst();
            if (node.Value == ".") continue;
            if (node.Value == "..")
            {
                if (resolved.Count == 0) throw new InvalidDataException($"Symlink graph escapes staging root at '{path}'.");
                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }
            var candidate = "/" + string.Join('/', resolved.Append(node.Value));
            if (links.TryGetValue(candidate, out var next))
            {
                if (++followed > 40) throw new InvalidDataException($"Cyclic or excessively deep symlink graph at '{path}'.");
                var parts = next.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var i = parts.Length - 1; i >= 0; i--) pending.AddFirst(parts[i]);
            }
            else
            {
                resolved.Add(node.Value);
                HostPathSafety.RejectLinks(Path.Combine(root, string.Join(Path.DirectorySeparatorChar, resolved)));
            }
        }
    }

    internal static MemoryStream DecompressConcatenatedGzip(Stream source, long maxDecompressedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecompressedBytes);

        // .NET GZipStream natively decodes RFC 1952 concatenated gzip members back-to-back.
        var output = new MemoryStream();
        using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);

        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxDecompressedBytes)
                {
                    output.Dispose();
                    throw new InvalidDataException(
                        $"Decompressed APK stream exceeded maximum permitted size of {maxDecompressedBytes} bytes.");
                }

                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        output.Position = 0;
        return output;
    }

    internal static string ValidateAndNormalizeEntryPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new InvalidDataException("Archive contains an empty entry path.");
        }

        if (rawPath.IndexOf('\0') >= 0 || rawPath.IndexOf('\\') >= 0)
        {
            throw new InvalidDataException($"Archive entry path contains illegal characters: '{rawPath}'.");
        }

        if (rawPath.StartsWith('/'))
        {
            throw new InvalidDataException($"Absolute entry path rejected in APK archive: '{rawPath}'.");
        }

        if (rawPath.Length >= 2 && char.IsLetter(rawPath[0]) && rawPath[1] == ':')
        {
            throw new InvalidDataException($"Drive-qualified entry path rejected in APK archive: '{rawPath}'.");
        }

        var parts = rawPath.Split('/', StringSplitOptions.None);
        var normalized = new List<string>(parts.Length);

        foreach (var part in parts)
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                throw new InvalidDataException($"Path traversal ('..') rejected in APK archive entry: '{rawPath}'.");
            }

            normalized.Add(part);
        }

        return normalized.Count == 0 ? "/" : "/" + string.Join('/', normalized);
    }

    internal static void ValidateSymlinkTarget(string entryPath, string linkTarget, bool allowAbsoluteSymlinks)
    {
        if (string.IsNullOrWhiteSpace(linkTarget))
        {
            throw new InvalidDataException($"Empty symlink target rejected at '{entryPath}'.");
        }

        if (linkTarget.IndexOf('\0') >= 0 || linkTarget.IndexOf('\\') >= 0)
        {
            throw new InvalidDataException($"Illegal character in symlink target '{linkTarget}' at '{entryPath}'.");
        }

        if (linkTarget.Length >= 2 && char.IsLetter(linkTarget[0]) && linkTarget[1] == ':')
        {
            throw new InvalidDataException($"Drive-qualified symlink target rejected: '{linkTarget}' at '{entryPath}'.");
        }

        if (linkTarget.StartsWith('/'))
        {
            if (!allowAbsoluteSymlinks)
            {
                throw new InvalidDataException(
                    $"Absolute escape symlink rejected at '{entryPath}' -> '{linkTarget}'.");
            }

            // Even when absolute symlinks are explicitly allowed (in-memory rootfs), ensure target never escapes above '/'.
            var depth = 0;
            foreach (var seg in linkTarget.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".")
                {
                    continue;
                }

                if (seg == "..")
                {
                    depth--;
                    if (depth < 0)
                    {
                        throw new InvalidDataException(
                            $"Escaping symlink target rejected at '{entryPath}' -> '{linkTarget}'.");
                    }
                }
                else
                {
                    depth++;
                }
            }

            return;
        }

        // Relative symlink: resolve starting from parent directory of entryPath.
        var parentPath = GetParentUnixPath(entryPath);
        var currentDepth = parentPath == "/"
            ? 0
            : parentPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

        foreach (var seg in linkTarget.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                currentDepth--;
                if (currentDepth < 0)
                {
                    throw new InvalidDataException(
                        $"Relative symlink escapes archive root at '{entryPath}' -> '{linkTarget}'.");
                }
            }
            else
            {
                currentDepth++;
            }
        }
    }

    private static bool IsAlpineControlEntry(string normalizedPath)
    {
        var trimmed = normalizedPath[1..];
        // Only top-level Alpine control files (no slash separator) are skipped as metadata/scripts.
        if (trimmed.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        return trimmed.StartsWith(".SIGN.", StringComparison.Ordinal) ||
               trimmed is ".PKGINFO"
                   or ".pre-install"
                   or ".post-install"
                   or ".pre-upgrade"
                   or ".post-upgrade"
                   or ".pre-deinstall"
                   or ".post-deinstall"
                   or ".trigger";
    }

    private static bool IsStrippedPath(string normalizedPath)
    {
        foreach (var prefix in StrippedPrefixes)
        {
            if (normalizedPath.Equals(prefix, StringComparison.Ordinal) ||
                (normalizedPath.StartsWith(prefix, StringComparison.Ordinal) &&
                 normalizedPath.Length > prefix.Length &&
                 normalizedPath[prefix.Length] == '/'))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureNoSymlinkAncestorInMemory(UnixInMemoryFileSystem fs, string normalizedPath)
    {
        var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        for (var i = 0; i < parts.Length - 1; i++)
        {
            current += "/" + parts[i];
            if (fs.TryGetEntry(current, out var ancestor))
            {
                if (ancestor is UnixSymbolicLink)
                {
                    throw new InvalidDataException(
                        $"Security violation: entry '{normalizedPath}' traverses through symlink ancestor '{current}'.");
                }

                if (ancestor is not UnixDirectory)
                {
                    throw new InvalidDataException(
                        $"Conflicting path: parent '{current}' of '{normalizedPath}' is a {ancestor.FileKind}, not a directory.");
                }
            }
        }
    }

    private static void CheckDuplicateInMemory(UnixInMemoryFileSystem fs, string normalizedPath, bool allowOverwrite)
    {
        if (fs.TryGetEntry(normalizedPath, out var existing))
        {
            if (!allowOverwrite)
            {
                throw new InvalidDataException(
                    $"Conflicting duplicate entry at '{normalizedPath}' (existing {existing.FileKind}).");
            }

            if (existing is UnixDirectory)
            {
                throw new InvalidDataException(
                    $"Cannot overwrite directory '{normalizedPath}' with a non-directory entry.");
            }

            existing.Delete();
        }
    }

    private static string GetParentUnixPath(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('/');
        return idx <= 0 ? "/" : normalizedPath[..idx];
    }

    internal static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    internal static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
        {
            if (b != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static long AlignUp512(long value)
    {
        var rem = value & 511;
        return rem == 0 ? value : value + (512 - rem);
    }
}

/// <summary>
/// Seekable read-only window over a backing stream starting at a fixed offset.
/// Used to feed each concatenated tar archive cleanly to <see cref="TarReader"/>.
/// </summary>
internal sealed class OffsetReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _baseOffset;
    private long _position;

    public OffsetReadStream(Stream inner, long baseOffset)
    {
        _inner = inner;
        _baseOffset = baseOffset;
        _position = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length - _baseOffset;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > Length)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var remaining = Length - _position;
        if (remaining <= 0)
        {
            return 0;
        }

        if (buffer.Length > remaining)
        {
            buffer = buffer[..(int)remaining];
        }

        _inner.Position = _baseOffset + _position;
        var read = _inner.Read(buffer);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (next < 0 || next > Length)
        {
            throw new IOException("Attempted to seek outside stream bounds.");
        }

        _position = next;
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
