using System.Globalization;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// Represents a single parsed row from a Linux kernel <c>.tbl</c> system call table.
/// </summary>
/// <param name="Number">The numeric Linux syscall number.</param>
/// <param name="Abi">The ABI selector column (for example, <c>common</c>, <c>64</c>, <c>x32</c>, or <c>renameat</c>).</param>
/// <param name="Name">The canonical Linux syscall name without the <c>__NR_</c> prefix.</param>
/// <param name="EntryPoint">The kernel entry point symbol, or <see langword="null"/> when reserved/unimplemented.</param>
/// <param name="CompatEntryPoint">The optional compat entry point symbol, or <see langword="null"/>.</param>
/// <param name="NoReturn">Indicates whether the table marks the entry with <c>noreturn</c>.</param>
public sealed record SyscallTableEntry(
    int Number,
    string Abi,
    string Name,
    string? EntryPoint,
    string? CompatEntryPoint,
    bool NoReturn);

/// <summary>
/// Represents a filtered, validated, and deterministically ordered Linux kernel system call table for one architecture.
/// </summary>
public sealed class SyscallTable
{
    private readonly Dictionary<string, SyscallTableEntry> _byName;
    private readonly Dictionary<int, SyscallTableEntry> _byNumber;

    /// <summary>
    /// Initializes a new instance of <see cref="SyscallTable"/>.
    /// </summary>
    /// <param name="architecture">Target architecture name (for example, <c>x86_64</c> or <c>aarch64</c>).</param>
    /// <param name="includedAbis">ABI selectors included when parsing this table.</param>
    /// <param name="entries">Deterministically ordered syscall entries.</param>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    public SyscallTable(string architecture, IReadOnlyList<string> includedAbis, IReadOnlyList<SyscallTableEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(architecture);
        ArgumentNullException.ThrowIfNull(includedAbis);
        ArgumentNullException.ThrowIfNull(entries);

        Architecture = architecture;
        IncludedAbis = includedAbis;
        Entries = entries;

        _byName = new Dictionary<string, SyscallTableEntry>(entries.Count, StringComparer.Ordinal);
        _byNumber = new Dictionary<int, SyscallTableEntry>(entries.Count);
        foreach (var entry in entries)
        {
            _byName.Add(entry.Name, entry);
            _byNumber.Add(entry.Number, entry);
        }
    }

    /// <summary>Gets the target architecture name.</summary>
    public string Architecture { get; }

    /// <summary>Gets the ordered list of ABI selectors included in this table.</summary>
    public IReadOnlyList<string> IncludedAbis { get; }

    /// <summary>Gets the syscall entries sorted ascending by <see cref="SyscallTableEntry.Number"/>.</summary>
    public IReadOnlyList<SyscallTableEntry> Entries { get; }

    /// <summary>Gets a read-only lookup of entries keyed by kernel syscall name.</summary>
    public IReadOnlyDictionary<string, SyscallTableEntry> ByName => _byName;

    /// <summary>Gets a read-only lookup of entries keyed by syscall number.</summary>
    public IReadOnlyDictionary<int, SyscallTableEntry> ByNumber => _byNumber;

    /// <summary>Attempts to retrieve an entry by kernel syscall name.</summary>
    /// <param name="name">The kernel syscall name (without <c>__NR_</c>).</param>
    /// <param name="entry">The matching entry when found.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGetByName(string name, out SyscallTableEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out entry);
    }

    /// <summary>Attempts to retrieve an entry by numeric syscall number.</summary>
    /// <param name="number">The numeric syscall number.</param>
    /// <param name="entry">The matching entry when found.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGetByNumber(int number, out SyscallTableEntry? entry) =>
        _byNumber.TryGetValue(number, out entry);
}

/// <summary>
/// Parses authentic Linux kernel <c>.tbl</c> syscall tables (<c>arch/x86/entry/syscalls/syscall_64.tbl</c>, <c>scripts/syscall.tbl</c>).
/// </summary>
public static class SyscallTableParser
{
    /// <summary>Default ABI selectors for Linux <c>x86_64</c> (<c>syscall_64.tbl</c>; excludes <c>x32</c>).</summary>
    public static IReadOnlyList<string> X86_64Abis { get; } = ["common", "64"];

