// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Single alias mapping entry parsed from Linux <c>modules.alias</c>.
/// </summary>
/// <param name="Pattern">POSIX fnmatch wildcard pattern (for example <c>pci:v00001AF4d*sv*sd*bc*sc*i*</c> or <c>fs-ext4</c>).</param>
/// <param name="ModuleName">Normalized target module name (<c>-</c> mapped to <c>_</c>).</param>
public sealed record ModuleAliasEntry(string Pattern, string ModuleName);

/// <summary>
/// Soft dependency rule parsed from Linux <c>modules.softdep</c>.
/// </summary>
/// <param name="ModuleName">Normalized module name declaring soft dependencies.</param>
/// <param name="PreDependencies">Optional modules or aliases to load before <paramref name="ModuleName"/>.</param>
/// <param name="PostDependencies">Optional modules or aliases to load after <paramref name="ModuleName"/>.</param>
public sealed record ModuleSoftDepEntry(
    string ModuleName,
    IReadOnlyList<string> PreDependencies,
    IReadOnlyList<string> PostDependencies);

/// <summary>
/// Allocation-free POSIX <c>fnmatch</c>-compatible wildcard matcher for Linux kernel <c>MODALIAS</c> patterns.
/// Supports <c>*</c>, <c>?</c>, character classes (<c>[abc]</c>, <c>[a-z]</c>, <c>[!a-z]</c>, <c>[^a-z]</c>),
/// and backslash escapes (<c>\*</c>, <c>\?</c>, <c>\[</c>).
/// </summary>
public static class ModaliasMatcher
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> matches the Linux modalias glob <paramref name="pattern"/>.
    /// </summary>
    /// <param name="pattern">The wildcard pattern from <c>modules.alias</c>.</param>
    /// <param name="value">The concrete <c>MODALIAS</c> or alias string to test.</param>
    public static bool IsMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value)
    {
        int p = 0;
        int v = 0;
        int starPatternIndex = -1;
        int starValueIndex = -1;

        while (v < value.Length)
        {
            if (p < pattern.Length)
            {
                char pc = pattern[p];
                if (pc == '*')
                {
                    while (p < pattern.Length && pattern[p] == '*')
                    {
                        p++;
                    }

                    if (p == pattern.Length)
                    {
                        return true;
                    }

                    starPatternIndex = p;
                    starValueIndex = v;
                    continue;
                }

                if (pc == '?')
                {
                    p++;
                    v++;
                    continue;
                }

                if (pc == '[' && TryMatchCharClass(pattern, p, value[v], out int nextPatternIndex, out bool matched))
                {
                    if (matched)
                    {
                        p = nextPatternIndex;
                        v++;
                        continue;
                    }
                }
                else if (pc == '\\')
                {
                    if (p + 1 < pattern.Length && pattern[p + 1] == value[v])
                    {
                        p += 2;
                        v++;
                        continue;
                    }
                }
                else if (pc == value[v])
                {
                    p++;
                    v++;
                    continue;
                }
            }

            if (starPatternIndex >= 0)
            {
                starValueIndex++;
                v = starValueIndex;
                p = starPatternIndex;
                continue;
            }

            return false;
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private static bool TryMatchCharClass(
        ReadOnlySpan<char> pattern,
        int openBracketIndex,
        char candidate,
        out int nextPatternIndex,
        out bool matched)
    {
        int i = openBracketIndex + 1;
        if (i >= pattern.Length)
        {
            nextPatternIndex = openBracketIndex;
            matched = false;
            return false;
        }

        bool negate = false;
        if (pattern[i] is '!' or '^')
        {
            negate = true;
            i++;
        }

        bool found = false;
        bool first = true;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c == ']' && !first)
            {
                nextPatternIndex = i + 1;
                matched = negate ? !found : found;
                return true;
            }

            first = false;
            if (c == '\\' && i + 1 < pattern.Length)
            {
                i++;
                c = pattern[i];
            }

            if (i + 2 < pattern.Length && pattern[i + 1] == '-' && pattern[i + 2] != ']')
            {
                char rangeEnd = pattern[i + 2];
                int step = 3;
                if (rangeEnd == '\\' && i + 3 < pattern.Length)
                {
                    rangeEnd = pattern[i + 3];
                    step = 4;
                }

                if (candidate >= c && candidate <= rangeEnd)
                {
                    found = true;
                }

                i += step;
            }
            else
            {
                if (candidate == c)
                {
                    found = true;
                }

                i++;
            }
        }

        // Unclosed '[' is treated as a literal '['.
        nextPatternIndex = openBracketIndex;
        matched = false;
        return false;
    }
}

