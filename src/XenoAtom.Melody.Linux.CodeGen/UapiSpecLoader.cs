using System.Numerics;
using System.Text.Json;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// Holds a validated <see cref="UapiSpec"/> paired with the parsed <c>x86_64</c> and <c>aarch64</c> Linux syscall tables.
/// </summary>
public sealed class LoadedUapiBundle
{
    /// <summary>
    /// Initializes a new instance of <see cref="LoadedUapiBundle"/>.
    /// </summary>
    /// <param name="specsDirectory">The directory containing <c>uapi-spec.json</c> and the <c>.tbl</c> files.</param>
    /// <param name="spec">The validated UAPI specification.</param>
    /// <param name="x86_64Table">The parsed <c>x86_64</c> syscall table.</param>
    /// <param name="aarch64Table">The parsed <c>aarch64</c> syscall table.</param>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    public LoadedUapiBundle(string specsDirectory, UapiSpec spec, SyscallTable x86_64Table, SyscallTable aarch64Table)
    {
        ArgumentNullException.ThrowIfNull(specsDirectory);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(x86_64Table);
        ArgumentNullException.ThrowIfNull(aarch64Table);

        SpecsDirectory = specsDirectory;
        Spec = spec;
        X86_64Table = x86_64Table;
        AArch64Table = aarch64Table;
    }

    /// <summary>Gets the directory from which specs were loaded.</summary>
    public string SpecsDirectory { get; }

    /// <summary>Gets the validated <see cref="UapiSpec"/>.</summary>
    public UapiSpec Spec { get; }

    /// <summary>Gets the parsed Linux <c>x86_64</c> syscall table.</summary>
    public SyscallTable X86_64Table { get; }

    /// <summary>Gets the parsed Linux <c>aarch64</c> syscall table.</summary>
    public SyscallTable AArch64Table { get; }
}

/// <summary>
/// Loads and validates <c>uapi-spec.json</c> and its paired Linux kernel <c>.tbl</c> syscall tables.
/// </summary>
public static class UapiSpecLoader
{
    /// <summary>Default specification file name.</summary>
    public const string DefaultSpecFileName = "uapi-spec.json";

    /// <summary>
    /// Loads and validates <c>uapi-spec.json</c> from a file path.
    /// </summary>
    /// <param name="specFilePath">Path to <c>uapi-spec.json</c>.</param>
    /// <returns>The validated <see cref="UapiSpec"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="specFilePath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">Thrown when <paramref name="specFilePath"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the JSON spec fails schema or semantic validation.</exception>
    public static UapiSpec LoadSpecFile(string specFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(specFilePath);
        if (!File.Exists(specFilePath))
        {
            throw new FileNotFoundException($"UAPI specification file not found: '{specFilePath}'.", specFilePath);
        }

        string json = File.ReadAllText(specFilePath);
        return ParseSpec(json, specFilePath);
    }

    /// <summary>
    /// Parses and validates <c>uapi-spec.json</c> text content.
    /// </summary>
    /// <param name="json">JSON text content.</param>
    /// <param name="sourceName">Optional source file name for diagnostics.</param>
    /// <returns>The validated <see cref="UapiSpec"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when the JSON cannot be deserialized or fails validation.</exception>
    public static UapiSpec ParseSpec(string json, string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        string source = string.IsNullOrWhiteSpace(sourceName) ? DefaultSpecFileName : sourceName;

        UapiSpec? spec;
        try
        {
            using var document = JsonDocument.Parse(json);
            ValidateJsonProperties(document.RootElement, source);
            spec = document.RootElement.Deserialize(UapiJsonContext.Default.UapiSpec);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Failed to parse '{source}': {ex.Message}", ex);
        }

        if (spec is null)
        {
            throw new InvalidDataException($"'{source}' deserialized to null.");
        }

        ValidateSpec(spec, source);
        return spec;
    }

