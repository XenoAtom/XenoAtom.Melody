using System.Globalization;
using System.Text.RegularExpressions;

namespace XenoAtom.Linux.CodeGen;

/// <summary>
/// Describes a single detected syscall-number or specification drift item.
/// </summary>
/// <param name="FilePath">Path of the file containing the mismatch.</param>
/// <param name="Architecture">Architecture associated with the mismatch (<c>x86_64</c>, <c>aarch64</c>, or <c>common</c>).</param>
/// <param name="Symbol">The symbol or syscall name that drifted.</param>
/// <param name="Expected">The expected value from the authoritative specification.</param>
/// <param name="Actual">The actual value found in source code.</param>
/// <param name="Message">Human-readable diagnostic summary.</param>
public sealed record DriftMismatch(
    string FilePath,
    string Architecture,
    string Symbol,
    string Expected,
    string Actual,
    string Message);

/// <summary>
/// Aggregate result of running <see cref="DriftVerifier"/> against repository C# and native C headers.
/// </summary>
public sealed class DriftVerificationResult
{
    /// <summary>
    /// Initializes a new instance of <see cref="DriftVerificationResult"/>.
    /// </summary>
    /// <param name="checkedCSharpX64Count">Number of C# <c>X64</c> syscall constants verified.</param>
    /// <param name="checkedCSharpArm64Count">Number of C# <c>Arm64</c> syscall constants verified.</param>
    /// <param name="checkedNativeX64Count">Number of native <c>arch_x86_64.h</c> syscall macros verified.</param>
    /// <param name="checkedNativeArm64Count">Number of native <c>arch_aarch64.h</c> syscall macros verified.</param>
    /// <param name="mismatches">All detected mismatches (empty when clean).</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="mismatches"/> is <see langword="null"/>.</exception>
    public DriftVerificationResult(
        int checkedCSharpX64Count,
        int checkedCSharpArm64Count,
        int checkedNativeX64Count,
        int checkedNativeArm64Count,
        IReadOnlyList<DriftMismatch> mismatches)
    {
        ArgumentNullException.ThrowIfNull(mismatches);

        CheckedCSharpX64Count = checkedCSharpX64Count;
        CheckedCSharpArm64Count = checkedCSharpArm64Count;
        CheckedNativeX64Count = checkedNativeX64Count;
        CheckedNativeArm64Count = checkedNativeArm64Count;
        Mismatches = mismatches;
    }

    /// <summary>Gets a value indicating whether zero drift was detected.</summary>
    public bool IsClean => Mismatches.Count == 0;

    /// <summary>Gets the count of verified C# <c>SyscallNumbers.X64</c> constants.</summary>
    public int CheckedCSharpX64Count { get; }

    /// <summary>Gets the count of verified C# <c>SyscallNumbers.Arm64</c> constants.</summary>
    public int CheckedCSharpArm64Count { get; }

    /// <summary>Gets the count of verified C <c>arch_x86_64.h</c> <c>XL_SYS_*</c> macros.</summary>
    public int CheckedNativeX64Count { get; }

    /// <summary>Gets the count of verified C <c>arch_aarch64.h</c> <c>XL_SYS_*</c> macros.</summary>
    public int CheckedNativeArm64Count { get; }

    /// <summary>Gets the ordered list of detected mismatches.</summary>
    public IReadOnlyList<DriftMismatch> Mismatches { get; }
}

/// <summary>
/// Cross-checks checked-in generated <c>SyscallNumbers.g.cs</c>, <c>arch_x86_64.g.h</c>, and <c>arch_aarch64.g.h</c>
/// against the pinned Linux kernel <c>.tbl</c> syscall tables and <c>uapi-spec.json</c>.
/// </summary>
public static partial class DriftVerifier
{
    /// <summary>
    /// Verifies a repository root containing <c>src/XenoAtom.Linux/SyscallNumbers.g.cs</c>,
    /// <c>src/native/xenoatom_linux/arch_x86_64.g.h</c>, and <c>src/native/xenoatom_linux/arch_aarch64.g.h</c>.
    /// </summary>
    /// <param name="bundle">The loaded and validated UAPI specification and syscall tables.</param>
    /// <param name="repositoryRoot">Repository root directory.</param>
    /// <returns>The <see cref="DriftVerificationResult"/> describing checked counts and any mismatches.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="bundle"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="repositoryRoot"/> is empty.</exception>
    public static DriftVerificationResult VerifyRepository(LoadedUapiBundle bundle, string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);

