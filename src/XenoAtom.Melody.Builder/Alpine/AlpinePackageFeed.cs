// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace XenoAtom.Melody.Builder.Alpine;

/// <summary>
/// Indexes parsed Alpine <see cref="ApkIndexEntry"/> records and resolves transitive runtime dependencies,
/// including virtual/shared-library <c>provides</c> tokens such as <c>so:libc.musl-x86_64.so.1</c>.
/// </summary>
public sealed class AlpinePackageFeed
{
    private readonly Dictionary<string, ApkIndexEntry> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ApkIndexEntry>> _byProvide = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new <see cref="AlpinePackageFeed"/> from one or more index entries.
    /// </summary>
    /// <param name="entries">The parsed APKINDEX entries.</param>
    public AlpinePackageFeed(IEnumerable<ApkIndexEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var entry in entries)
        {
            if (!_byName.TryAdd(entry.Name, entry))
                throw new InvalidDataException($"Ambiguous duplicate package '{entry.Name}' in Alpine feed.");
            RegisterProvide(entry.Name, entry);

            foreach (var rawProvide in entry.Provides)
            {
                var provideKey = StripVersionConstraint(rawProvide);
                if (!string.IsNullOrEmpty(provideKey))
                {
                    RegisterProvide(provideKey, entry);
                }
            }
        }
    }

    /// <summary>
    /// Gets the total number of distinct packages in this feed.
    /// </summary>
    public int Count => _byName.Count;

    /// <summary>
    /// Tries to find a package by exact package name.
    /// </summary>
    /// <param name="packageName">Exact package name.</param>
    /// <param name="entry">The matching package entry if found.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGetPackage(string packageName, out ApkIndexEntry? entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        return _byName.TryGetValue(packageName, out entry);
    }

    /// <summary>
    /// Resolves a single dependency token (exact name or virtual/soname provide with optional version constraint)
    /// to its provider <see cref="ApkIndexEntry"/>.
    /// </summary>
    /// <param name="dependencyToken">The dependency token from <c>D:</c> or a package name.</param>
    /// <param name="entry">The resolved entry if found.</param>
    /// <returns><see langword="true"/> if resolved; otherwise <see langword="false"/>.</returns>
    public bool TryResolveDependency(string dependencyToken, out ApkIndexEntry? entry)
        => TryResolveDependency(dependencyToken, preferredPackages: null, out entry);

    private bool TryResolveDependency(
        string dependencyToken,
        ISet<string>? preferredPackages,
        out ApkIndexEntry? entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dependencyToken);
        dependencyToken = dependencyToken.Trim();

        var key = StripVersionConstraint(dependencyToken);
        if (_byName.TryGetValue(key, out entry) && MatchesDependency(entry, dependencyToken))
        {
            return true;
        }

        if (_byProvide.TryGetValue(key, out var providers) && providers.Count > 0)
        {
            // Deterministic selection among providers satisfying the constraint,
            // preferring explicitly requested root packages when multiple providers exist
            // (for example icu-data-full over icu-data-en when icu-data-full is requested).
            entry = providers
                .Where(p => MatchesDependency(p, dependencyToken))
                .OrderByDescending(p => preferredPackages is not null && preferredPackages.Contains(p.Name))
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            return entry is not null;
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Resolves the complete transitive runtime dependency closure for the requested root packages
    /// in deterministic topological order (dependencies before dependents when acyclic).
    /// </summary>
    /// <param name="rootPackages">Root package names or dependency tokens to resolve.</param>
    /// <param name="excludedPackages">Optional package names to skip (for example <c>/bin/sh</c> or unwanted busybox shells).</param>
    /// <returns>The ordered list of resolved <see cref="ApkIndexEntry"/> packages.</returns>
    /// <exception cref="InvalidDataException">Thrown if a required package or dependency cannot be resolved or conflicts with a selected package.</exception>
    public IReadOnlyList<ApkIndexEntry> ResolveClosure(
        IEnumerable<string> rootPackages,
        ISet<string>? excludedPackages = null)
    {
        ArgumentNullException.ThrowIfNull(rootPackages);

        var rootList = rootPackages.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        var preferredPackages = new HashSet<string>(rootList, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<ApkIndexEntry>();

        void Visit(ApkIndexEntry pkg)
        {
            if (visited.Contains(pkg.Name))
            {
                return;
            }

            if (!visiting.Add(pkg.Name))
            {
                // Mutual runtime dependencies (e.g., libc/libgcc cycles in distros) are allowed in APK;
                // break the cycle cleanly without infinite recursion.
                return;
            }

            foreach (var rawDep in pkg.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(rawDep))
                {
                    continue;
                }

                if (rawDep[0] == '!')
                {
                    conflicts.Add(rawDep[1..]);
                    continue;
                }

                // Ignore shell interpreter virtual deps when excluded or optional
                var depKey = StripVersionConstraint(rawDep);
                if (excludedPackages is not null && excludedPackages.Contains(depKey))
                {
                    continue;
                }

                if (!TryResolveDependency(rawDep, preferredPackages, out var depPkg) || depPkg is null)
                {
                    throw new InvalidDataException(
                        $"Unresolved Alpine dependency '{rawDep}' required by '{pkg.Name}-{pkg.Version}'.");
                }

                if (excludedPackages is not null && excludedPackages.Contains(depPkg.Name))
                {
                    continue;
                }

                Visit(depPkg);
            }

            visiting.Remove(pkg.Name);
            if (visited.Add(pkg.Name))
            {
                ordered.Add(pkg);
            }
        }

        foreach (var root in rootList)
        {
            if (!TryResolveDependency(root, preferredPackages, out var pkg) || pkg is null)
            {
                throw new InvalidDataException($"Requested Alpine package '{root}' was not found in the feed.");
            }
            if (excludedPackages?.Contains(pkg.Name) == true)
                throw new InvalidDataException($"Requested package '{pkg.Name}' is explicitly excluded.");

            Visit(pkg);
        }

        foreach (var pkg in ordered)
        {
            if (conflicts.Any(c => MatchesDependency(pkg, c)))
            {
                throw new InvalidDataException(
                    $"Package conflict detected: '{pkg.Name}' is excluded by a '!' conflict rule in the resolved closure.");
            }
        }

        return ordered;
    }

    private void RegisterProvide(string key, ApkIndexEntry entry)
    {
        if (!_byProvide.TryGetValue(key, out var list))
        {
            list = [];
            _byProvide[key] = list;
        }

        if (!list.Contains(entry))
        {
            list.Add(entry);
        }
    }

    private static bool MatchesDependency(ApkIndexEntry package, string token)
    {
        token = token.Trim();
        var key = StripVersionConstraint(token);
        if (key == package.Name && MatchesVersion(package.Version, token[key.Length..])) return true;
        foreach (var provide in package.Provides)
        {
            if (StripVersionConstraint(provide) != key) continue;
            var version = provide.Length > key.Length && provide[key.Length] == '=' ? provide[(key.Length + 1)..] : null;
            if (MatchesVersion(version, token[key.Length..])) return true;
        }
        return false;
    }

    // This is a pinned-feed resolver, not apk's SAT solver. Exact matches work for
    // every version; ordered comparisons intentionally reject unsupported Alpine
    // suffix forms instead of silently ignoring their constraints.
    private static bool MatchesVersion(string? version, string constraint)
    {
        if (constraint.Length == 0) return true;
        if (version is null) return false;
        var operatorLength = constraint.TakeWhile(c => "=<>~".Contains(c)).Count();
        var op = constraint[..operatorLength];
        var required = constraint[operatorLength..];
        if (required.Length == 0) throw new InvalidDataException("Empty dependency version.");
        if (op == "=") return version == required;
        if (op is not ("<" or ">" or "<=" or ">=" or "~"))
            throw new InvalidDataException($"Unsupported dependency operator '{op}'.");
        static (string[] Parts, string? Revision) ParseNumeric(string text)
        {
            var split = text.Split("-r", StringSplitOptions.None);
            var parts = split[0].Split('.');
            if (split.Length > 2 || parts.Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit)) ||
                (split.Length == 2 && (split[1].Length == 0 || !split[1].All(char.IsAsciiDigit))))
                throw new InvalidDataException($"Ordered comparison of Alpine version '{text}' is not supported; use an exact pin.");
            return (parts, split.Length == 2 ? split[1] : null);
        }
        static int CompareDigits(string a, string b)
        {
            a = a.TrimStart('0'); b = b.TrimStart('0');
            var length = a.Length.CompareTo(b.Length);
            return length != 0 ? length : string.CompareOrdinal(a, b);
        }
        var left = ParseNumeric(version);
        var right = ParseNumeric(required);
        var comparison = 0;
        for (var i = 0; i < Math.Min(left.Parts.Length, right.Parts.Length); i++)
        {
            comparison = i > 0 && (left.Parts[i][0] == '0' || right.Parts[i][0] == '0')
                ? string.CompareOrdinal(left.Parts[i], right.Parts[i])
                : CompareDigits(left.Parts[i], right.Parts[i]);
            if (comparison != 0) break;
        }
        if (comparison == 0 && op == "~" && right.Revision is null && left.Parts.Length >= right.Parts.Length) return true;
        if (comparison == 0) comparison = left.Parts.Length.CompareTo(right.Parts.Length);
        if (comparison == 0)
            comparison = left.Revision is null ? (right.Revision is null ? 0 : -1) :
                right.Revision is null ? 1 : CompareDigits(left.Revision, right.Revision);
        return op switch { "<" => comparison < 0, ">" => comparison > 0, "<=" => comparison <= 0, ">=" => comparison >= 0, "~" => comparison == 0, _ => false };
    }

    /// <summary>
    /// Strips APK dependency version operators (<c>=</c>, <c>&lt;</c>, <c>&gt;</c>, <c>~</c>) from a token.
    /// </summary>
    /// <param name="token">Raw APK dependency or provide token.</param>
    /// <returns>The normalized package or provide identifier.</returns>
    public static string StripVersionConstraint(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var span = token.AsSpan().Trim();
        var opIndex = span.IndexOfAny("=<>~");
        return opIndex >= 0 ? span[..opIndex].ToString() : span.ToString();
    }
}