    /// <summary>
    /// Loads <c>uapi-spec.json</c> and both pinned <c>.tbl</c> syscall tables from <paramref name="specsDirectory"/>
    /// and validates that every configured syscall resolves on both <c>x86_64</c> and <c>aarch64</c>.
    /// </summary>
    /// <param name="specsDirectory">Directory containing <c>uapi-spec.json</c>, <c>syscall_64.tbl</c>, and <c>syscall_generic.tbl</c>.</param>
    /// <returns>The fully loaded and cross-validated <see cref="LoadedUapiBundle"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="specsDirectory"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="specsDirectory"/> does not exist.</exception>
    /// <exception cref="FileNotFoundException">Thrown when a required spec or table file is missing.</exception>
    /// <exception cref="InvalidDataException">Thrown when any validation check fails.</exception>
    public static LoadedUapiBundle LoadBundle(string specsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(specsDirectory);
        if (!Directory.Exists(specsDirectory))
        {
            throw new DirectoryNotFoundException($"Specs directory not found: '{specsDirectory}'.");
        }

        string specPath = Path.Combine(specsDirectory, DefaultSpecFileName);
        var spec = LoadSpecFile(specPath);

        var x64Spec = spec.Architectures["x86_64"];
        var arm64Spec = spec.Architectures["aarch64"];

        string x64TablePath = Path.Combine(specsDirectory, x64Spec.SyscallTable);
        string arm64TablePath = Path.Combine(specsDirectory, arm64Spec.SyscallTable);

        var x64Table = SyscallTableParser.ParseFile(x64TablePath, "x86_64", x64Spec.Abis);
        var arm64Table = SyscallTableParser.ParseFile(arm64TablePath, "aarch64", arm64Spec.Abis);

        ValidateCrossReferences(spec, x64Table, arm64Table, specPath);
        return new LoadedUapiBundle(specsDirectory, spec, x64Table, arm64Table);
    }