        string syscallNumbersPath = Path.Combine(repositoryRoot, "src", "XenoAtom.Linux", "SyscallNumbers.g.cs");
        string archX64Path = Path.Combine(repositoryRoot, "src", "native", "xenoatom_linux", "arch_x86_64.g.h");
        string archArm64Path = Path.Combine(repositoryRoot, "src", "native", "xenoatom_linux", "arch_aarch64.g.h");

        return VerifyFiles(bundle, syscallNumbersPath, archX64Path, archArm64Path);
    }

    /// <summary>
    /// Verifies explicit C# and native C header file paths against <paramref name="bundle"/>.
    /// </summary>
    /// <param name="bundle">The loaded and validated UAPI specification and syscall tables.</param>
    /// <param name="syscallNumbersCsPath">Path to <c>SyscallNumbers.cs</c>.</param>
    /// <param name="archX86_64HeaderPath">Path to <c>arch_x86_64.h</c>.</param>
    /// <param name="archAArch64HeaderPath">Path to <c>arch_aarch64.h</c>.</param>
    /// <returns>The <see cref="DriftVerificationResult"/> describing checked counts and any mismatches.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="bundle"/> is <see langword="null"/>.</exception>
    /// <exception cref="FileNotFoundException">Thrown when any target source file does not exist.</exception>
    public static DriftVerificationResult VerifyFiles(
        LoadedUapiBundle bundle,
        string syscallNumbersCsPath,
        string archX86_64HeaderPath,
        string archAArch64HeaderPath)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentException.ThrowIfNullOrWhiteSpace(syscallNumbersCsPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(archX86_64HeaderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(archAArch64HeaderPath);

        if (!File.Exists(syscallNumbersCsPath))
        {
            throw new FileNotFoundException($"Target C# file not found: '{syscallNumbersCsPath}'.", syscallNumbersCsPath);
        }

        if (!File.Exists(archX86_64HeaderPath))
        {
            throw new FileNotFoundException($"Target x86_64 C header not found: '{archX86_64HeaderPath}'.", archX86_64HeaderPath);
        }

        if (!File.Exists(archAArch64HeaderPath))
        {
            throw new FileNotFoundException($"Target aarch64 C header not found: '{archAArch64HeaderPath}'.", archAArch64HeaderPath);
        }

        string csText = File.ReadAllText(syscallNumbersCsPath);
        string x64HeaderText = File.ReadAllText(archX86_64HeaderPath);
        string arm64HeaderText = File.ReadAllText(archAArch64HeaderPath);

        return VerifyContent(
            bundle,
            csText,
            syscallNumbersCsPath,
            x64HeaderText,
            archX86_64HeaderPath,
            arm64HeaderText,
            archAArch64HeaderPath);
    }

    /// <summary>
    /// Verifies raw source texts of <c>SyscallNumbers.cs</c>, <c>arch_x86_64.h</c>, and <c>arch_aarch64.h</c>
    /// against <paramref name="bundle"/>.
    /// </summary>
    /// <param name="bundle">The loaded and validated UAPI specification and syscall tables.</param>
    /// <param name="syscallNumbersCsText">Text content of <c>SyscallNumbers.cs</c>.</param>
    /// <param name="syscallNumbersCsPath">Display path for <c>SyscallNumbers.cs</c>.</param>
    /// <param name="archX86_64HeaderText">Text content of <c>arch_x86_64.h</c>.</param>
    /// <param name="archX86_64HeaderPath">Display path for <c>arch_x86_64.h</c>.</param>
    /// <param name="archAArch64HeaderText">Text content of <c>arch_aarch64.h</c>.</param>
    /// <param name="archAArch64HeaderPath">Display path for <c>arch_aarch64.h</c>.</param>
    /// <returns>The <see cref="DriftVerificationResult"/> describing checked counts and any mismatches.</returns>
    public static DriftVerificationResult VerifyContent(
        LoadedUapiBundle bundle,
        string syscallNumbersCsText,
        string syscallNumbersCsPath,
        string archX86_64HeaderText,
        string archX86_64HeaderPath,
        string archAArch64HeaderText,
        string archAArch64HeaderPath)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(syscallNumbersCsText);
        ArgumentNullException.ThrowIfNull(archX86_64HeaderText);
        ArgumentNullException.ThrowIfNull(archAArch64HeaderText);

        var mismatches = new List<DriftMismatch>();

        var parsedCs = ParseCSharpSyscalls(syscallNumbersCsText, syscallNumbersCsPath, mismatches);
        VerifyCSharpAgainstBundle(bundle, parsedCs, syscallNumbersCsPath, mismatches);

        var parsedX64Header = ParseNativeHeader(archX86_64HeaderText, archX86_64HeaderPath, "x86_64", mismatches);
        VerifyNativeHeaderAgainstBundle(bundle, parsedX64Header, bundle.X86_64Table, "x86_64", archX86_64HeaderPath, mismatches);

        var parsedArm64Header = ParseNativeHeader(archAArch64HeaderText, archAArch64HeaderPath, "aarch64", mismatches);
        VerifyNativeHeaderAgainstBundle(bundle, parsedArm64Header, bundle.AArch64Table, "aarch64", archAArch64HeaderPath, mismatches);

        return new DriftVerificationResult(
            checkedCSharpX64Count: parsedCs.X64Constants.Count,
            checkedCSharpArm64Count: parsedCs.Arm64Constants.Count,
            checkedNativeX64Count: parsedX64Header.Count,
            checkedNativeArm64Count: parsedArm64Header.Count,
            mismatches: mismatches);
    }

    private sealed record ParsedCSharpConst(string CSharpName, int Number, string? DocKernelName);

    private sealed class ParsedCSharpSyscalls
    {
        public Dictionary<string, string?> EnumMembers { get; } = new(StringComparer.Ordinal);
        public List<string> EnumOrder { get; } = [];
        public Dictionary<string, ParsedCSharpConst> X64Constants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ParsedCSharpConst> Arm64Constants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> GetX64SwitchArms { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> GetArm64SwitchArms { get; } = new(StringComparer.Ordinal);
    }

    private static void VerifyCSharpAgainstBundle(
        LoadedUapiBundle bundle,
        ParsedCSharpSyscalls parsed,
        string filePath,
        List<DriftMismatch> mismatches)
    {
        var specByCSharp = bundle.Spec.Syscalls.ToDictionary(static s => s.CSharpName, StringComparer.Ordinal);
        if (!parsed.EnumOrder.SequenceEqual(bundle.Spec.Syscalls.Select(static s => s.CSharpName)))
        {
            mismatches.Add(new DriftMismatch(filePath, "common", "LinuxSyscallId", "specification order",
                "changed enum order", "LinuxSyscallId numeric identities no longer match the specification order."));
        }

        // 1. Verify every spec syscall exists in enum, X64, Arm64, GetX64, and GetArm64 with exact .tbl numbers.
        foreach (var syscall in bundle.Spec.Syscalls)
        {
            int expectedX64 = bundle.X86_64Table.ByName[syscall.Name].Number;
            int expectedArm64 = bundle.AArch64Table.ByName[syscall.Name].Number;

            if (!parsed.EnumMembers.TryGetValue(syscall.CSharpName, out string? enumDoc))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "common", $"LinuxSyscallId.{syscall.CSharpName}", syscall.Name, "<missing>",
                    $"Missing LinuxSyscallId enum member '{syscall.CSharpName}' for syscall '{syscall.Name}'."));
            }
            else if (enumDoc is not null && !string.Equals(enumDoc, syscall.Name, StringComparison.Ordinal))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "common", $"LinuxSyscallId.{syscall.CSharpName}", syscall.Name, enumDoc,
                    $"XML doc for LinuxSyscallId.{syscall.CSharpName} references '{enumDoc}' instead of '{syscall.Name}'."));
            }

            VerifyCSharpConst(
                filePath,
                "x86_64",
                "X64",
                syscall,
                expectedX64,
                parsed.X64Constants,
                mismatches);

            VerifyCSharpConst(
                filePath,
                "aarch64",
                "Arm64",
                syscall,
                expectedArm64,
                parsed.Arm64Constants,
                mismatches);

            string expectedX64Target = $"X64.{syscall.CSharpName}";
            if (!parsed.GetX64SwitchArms.TryGetValue(syscall.CSharpName, out string? actualX64Target))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "x86_64", $"GetX64({syscall.CSharpName})", expectedX64Target, "<missing>",
                    $"Missing GetX64 switch arm for LinuxSyscallId.{syscall.CSharpName}."));
            }
            else if (!string.Equals(actualX64Target, expectedX64Target, StringComparison.Ordinal))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "x86_64", $"GetX64({syscall.CSharpName})", expectedX64Target, actualX64Target,
                    $"GetX64 maps LinuxSyscallId.{syscall.CSharpName} to '{actualX64Target}' instead of '{expectedX64Target}'."));
            }

            string expectedArm64Target = $"Arm64.{syscall.CSharpName}";
            if (!parsed.GetArm64SwitchArms.TryGetValue(syscall.CSharpName, out string? actualArm64Target))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "aarch64", $"GetArm64({syscall.CSharpName})", expectedArm64Target, "<missing>",
                    $"Missing GetArm64 switch arm for LinuxSyscallId.{syscall.CSharpName}."));
            }
            else if (!string.Equals(actualArm64Target, expectedArm64Target, StringComparison.Ordinal))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "aarch64", $"GetArm64({syscall.CSharpName})", expectedArm64Target, actualArm64Target,
                    $"GetArm64 maps LinuxSyscallId.{syscall.CSharpName} to '{actualArm64Target}' instead of '{expectedArm64Target}'."));
            }
        }

        // 2. Flag any extra symbols in SyscallNumbers.cs not listed in uapi-spec.json (and still check doc-mapped numbers if possible).
        foreach (var member in parsed.EnumMembers.Keys)
        {
            if (!specByCSharp.ContainsKey(member))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, "common", $"LinuxSyscallId.{member}", "<not in uapi-spec.json>", member,
                    $"Unexpected LinuxSyscallId member '{member}' is not listed in uapi-spec.json."));
            }
        }

        VerifyNoUnexpectedCSharpConstants(filePath, "x86_64", "X64", parsed.X64Constants, specByCSharp, bundle.X86_64Table, mismatches);
        VerifyNoUnexpectedCSharpConstants(filePath, "aarch64", "Arm64", parsed.Arm64Constants, specByCSharp, bundle.AArch64Table, mismatches);
        foreach (var (method, arms) in new[] { ("GetX64", parsed.GetX64SwitchArms), ("GetArm64", parsed.GetArm64SwitchArms) })
        {
            foreach (string symbol in arms.Keys)
            {
                if (!specByCSharp.ContainsKey(symbol))
                    mismatches.Add(new DriftMismatch(filePath, "common", $"{method}({symbol})",
                        "<not in uapi-spec.json>", arms[symbol], $"Unexpected switch arm '{symbol}' in {method}."));
            }
        }
    }

    private static void VerifyCSharpConst(
        string filePath,
        string arch,
        string className,
        UapiSyscallSpec syscall,
        int expectedNumber,
        Dictionary<string, ParsedCSharpConst> constants,
        List<DriftMismatch> mismatches)
    {
        if (!constants.TryGetValue(syscall.CSharpName, out var found))
        {
            mismatches.Add(new DriftMismatch(
                filePath, arch, $"SyscallNumbers.{className}.{syscall.CSharpName}",
                expectedNumber.ToString(CultureInfo.InvariantCulture), "<missing>",
                $"Missing constant SyscallNumbers.{className}.{syscall.CSharpName} (expected {expectedNumber} for '{syscall.Name}')."));
            return;
        }

        if (found.DocKernelName is not null && !string.Equals(found.DocKernelName, syscall.Name, StringComparison.Ordinal))
        {
            mismatches.Add(new DriftMismatch(
                filePath, arch, $"SyscallNumbers.{className}.{syscall.CSharpName}",
                $"__NR_{syscall.Name}", $"__NR_{found.DocKernelName}",
                $"XML doc for SyscallNumbers.{className}.{syscall.CSharpName} says '__NR_{found.DocKernelName}', expected '__NR_{syscall.Name}'."));
        }

        if (found.Number != expectedNumber)
        {
            mismatches.Add(new DriftMismatch(
                filePath, arch, $"SyscallNumbers.{className}.{syscall.CSharpName} ({syscall.Name})",
                expectedNumber.ToString(CultureInfo.InvariantCulture),
                found.Number.ToString(CultureInfo.InvariantCulture),
                $"Syscall number drift in SyscallNumbers.{className}.{syscall.CSharpName} ('{syscall.Name}'): expected {expectedNumber}, found {found.Number}."));
        }
    }

    private static void VerifyNoUnexpectedCSharpConstants(
        string filePath,
        string arch,
        string className,
        Dictionary<string, ParsedCSharpConst> constants,
        Dictionary<string, UapiSyscallSpec> specByCSharp,
        SyscallTable table,
        List<DriftMismatch> mismatches)
    {
        foreach (var (name, item) in constants)
        {
            if (specByCSharp.ContainsKey(name))
            {
                continue;
            }

            if (item.DocKernelName is not null && table.TryGetByName(item.DocKernelName, out var entry) && entry is not null && entry.Number != item.Number)
            {
                mismatches.Add(new DriftMismatch(
                    filePath, arch, $"SyscallNumbers.{className}.{name} ({item.DocKernelName})",
                    entry.Number.ToString(CultureInfo.InvariantCulture),
                    item.Number.ToString(CultureInfo.InvariantCulture),
                    $"Unregistered constant SyscallNumbers.{className}.{name} ('{item.DocKernelName}') has wrong number {item.Number} (expected {entry.Number})."));
            }
            else
            {
                mismatches.Add(new DriftMismatch(
                    filePath, arch, $"SyscallNumbers.{className}.{name}",
                    "<not in uapi-spec.json>", item.Number.ToString(CultureInfo.InvariantCulture),
                    $"Unexpected constant SyscallNumbers.{className}.{name} = {item.Number} is not listed in uapi-spec.json."));
            }
        }
    }

    private static Dictionary<string, int> ParseNativeHeader(
        string content,
        string filePath,
        string architecture,
        List<DriftMismatch> mismatches)
    {
        var defines = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            // C translation phase 2 joins continued lines before comments are removed.
            content = content.Replace("\\\r\n", "", StringComparison.Ordinal).Replace("\\\n", "", StringComparison.Ordinal);
            SourceSyntax.Tokenize(content, out content);
        }
        catch (InvalidDataException ex)
        {
            mismatches.Add(new DriftMismatch(filePath, architecture, "C source", "well-formed source", "invalid syntax", ex.Message));
            return defines;
        }
        string guard = $"XENOATOM_LINUX_ARCH_{(architecture == "x86_64" ? "X86_64" : "AARCH64")}_H";
        bool guardOpened = false;
        bool guardDefined = false;
        bool guardClosed = false;
        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string trimmed = rawLine.Trim();
            if (!trimmed.StartsWith('#'))
            {
                continue;
            }

            var directive = NativeDirectiveRegex().Match(trimmed);
            string kind = directive.Groups[1].Value;
            string body = directive.Groups[2].Value.Trim();
            if (kind == "ifndef" && body == guard && !guardOpened && !guardDefined)
            {
                guardOpened = true;
                continue;
            }
            if (kind == "define" && body == guard && guardOpened && !guardDefined && !guardClosed)
            {
                guardDefined = true;
                continue;
            }
            if (kind == "include" && body == "<stdint.h>" && guardDefined && !guardClosed)
            {
                continue;
            }
            if (kind == "endif" && body.Length == 0 && guardDefined && !guardClosed)
            {
                guardClosed = true;
                continue;
            }
            if (kind != "define" || !body.StartsWith("XL_SYS_", StringComparison.Ordinal) || !guardDefined || guardClosed)
            {
                mismatches.Add(new DriftMismatch(filePath, architecture, "preprocessor", "unconditional syscall macros",
                    trimmed, "Unsupported or misplaced preprocessor directive; cannot verify effective syscall macros."));
                continue;
            }
            var match = NativeSyscallDefineRegex().Match(trimmed);
            if (!match.Success)
            {
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, trimmed, "#define XL_SYS_<name> <number>", trimmed,
                    $"Malformed XL_SYS_* macro definition: '{trimmed}'."));
                continue;
            }

            string syscallName = match.Groups[1].Value;
            int number;
            try
            {
                number = SourceSyntax.Integer(SourceSyntax.Tokenize(match.Groups[2].Value, out _), native: true);
            }
            catch (InvalidDataException ex)
            {
                mismatches.Add(new DriftMismatch(filePath, architecture, $"XL_SYS_{syscallName}", "integer literal",
                    match.Groups[2].Value, ex.Message));
                continue;
            }

            if (!defines.TryAdd(syscallName, number))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, $"XL_SYS_{syscallName}", "unique #define", number.ToString(CultureInfo.InvariantCulture),
                    $"Duplicate macro definition '#define XL_SYS_{syscallName}' in '{filePath}'."));
            }
        }

        if (!guardClosed)
        {
            mismatches.Add(new DriftMismatch(filePath, architecture, guard, "complete header guard", "<missing>",
                "Missing or incomplete architecture header guard."));
        }
        return defines;
    }

    private static void VerifyNativeHeaderAgainstBundle(
        LoadedUapiBundle bundle,
        Dictionary<string, int> defines,
        SyscallTable table,
        string architecture,
        string filePath,
        List<DriftMismatch> mismatches)
    {
        var expectedSet = new HashSet<string>(bundle.Spec.NativeShimSyscalls, StringComparer.Ordinal);

        // 1. Check every #define XL_SYS_<name> against the authoritative .tbl table and nativeShimSyscalls list.
        foreach (var (syscallName, actualNumber) in defines)
        {
            if (!table.TryGetByName(syscallName, out var entry) || entry is null)
            {
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, $"XL_SYS_{syscallName}", "<present in .tbl>", actualNumber.ToString(CultureInfo.InvariantCulture),
                    $"Native header defines unknown syscall 'XL_SYS_{syscallName} = {actualNumber}' not present in {architecture} .tbl."));
                continue;
            }

            if (actualNumber != entry.Number)
            {
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, $"XL_SYS_{syscallName}",
                    entry.Number.ToString(CultureInfo.InvariantCulture),
                    actualNumber.ToString(CultureInfo.InvariantCulture),
                    $"Syscall number drift in '{filePath}' for XL_SYS_{syscallName}: expected {entry.Number}, found {actualNumber}."));
            }

            if (!expectedSet.Contains(syscallName))
            {
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, $"XL_SYS_{syscallName}",
                    "<listed in nativeShimSyscalls>", actualNumber.ToString(CultureInfo.InvariantCulture),
                    $"Native header defines XL_SYS_{syscallName} which is not listed in uapi-spec.json nativeShimSyscalls."));
            }
        }

        // 2. Check every required nativeShimSyscalls entry is present in the header.
        foreach (string requiredName in bundle.Spec.NativeShimSyscalls)
        {
            if (!defines.ContainsKey(requiredName))
            {
                int expectedNumber = table.ByName[requiredName].Number;
                mismatches.Add(new DriftMismatch(
                    filePath, architecture, $"XL_SYS_{requiredName}",
                    expectedNumber.ToString(CultureInfo.InvariantCulture), "<missing>",
                    $"Missing '#define XL_SYS_{requiredName} {expectedNumber}' in '{filePath}'."));
            }
        }
    }

    [GeneratedRegex(@"^#\s*define\s+XL_SYS_([A-Za-z_][A-Za-z0-9_]*)\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex NativeSyscallDefineRegex();

    [GeneratedRegex(@"^#\s*([A-Za-z_][A-Za-z0-9_]*)\b(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NativeDirectiveRegex();
}