    /// <summary>
    /// Default ABI selectors for Linux <c>aarch64</c> (<c>scripts/syscall.tbl</c> + <c>arch/arm64/kernel/Makefile.syscalls</c>).
    /// </summary>
    public static IReadOnlyList<string> AArch64Abis { get; } = ["common", "64", "renameat", "rlimit", "memfd_secret"];

    /// <summary>
    /// Reads and parses a Linux kernel <c>.tbl</c> file from disk.
    /// </summary>
    /// <param name="path">Path to the <c>.tbl</c> file.</param>
    /// <param name="architecture">Target architecture label (for example, <c>x86_64</c> or <c>aarch64</c>).</param>
    /// <param name="allowedAbis">ABI selectors to include from the table.</param>
    /// <returns>The parsed and validated <see cref="SyscallTable"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> or <paramref name="architecture"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    /// <exception cref="FileNotFoundException">Thrown when <paramref name="path"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the table contains malformed rows or duplicate entries.</exception>
    public static SyscallTable ParseFile(string path, string architecture, IEnumerable<string> allowedAbis)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(architecture);
        ArgumentNullException.ThrowIfNull(allowedAbis);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Syscall table file not found: '{path}'.", path);
        }

        string content = File.ReadAllText(path);
        return Parse(content, architecture, allowedAbis, path);
    }

    /// <summary>
    /// Parses Linux kernel <c>.tbl</c> text content.
    /// </summary>
    /// <param name="content">Raw text content of the <c>.tbl</c> file.</param>
    /// <param name="architecture">Target architecture label.</param>
    /// <param name="allowedAbis">ABI selectors to include.</param>
    /// <param name="sourceName">Optional source file name used in error diagnostics.</param>
    /// <returns>The parsed and validated <see cref="SyscallTable"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="architecture"/> is empty or <paramref name="allowedAbis"/> has no valid ABIs.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="content"/> or <paramref name="allowedAbis"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when the table contains malformed rows or duplicate syscall numbers/names.</exception>
    public static SyscallTable Parse(
        string content,
        string architecture,
        IEnumerable<string> allowedAbis,
        string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(architecture);
        ArgumentNullException.ThrowIfNull(allowedAbis);

        var abiList = new List<string>();
        var abiSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var abi in allowedAbis)
        {
            if (!IsValidAbiToken(abi))
            {
                throw new ArgumentException("Allowed ABI list must contain valid ABI identifiers.", nameof(allowedAbis));
            }

            if (abiSet.Add(abi))
            {
                abiList.Add(abi);
            }
        }

        if (abiList.Count == 0)
        {
            throw new ArgumentException("At least one allowed ABI must be specified.", nameof(allowedAbis));
        }

        string source = string.IsNullOrWhiteSpace(sourceName) ? "<memory>" : sourceName;
        var entries = new List<SyscallTableEntry>();
        var seenFilteredNumbers = new Dictionary<int, int>();
        var seenFilteredNames = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenAbiNumbers = new HashSet<(string Abi, int Number)>();
        var seenAbiNames = new HashSet<(string Abi, string Name)>();

        Span<Range> tokenRanges = stackalloc Range[8];
        int lineNumber = 0;
        ReadOnlySpan<char> remaining = content.AsSpan();

        while (true)
        {
            int newlineIndex = remaining.IndexOf('\n');
            ReadOnlySpan<char> rawLine;
            bool isLastLine;
            if (newlineIndex >= 0)
            {
                rawLine = remaining[..newlineIndex];
                remaining = remaining[(newlineIndex + 1)..];
                isLastLine = false;
            }
            else
            {
                rawLine = remaining;
                isLastLine = true;
            }

            lineNumber++;
            if (rawLine.Length > 0 && rawLine[^1] == '\r')
            {
                rawLine = rawLine[..^1];
            }

            int commentIndex = rawLine.IndexOf('#');
            ReadOnlySpan<char> line = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim();

            if (!line.IsEmpty)
            {
                int tokenCount = SplitWhitespace(line, tokenRanges);
                if (tokenCount < 3 || tokenCount > 6)
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Expected 3 to 6 columns (<number> <abi> <name> [<entry> [<compat> [noreturn]]]), found {tokenCount}.");
                }

                ReadOnlySpan<char> numberSpan = line[tokenRanges[0]];
                ReadOnlySpan<char> abiSpan = line[tokenRanges[1]];
                ReadOnlySpan<char> nameSpan = line[tokenRanges[2]];

                if (!int.TryParse(numberSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Invalid syscall number '{numberSpan.ToString()}'.");
                }

                if (!IsValidAbiToken(abiSpan))
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Invalid ABI identifier '{abiSpan.ToString()}'.");
                }

                if (!IsValidCIdentifier(nameSpan))
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Invalid syscall name '{nameSpan.ToString()}'.");
                }

                string? entryPoint = null;
                if (tokenCount >= 4)
                {
                    ReadOnlySpan<char> epSpan = line[tokenRanges[3]];
                    if (!epSpan.SequenceEqual("-"))
                    {
                        if (!IsValidCIdentifier(epSpan))
                        {
                            throw new InvalidDataException(
                                $"{source}:{lineNumber}: Invalid entry point '{epSpan.ToString()}'.");
                        }

                        entryPoint = epSpan.ToString();
                    }
                }

                string? compatEntryPoint = null;
                if (tokenCount >= 5)
                {
                    ReadOnlySpan<char> compatSpan = line[tokenRanges[4]];
                    if (!compatSpan.SequenceEqual("-"))
                    {
                        if (!IsValidCIdentifier(compatSpan))
                        {
                            throw new InvalidDataException(
                                $"{source}:{lineNumber}: Invalid compat entry point '{compatSpan.ToString()}'.");
                        }

                        compatEntryPoint = compatSpan.ToString();
                    }
                }

                bool noReturn = false;
                if (tokenCount == 6)
                {
                    ReadOnlySpan<char> attrSpan = line[tokenRanges[5]];
                    if (!attrSpan.SequenceEqual("noreturn"))
                    {
                        throw new InvalidDataException(
                            $"{source}:{lineNumber}: Expected 'noreturn' in column 6, found '{attrSpan.ToString()}'.");
                    }

                    noReturn = true;
                }

                string abi = abiSpan.ToString();
                string name = nameSpan.ToString();
                if (!seenAbiNumbers.Add((abi, number)))
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Duplicate syscall number {number} within ABI '{abi}'.");
                }

                if (!seenAbiNames.Add((abi, name)))
                {
                    throw new InvalidDataException(
                        $"{source}:{lineNumber}: Duplicate syscall name '{name}' within ABI '{abi}'.");
                }

                if (abiSet.Contains(abi))
                {
                    if (seenFilteredNumbers.TryGetValue(number, out int firstNumberLine))
                    {
                        throw new InvalidDataException(
                            $"{source}:{lineNumber}: Duplicate syscall number {number} for architecture '{architecture}' (first defined at line {firstNumberLine}).");
                    }

                    if (seenFilteredNames.TryGetValue(name, out int firstNameLine))
                    {
                        throw new InvalidDataException(
                            $"{source}:{lineNumber}: Duplicate syscall name '{name}' for architecture '{architecture}' (first defined at line {firstNameLine}).");
                    }

                    seenFilteredNumbers.Add(number, lineNumber);
                    seenFilteredNames.Add(name, lineNumber);
                    entries.Add(new SyscallTableEntry(number, abi, name, entryPoint, compatEntryPoint, noReturn));
                }
            }

            if (isLastLine)
            {
                break;
            }
        }

        entries.Sort(static (a, b) => a.Number.CompareTo(b.Number));
        return new SyscallTable(architecture, abiList, entries);
    }

    private static int SplitWhitespace(ReadOnlySpan<char> line, Span<Range> destination)
    {
        int count = 0;
        int index = 0;
        while (index < line.Length)
        {
            while (index < line.Length && char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (index >= line.Length)
            {
                break;
            }

            int start = index;
            while (index < line.Length && !char.IsWhiteSpace(line[index]))
            {
                index++;
            }

            if (count < destination.Length)
            {
                destination[count] = new Range(start, index);
            }

            count++;
        }

        return count;
    }

    internal static bool IsValidAbiToken(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidCIdentifier(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        char first = value[0];
        if (!((first >= 'a' && first <= 'z') || (first >= 'A' && first <= 'Z') || first == '_'))
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
            {
                return false;
            }
        }

        return true;
    }
}