/// <summary>
/// In-memory index of <c>/lib/modules/&lt;release&gt;/</c> metadata (<c>modules.dep</c>, <c>modules.alias</c>,
/// <c>modules.softdep</c>, and <c>modules.builtin</c>) supporting plug-and-play <c>MODALIAS</c> resolution,
/// topological hard dependencies, and <c>pre:</c>/<c>post:</c> soft dependencies.
/// </summary>
public sealed class KernelModuleDatabase
{
    private readonly Dictionary<string, ModuleDependencyEntry> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModuleDependencyEntry> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ModuleSoftDepEntry>> _softDepsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ModuleAliasEntry>> _aliasesByPrefix = new(StringComparer.Ordinal);
    private readonly List<ModuleAliasEntry> _wildcardPrefixAliases = [];
    private readonly HashSet<string> _builtins;

    private KernelModuleDatabase(
        string modulesRootDirectory,
        IReadOnlyList<ModuleDependencyEntry> entries,
        IReadOnlyList<ModuleAliasEntry> aliases,
        IReadOnlyList<ModuleSoftDepEntry> softDeps,
        HashSet<string> builtins)
    {
        ModulesRootDirectory = modulesRootDirectory.TrimEnd('/', '\\');
        Entries = entries;
        Aliases = aliases;
        SoftDeps = softDeps;
        _builtins = builtins;

        foreach (ModuleDependencyEntry entry in entries)
        {
            _byPath[entry.RelativePath] = entry;
            _byName[entry.ModuleName] = entry;
        }

        foreach (ModuleAliasEntry alias in aliases)
        {
            string? prefix = ExtractAliasPrefix(alias.Pattern);
            if (prefix is null)
            {
                _wildcardPrefixAliases.Add(alias);
            }
            else
            {
                if (!_aliasesByPrefix.TryGetValue(prefix, out List<ModuleAliasEntry>? bucket))
                {
                    bucket = [];
                    _aliasesByPrefix[prefix] = bucket;
                }

                bucket.Add(alias);
            }
        }

        foreach (ModuleSoftDepEntry softDep in softDeps)
        {
            if (!_softDepsByName.TryGetValue(softDep.ModuleName, out List<ModuleSoftDepEntry>? list))
            {
                list = [];
                _softDepsByName[softDep.ModuleName] = list;
            }

            list.Add(softDep);
        }
    }

    /// <summary>Gets the root directory (<c>/lib/modules/&lt;release&gt;</c>) represented by this database.</summary>
    public string ModulesRootDirectory { get; }

    /// <summary>Gets all indexed entries from <c>modules.dep</c>.</summary>
    public IReadOnlyList<ModuleDependencyEntry> Entries { get; }

    /// <summary>Gets all alias rules parsed from <c>modules.alias</c>.</summary>
    public IReadOnlyList<ModuleAliasEntry> Aliases { get; }

    /// <summary>Gets all soft dependency rules parsed from <c>modules.softdep</c>.</summary>
    public IReadOnlyList<ModuleSoftDepEntry> SoftDeps { get; }

    /// <summary>Gets normalized module names compiled directly into the kernel (<c>modules.builtin</c>).</summary>
    public IReadOnlySet<string> Builtins => _builtins;

    /// <summary>
    /// Loads a <see cref="KernelModuleDatabase"/> from <paramref name="modulesRootDirectory"/> (typically <c>/lib/modules/&lt;release&gt;</c>).
    /// </summary>
    /// <param name="modulesRootDirectory">Directory containing <c>modules.dep</c> and optional <c>modules.alias</c>, <c>modules.softdep</c>, <c>modules.builtin</c>.</param>
    /// <returns>The loaded database, or <see langword="null"/> if <c>modules.dep</c> does not exist.</returns>
    public static KernelModuleDatabase? TryLoadFromDirectory(string modulesRootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRootDirectory);

        string depPath = Path.Combine(modulesRootDirectory, "modules.dep");
        if (!File.Exists(depPath))
        {
            return null;
        }

        string depText = File.ReadAllText(depPath, Encoding.UTF8);
        string aliasPath = Path.Combine(modulesRootDirectory, "modules.alias");
        string softDepPath = Path.Combine(modulesRootDirectory, "modules.softdep");
        string builtinPath = Path.Combine(modulesRootDirectory, "modules.builtin");

        string? aliasText = File.Exists(aliasPath) ? File.ReadAllText(aliasPath, Encoding.UTF8) : null;
        string? softDepText = File.Exists(softDepPath) ? File.ReadAllText(softDepPath, Encoding.UTF8) : null;
        string? builtinText = File.Exists(builtinPath) ? File.ReadAllText(builtinPath, Encoding.UTF8) : null;

