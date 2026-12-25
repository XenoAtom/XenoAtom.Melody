// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace XenoAtom.Melody.Builder.Alpine;

/// <summary>
/// Parses Alpine Linux <c>APKINDEX</c> text and <c>APKINDEX.tar.gz</c> archives.
/// </summary>
public static class ApkIndexParser
{
    /// <summary>
    /// Parses an <c>APKINDEX.tar.gz</c> archive stream (supporting multi-stream signed APK indexes)
    /// and extracts all <see cref="ApkIndexEntry"/> records from the embedded <c>APKINDEX</c> file.
    /// </summary>
    /// <param name="archiveStream">Stream containing <c>APKINDEX.tar.gz</c>.</param>
    /// <returns>The list of parsed package entries.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="archiveStream"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown when no <c>APKINDEX</c> entry is found in the archive.</exception>
    public static IReadOnlyList<ApkIndexEntry> ParseIndexArchive(Stream archiveStream)
    {
        ArgumentNullException.ThrowIfNull(archiveStream);

        using var decompressed = ApkExtractor.DecompressConcatenatedGzip(archiveStream, ApkExtractionOptions.DefaultMaxDecompressedBytes);
        IReadOnlyList<ApkIndexEntry>? result = null;
        ApkExtractor.ProcessDecompressedTarStreams(decompressed, new ApkExtractionReport(), entry =>
        {
            var name = ApkExtractor.ValidateAndNormalizeEntryPath(entry.Name);
            if (name == "/APKINDEX")
            {
                if (result is not null || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                    throw new InvalidDataException("APKINDEX must be a single regular file.");
                using var reader = new StreamReader(entry.DataStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                result = Parse(reader);
            }
        });

        return result ?? throw new InvalidDataException("APKINDEX file was not found inside APKINDEX.tar.gz archive.");
    }

    /// <summary>
    /// Parses raw <c>APKINDEX</c> text content into <see cref="ApkIndexEntry"/> instances.
    /// </summary>
    /// <param name="content">The raw UTF-8 text of <c>APKINDEX</c>.</param>
    /// <returns>The parsed package entries.</returns>
    public static IReadOnlyList<ApkIndexEntry> Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var reader = new StringReader(content);
        return Parse(reader);
    }

    /// <summary>
    /// Parses an <c>APKINDEX</c> stream via a <see cref="TextReader"/>.
    /// </summary>
    /// <param name="reader">The text reader over <c>APKINDEX</c>.</param>
    /// <returns>The parsed package entries.</returns>
    public static IReadOnlyList<ApkIndexEntry> Parse(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var entries = new List<ApkIndexEntry>();
        var fields = new Dictionary<char, string>();

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                if (fields.Count > 0)
                {
                    entries.Add(BuildEntry(fields));
                    fields.Clear();
                }

                continue;
            }

            if (line.Length >= 2 && line[1] == ':' && !fields.TryAdd(line[0], line[2..]))
            {
                // Alpine breaks a list of 32 KiB into several lines, between two names.
                if (line[0] is not ('D' or 'p')) throw new InvalidDataException($"Duplicate APKINDEX field '{line[0]}'.");
                fields[line[0]] += $" {line[2..]}";
            }
        }

        if (fields.Count > 0)
        {
            entries.Add(BuildEntry(fields));
        }

        return entries;
    }

    private static ApkIndexEntry BuildEntry(Dictionary<char, string> fields)
    {
        fields.TryGetValue('C', out var checksum);
        fields.TryGetValue('P', out var name);
        fields.TryGetValue('V', out var version);
        fields.TryGetValue('A', out var architecture);
        fields.TryGetValue('T', out var description);
        fields.TryGetValue('U', out var url);
        fields.TryGetValue('L', out var license);
        fields.TryGetValue('o', out var origin);

        long packageSize = 0;
        if (fields.TryGetValue('S', out var sizeStr) && !string.IsNullOrWhiteSpace(sizeStr))
        {
            if (!long.TryParse(sizeStr, NumberStyles.None, CultureInfo.InvariantCulture, out packageSize))
                throw new InvalidDataException("Invalid APKINDEX package size.");
        }

        long installedSize = 0;
        if (fields.TryGetValue('I', out var installedStr) && !string.IsNullOrWhiteSpace(installedStr))
        {
            if (!long.TryParse(installedStr, NumberStyles.None, CultureInfo.InvariantCulture, out installedSize))
                throw new InvalidDataException("Invalid APKINDEX installed size.");
        }

        var dependencies = fields.TryGetValue('D', out var depsStr) && !string.IsNullOrWhiteSpace(depsStr)
            ? depsStr.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        var provides = fields.TryGetValue('p', out var providesStr) && !string.IsNullOrWhiteSpace(providesStr)
            ? providesStr.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException("APKINDEX stanza is missing required 'P:' (package name) field.");
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidDataException($"APKINDEX stanza for '{name}' is missing required 'V:' (version) field.");
        }
        foreach (var component in new[] { name, version })
            if (component is "." or ".." || component.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '+' or '-' or '_' or '~')))
                throw new InvalidDataException("APKINDEX name and version must be safe filename components.");

        return new ApkIndexEntry
        {
            Checksum = checksum ?? string.Empty,
            Name = name,
            Version = version,
            Architecture = architecture ?? string.Empty,
            PackageSize = packageSize,
            InstalledSize = installedSize,
            Description = description ?? string.Empty,
            Url = url ?? string.Empty,
            License = license ?? string.Empty,
            Origin = origin ?? name,
            Dependencies = dependencies,
            Provides = provides,
        };
    }
}