    /// <summary>
    /// Computes the Linux generic <c>_IOC(dir, type, nr, size)</c> encoding used on <c>x86_64</c> and <c>aarch64</c>.
    /// </summary>
    /// <param name="direction">Direction name (<c>None</c>, <c>Write</c>, <c>Read</c>, or <c>ReadWrite</c>).</param>
    /// <param name="magic">Magic/type byte.</param>
    /// <param name="number">8-bit ioctl number.</param>
    /// <param name="payloadSize">14-bit payload size in bytes.</param>
    /// <returns>The encoded 32-bit Linux ioctl request value.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="direction"/> is unrecognized.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="payloadSize"/> exceeds 14 bits.</exception>
    public static uint ComputeIoc(string direction, byte magic, byte number, uint payloadSize)
    {
        uint dirBits = direction switch
        {
            "None" => 0u,
            "Write" => 1u,
            "Read" => 2u,
            "ReadWrite" => 3u,
            _ => throw new ArgumentException($"Unknown ioctl direction '{direction}'. Expected None, Write, Read, or ReadWrite.", nameof(direction)),
        };

        if (payloadSize > 0x3FFFu)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadSize), payloadSize, "Linux ioctl payload size must fit in 14 bits.");
        }

        return (dirBits << 30) | (payloadSize << 16) | ((uint)magic << 8) | number;
    }

    private static void ValidateSpec(UapiSpec spec, string source)
    {
        if (spec.SchemaVersion != 1)
        {
            throw new InvalidDataException($"'{source}': Unsupported schemaVersion {spec.SchemaVersion}; expected 1.");
        }

        if (spec.Provenance is null || !IsVersionToken(spec.Provenance.KernelVersion) || !IsVersionToken(spec.Provenance.KernelTag))
        {
            throw new InvalidDataException($"'{source}': provenance.kernelVersion and kernelTag must be non-empty version tokens.");
        }

        if (spec.Architectures is null ||
            spec.Architectures.Count != 2 ||
            !spec.Architectures.TryGetValue("x86_64", out var x64) ||
            !spec.Architectures.TryGetValue("aarch64", out var arm64))
        {
            throw new InvalidDataException($"'{source}': architectures must define both 'x86_64' and 'aarch64'.");
        }

        ValidateArchitecture("x86_64", x64, source);
        ValidateArchitecture("aarch64", arm64, source);

        if (spec.Syscalls is null || spec.Syscalls.Count == 0)
        {
            throw new InvalidDataException($"'{source}': syscalls list must not be empty.");
        }

        var seenKernelNames = new HashSet<string>(StringComparer.Ordinal);
        var seenCSharpNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var syscall in spec.Syscalls)
        {
            if (syscall is null ||
                !SyscallTableParser.IsValidCIdentifier(syscall.Name) ||
                !IsCSharpName(syscall.CSharpName))
            {
                throw new InvalidDataException($"'{source}': Invalid syscall entry (name='{syscall?.Name}', csharpName='{syscall?.CSharpName}').");
            }

            if (string.IsNullOrWhiteSpace(syscall.Category))
            {
                throw new InvalidDataException($"'{source}': Syscall '{syscall.Name}' must specify a non-empty category.");
            }

            if (syscall.Architecture is not (null or "x86_64" or "aarch64"))
            {
                throw new InvalidDataException($"'{source}': Syscall '{syscall.Name}' has unknown architecture '{syscall.Architecture}'.");
            }

            if (!seenKernelNames.Add(syscall.Name))
            {
                throw new InvalidDataException($"'{source}': Duplicate syscall name '{syscall.Name}' in syscalls.");
            }

            if (!seenCSharpNames.Add(syscall.CSharpName))
            {
                throw new InvalidDataException($"'{source}': Duplicate csharpName '{syscall.CSharpName}' in syscalls.");
            }
        }

        if (spec.NativeShimSyscalls is null || spec.NativeShimSyscalls.Count == 0)
        {
            throw new InvalidDataException($"'{source}': nativeShimSyscalls list must not be empty.");
        }

        var seenNativeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in spec.NativeShimSyscalls)
        {
            if (string.IsNullOrWhiteSpace(name) || !SyscallTableParser.IsValidCIdentifier(name))
            {
                throw new InvalidDataException($"'{source}': Invalid nativeShimSyscalls entry '{name}'.");
            }

            if (!seenNativeNames.Add(name))
            {
                throw new InvalidDataException($"'{source}': Duplicate nativeShimSyscalls entry '{name}'.");
            }
        }

        if (spec.OpenFlags is null || spec.Ioctls is null || spec.Structs is null)
        {
            throw new InvalidDataException($"'{source}': openFlags, ioctls and structs must be non-null arrays.");
        }

        {
            var seenFlags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var flag in spec.OpenFlags)
            {
                if (flag is null || !SyscallTableParser.IsValidCIdentifier(flag.Name))
                {
                    throw new InvalidDataException($"'{source}': Invalid openFlags entry '{flag?.Name}'.");
                }

                if (!seenFlags.Add(flag.Name))
                {
                    throw new InvalidDataException($"'{source}': Duplicate openFlags entry '{flag.Name}'.");
                }

                if (string.IsNullOrWhiteSpace(flag.Header) || flag.ArchSpecific != (flag.X86_64 != flag.AArch64))
                {
                    throw new InvalidDataException($"'{source}': Open flag '{flag.Name}' has invalid header or archSpecific metadata.");
                }
            }
        }

        {
            var seenIoctls = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ioctl in spec.Ioctls)
            {
                if (ioctl is null || !SyscallTableParser.IsValidCIdentifier(ioctl.Name))
                {
                    throw new InvalidDataException($"'{source}': Invalid ioctls entry '{ioctl?.Name}'.");
                }

                if (!seenIoctls.Add(ioctl.Name))
                {
                    throw new InvalidDataException($"'{source}': Duplicate ioctls entry '{ioctl.Name}'.");
                }

                if (string.IsNullOrWhiteSpace(ioctl.Header) || string.IsNullOrWhiteSpace(ioctl.PayloadType))
                {
                    throw new InvalidDataException($"'{source}': Ioctl '{ioctl.Name}' requires header and payloadType.");
                }

                if (string.IsNullOrEmpty(ioctl.Magic) || ioctl.Magic.Length != 1 || ioctl.Magic[0] > 0xFF)
                {
                    throw new InvalidDataException($"'{source}': Ioctl '{ioctl.Name}' must have a magic of one character in the range U+0000 to U+00FF, the value of its type byte.");
                }

                uint expectedEncoded;
                try
                {
                    expectedEncoded = ComputeIoc(ioctl.Direction, (byte)ioctl.Magic[0], ioctl.Number, ioctl.PayloadSize);
                }
                catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
                {
                    throw new InvalidDataException($"'{source}': Ioctl '{ioctl.Name}' has invalid encoding parameters: {ex.Message}", ex);
                }

                if (ioctl.Encoded != expectedEncoded)
                {
                    throw new InvalidDataException(
                        $"'{source}': Ioctl '{ioctl.Name}' encoded value 0x{ioctl.Encoded:X8} does not match computed _IOC value 0x{expectedEncoded:X8}.");
                }
            }
        }

        {
            var seenStructs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var st in spec.Structs)
            {
                if (st is null || string.IsNullOrWhiteSpace(st.Name) ||
                    string.IsNullOrWhiteSpace(st.CSharpType) || string.IsNullOrWhiteSpace(st.Header))
                {
                    throw new InvalidDataException($"'{source}': Struct entry must specify a non-empty name.");
                }

                if (!seenStructs.Add(st.Name))
                {
                    throw new InvalidDataException($"'{source}': Duplicate structs entry '{st.Name}'.");
                }

                ValidateStructLayout(st.Name, "x86_64", st.X86_64, source);
                ValidateStructLayout(st.Name, "aarch64", st.AArch64, source);
                bool layoutsDiffer = st.X86_64.Size != st.AArch64.Size || st.X86_64.Alignment != st.AArch64.Alignment ||
                    st.X86_64.FieldOffsets.Count != st.AArch64.FieldOffsets.Count ||
                    st.X86_64.FieldOffsets.Any(field => !st.AArch64.FieldOffsets.TryGetValue(field.Key, out int offset) || offset != field.Value);
                if (st.ArchSpecific != layoutsDiffer)
                {
                    throw new InvalidDataException($"'{source}': Struct '{st.Name}' has inconsistent archSpecific metadata.");
                }
            }
        }

        foreach (var ioctl in spec.Ioctls)
        {
            var payload = spec.Structs.Find(st => st.Name == ioctl.PayloadType);
            if (payload is not null && (ioctl.PayloadSize != payload.X86_64.Size || ioctl.PayloadSize != payload.AArch64.Size) ||
                ioctl.PayloadType == "int" && ioctl.PayloadSize != 4 ||
                ioctl.PayloadType.StartsWith("struct ", StringComparison.Ordinal) && payload is null)
            {
                throw new InvalidDataException($"'{source}': Ioctl '{ioctl.Name}' payload does not match the declared struct layouts.");
            }
        }
    }

    private static void ValidateArchitecture(string key, UapiArchitectureSpec? arch, string source)
    {
        if (arch is null || !string.Equals(arch.LinuxArch, key, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"'{source}': Architecture '{key}' is null or has mismatched linuxArch '{arch?.LinuxArch}'.");
        }

        string expectedClass = key == "x86_64" ? "X64" : "Arm64";
        if (arch.CSharpClassName != expectedClass || arch.CSharpEnumMember != expectedClass)
        {
            throw new InvalidDataException($"'{source}': Architecture '{key}' must use the C# class and enum member '{expectedClass}'.");
        }

        if (arch.PointerSize != 8 || !string.Equals(arch.Endianness, "little", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"'{source}': Architecture '{key}' must be 64-bit little-endian.");
        }

        // A portable basename, not an OS-dependent path. Reject both Windows and Unix separators,
        // drive-relative paths and alternate streams even when validation runs on another OS.
        if (string.IsNullOrEmpty(arch.SyscallTable) ||
            !arch.SyscallTable.EndsWith(".tbl", StringComparison.Ordinal) ||
            !SyscallTableParser.IsValidCIdentifier(arch.SyscallTable.AsSpan(0, arch.SyscallTable.Length - 4)))
        {
            throw new InvalidDataException($"'{source}': Architecture '{key}' has invalid syscallTable '{arch.SyscallTable}'.");
        }

        var expectedAbis = key == "x86_64" ? SyscallTableParser.X86_64Abis : SyscallTableParser.AArch64Abis;
        if (arch.Abis is null || arch.Abis.Count != expectedAbis.Count ||
            arch.Abis.Distinct(StringComparer.Ordinal).Count() != arch.Abis.Count ||
            !new HashSet<string>(arch.Abis, StringComparer.Ordinal).SetEquals(expectedAbis))
        {
            throw new InvalidDataException($"'{source}': Architecture '{key}' must define exactly the supported Linux ABI selectors: {string.Join(", ", expectedAbis)}.");
        }
    }

    private static void ValidateStructLayout(string structName, string arch, UapiStructLayout? layout, string source)
    {
        if (layout is null)
        {
            throw new InvalidDataException($"'{source}': Struct '{structName}' is missing '{arch}' layout.");
        }

        if (layout.Size <= 0)
        {
            throw new InvalidDataException($"'{source}': Struct '{structName}' ({arch}) size must be positive.");
        }

        if (layout.Alignment <= 0 || !BitOperations.IsPow2((uint)layout.Alignment))
        {
            throw new InvalidDataException($"'{source}': Struct '{structName}' ({arch}) alignment {layout.Alignment} must be a positive power of two.");
        }

        if (layout.Size % layout.Alignment != 0 || layout.FieldOffsets is null)
        {
            throw new InvalidDataException($"'{source}': Struct '{structName}' ({arch}) size must be a multiple of alignment and fieldOffsets must not be null.");
        }

        foreach (var (field, offset) in layout.FieldOffsets)
        {
            if (!SyscallTableParser.IsValidCIdentifier(field) || offset < 0 || offset >= layout.Size)
            {
                throw new InvalidDataException(
                    $"'{source}': Struct '{structName}' ({arch}) field '{field}' offset {offset} is out of bounds [0, {layout.Size}).");
            }
        }
    }

    private static void ValidateJsonProperties(JsonElement element, string source)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException($"'{source}': Duplicate JSON property '{property.Name}'.");
                }
                ValidateJsonProperties(property.Value, source);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                ValidateJsonProperties(child, source);
            }
        }
    }

    private static bool IsVersionToken(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    // The generator emits unescaped identifiers into an enum and both nested constant classes.
    private static bool IsCSharpName(string? value) =>
        value is not null && SyscallTableParser.IsValidCIdentifier(value) && !ReservedCSharpNames.Contains(value);

    private static readonly HashSet<string> ReservedCSharpNames = new(
        ("abstract as base bool break byte case catch char checked class const continue decimal default delegate " +
         "do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int " +
         "interface internal is lock long namespace new null object operator out override params private protected " +
         "public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw " +
         "true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while " +
         "__arglist __makeref __reftype __refvalue LinuxSyscallId X64 Arm64 value__ " +
         "Equals GetType GetHashCode ToString ReferenceEquals MemberwiseClone").Split(' '),
        StringComparer.Ordinal);

    private static void ValidateCrossReferences(UapiSpec spec, SyscallTable x64Table, SyscallTable arm64Table, string source)
    {
        foreach (var syscall in spec.Syscalls)
        {
            foreach (var table in new[] { x64Table, arm64Table })
            {
                bool expected = syscall.IsDefinedOn(table.Architecture);
                if (table.ByName.ContainsKey(syscall.Name) != expected)
                {
                    throw new InvalidDataException(expected
                        ? $"'{source}': Managed syscall '{syscall.Name}' was not found in {table.Architecture} syscall table."
                        : $"'{source}': Managed syscall '{syscall.Name}' is specific to {syscall.Architecture} but was found in {table.Architecture} syscall table.");
                }
            }
        }

        foreach (var nativeName in spec.NativeShimSyscalls)
        {
            if (!x64Table.ByName.ContainsKey(nativeName))
            {
                throw new InvalidDataException($"'{source}': Native shim syscall '{nativeName}' was not found in x86_64 syscall table.");
            }

            if (!arm64Table.ByName.ContainsKey(nativeName))
            {
                throw new InvalidDataException($"'{source}': Native shim syscall '{nativeName}' was not found in aarch64 syscall table.");
            }
        }
    }
}