        return Parse(modulesRootDirectory, depText, aliasText, softDepText, builtinText);
    }

    /// <summary>
    /// Parses kernel module metadata text into a <see cref="KernelModuleDatabase"/>.
    /// </summary>
    public static KernelModuleDatabase Parse(
        string modulesRootDirectory,
        string modulesDepContent,
        string? modulesAliasContent = null,
        string? modulesSoftDepContent = null,
        string? modulesBuiltinContent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRootDirectory);
        ArgumentNullException.ThrowIfNull(modulesDepContent);

        IReadOnlyList<ModuleDependencyEntry> entries = ModuleLoader.ParseModulesDep(modulesDepContent);
        IReadOnlyList<ModuleAliasEntry> aliases = modulesAliasContent is not null
            ? ParseModulesAlias(modulesAliasContent)
            : [];
        IReadOnlyList<ModuleSoftDepEntry> softDeps = modulesSoftDepContent is not null
            ? ParseModulesSoftDep(modulesSoftDepContent)
            : [];
        HashSet<string> builtins = modulesBuiltinContent is not null
            ? ParseModulesBuiltin(modulesBuiltinContent)
            : new HashSet<string>(StringComparer.Ordinal);

        return new KernelModuleDatabase(modulesRootDirectory, entries, aliases, softDeps, builtins);
    }

    /// <summary>
    /// Parses Linux <c>modules.alias</c> content (<c>alias &lt;pattern&gt; &lt;module&gt;</c>).
    /// </summary>
    public static IReadOnlyList<ModuleAliasEntry> ParseModulesAlias(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var result = new List<ModuleAliasEntry>();

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (!line.StartsWith("alias", StringComparison.Ordinal) || line.Length <= 5 || !char.IsWhiteSpace(line[5]))
            {
                continue;
            }

            string rest = line[5..].Trim();
            int lastSpace = rest.LastIndexOfAny([' ', '\t']);
            if (lastSpace <= 0 || lastSpace >= rest.Length - 1)
            {
                continue;
            }

            string pattern = rest[..lastSpace].Trim();
            string module = ModuleLoader.NormalizeModuleName(rest[(lastSpace + 1)..].Trim());
            if (pattern.Length > 0 && module.Length > 0)
            {
                result.Add(new ModuleAliasEntry(pattern, module));
            }
        }

        return result;
    }

    /// <summary>
    /// Parses Linux <c>modules.softdep</c> content (<c>softdep &lt;mod&gt; pre: ... post: ...</c>).
    /// </summary>
    public static IReadOnlyList<ModuleSoftDepEntry> ParseModulesSoftDep(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var result = new List<ModuleSoftDepEntry>();

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length < 3 || !string.Equals(tokens[0], "softdep", StringComparison.Ordinal))
            {
                continue;
            }

            string moduleName = ModuleLoader.NormalizeModuleName(tokens[1]);
            var pre = new List<string>();
            var post = new List<string>();
            List<string>? current = null;

            for (int i = 2; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                if (string.Equals(tok, "pre:", StringComparison.Ordinal))
                {
                    current = pre;
                }
                else if (string.Equals(tok, "post:", StringComparison.Ordinal))
                {
                    current = post;
                }
                else if (current is not null)
                {
                    current.Add(tok);
                }
                else
                {
                    // Legacy implicit pre-dependency form (e.g. "softdep cifs gcm")
                    pre.Add(tok);
                }
            }

            if (pre.Count > 0 || post.Count > 0)
            {
                result.Add(new ModuleSoftDepEntry(moduleName, pre, post));
            }
        }

        return result;
    }

    /// <summary>
    /// Parses Linux <c>modules.builtin</c> content into a set of normalized module names.
    /// </summary>
    public static HashSet<string> ParseModulesBuiltin(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var result = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            result.Add(ModuleLoader.NormalizeModuleName(line));
        }

        return result;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="moduleNameOrPath"/> is compiled directly into the kernel.
    /// </summary>
    public bool IsBuiltin(string moduleNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(moduleNameOrPath))
        {
            return false;
        }

        return _builtins.Contains(ModuleLoader.NormalizeModuleName(moduleNameOrPath));
    }

    /// <summary>
    /// Finds all indexed module entries matching a module name, relative path, alias, or hardware <c>MODALIAS</c>.
    /// Built-in modules are skipped because they require no <c>finit_module(2)</c> call.
    /// </summary>
    public IReadOnlyList<ModuleDependencyEntry> ResolveTargets(string nameOrModalias)
    {
        if (string.IsNullOrWhiteSpace(nameOrModalias))
        {
            return [];
        }

        string trimmed = nameOrModalias.Trim();
        string trimmedNoSlash = trimmed.TrimStart('/');

        // 1. Direct relative path lookup
        if (_byPath.TryGetValue(trimmedNoSlash, out ModuleDependencyEntry? directByPath))
        {
            return _builtins.Contains(directByPath.ModuleName) ? [] : [directByPath];
        }

        // 2. Direct normalized module name lookup (when not a colon-delimited hardware modalias)
        if (!trimmed.Contains(':'))
        {
            string norm = ModuleLoader.NormalizeModuleName(trimmedNoSlash);
            if (_builtins.Contains(norm))
            {
                return [];
            }

            if (_byName.TryGetValue(norm, out ModuleDependencyEntry? directByName))
            {
                return [directByName];
            }
        }

        // 3. Alias / MODALIAS wildcard matching against prefix-indexed modules.alias buckets
        var matches = new List<ModuleDependencyEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void MatchBucket(List<ModuleAliasEntry> bucket)
        {
            ReadOnlySpan<char> candidate = trimmed.AsSpan();
            for (int i = 0; i < bucket.Count; i++)
            {
                ModuleAliasEntry alias = bucket[i];
                if (!ModaliasMatcher.IsMatch(alias.Pattern.AsSpan(), candidate))
                {
                    continue;
                }

                if (_builtins.Contains(alias.ModuleName) || !seen.Add(alias.ModuleName))
                {
                    continue;
                }

                if (_byName.TryGetValue(alias.ModuleName, out ModuleDependencyEntry? target))
                {
                    matches.Add(target);
                }
            }
        }

        string lookupPrefix = ExtractCandidatePrefix(trimmed);
        if (_aliasesByPrefix.TryGetValue(lookupPrefix, out List<ModuleAliasEntry>? exactBucket))
        {
            MatchBucket(exactBucket);
        }

        if (_wildcardPrefixAliases.Count > 0)
        {
            MatchBucket(_wildcardPrefixAliases);
        }

        return matches;
    }

    private static string? ExtractAliasPrefix(string pattern)
    {
        int colon = pattern.IndexOf(':');
        ReadOnlySpan<char> prefixSpan = colon > 0 ? pattern.AsSpan(0, colon) : ReadOnlySpan<char>.Empty;
        if (prefixSpan.IndexOfAny(['*', '?', '[', '\\']) >= 0)
        {
            return null;
        }

        if (colon < 0 && pattern.IndexOfAny(['*', '?', '[', '\\']) >= 0)
        {
            return null;
        }

        return colon > 0 ? pattern[..colon] : string.Empty;
    }

    private static string ExtractCandidatePrefix(string candidate)
    {
        int colon = candidate.IndexOf(':');
        return colon > 0 ? candidate[..colon] : string.Empty;
    }

    /// <summary>
    /// Resolves the ordered list of absolute module file paths needed to load <paramref name="nameOrModalias"/>,
    /// including recursive <c>pre:</c> softdeps, topological <c>modules.dep</c> hard dependencies,
    /// the target module(s), and <c>post:</c> softdeps.
    /// </summary>
    public IReadOnlyList<string> ResolveLoadPlan(string nameOrModalias)
    {
        IReadOnlyList<ModuleDependencyEntry> targets = ResolveTargets(nameOrModalias);
        if (targets.Count == 0)
        {
            return [];
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();

        void VisitEntry(ModuleDependencyEntry entry)
        {
            if (_builtins.Contains(entry.ModuleName) || visited.Contains(entry.RelativePath))
            {
                return;
            }

            if (!visiting.Add(entry.RelativePath))
            {
                return;
            }

            // 1. Pre-softdeps (optional: resolve each token as name or alias, e.g. "crc32c" -> "crc32c_generic")
            if (_softDepsByName.TryGetValue(entry.ModuleName, out List<ModuleSoftDepEntry>? softDeps))
            {
                foreach (ModuleSoftDepEntry sd in softDeps)
                {
                    foreach (string pre in sd.PreDependencies)
                    {
                        foreach (ModuleDependencyEntry preTarget in ResolveTargets(pre))
                        {
                            VisitEntry(preTarget);
                        }
                    }
                }
            }

            // 2. Hard dependencies from modules.dep
            foreach (string depPath in entry.Dependencies)
            {
                if (_byPath.TryGetValue(depPath, out ModuleDependencyEntry? depEntry))
                {
                    VisitEntry(depEntry);
                }
            }

            visiting.Remove(entry.RelativePath);
            if (visited.Add(entry.RelativePath))
            {
                ordered.Add($"{ModulesRootDirectory}/{entry.RelativePath}");
            }

            // 3. Post-softdeps
            if (softDeps is not null)
            {
                foreach (ModuleSoftDepEntry sd in softDeps)
                {
                    foreach (string post in sd.PostDependencies)
                    {
                        foreach (ModuleDependencyEntry postTarget in ResolveTargets(post))
                        {
                            VisitEntry(postTarget);
                        }
                    }
                }
            }
        }

        foreach (ModuleDependencyEntry target in targets)
        {
            VisitEntry(target);
        }

        return ordered;
    }
}
