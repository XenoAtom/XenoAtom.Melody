using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// Root model for the pinned machine-readable Linux UAPI specification (<c>uapi-spec.json</c>).
/// </summary>
public sealed class UapiSpec
{
    /// <summary>Gets or sets the specification schema version (currently <c>1</c>).</summary>
    [JsonPropertyName("schemaVersion"), JsonRequired]
    public int SchemaVersion { get; set; }

    /// <summary>Gets or sets kernel provenance metadata and refresh instructions.</summary>
    [JsonPropertyName("provenance"), JsonRequired]
    public UapiProvenance Provenance { get; set; } = new();

    /// <summary>Gets or sets architecture definitions keyed by Linux architecture name (<c>x86_64</c>, <c>aarch64</c>).</summary>
    [JsonPropertyName("architectures"), JsonRequired]
    public Dictionary<string, UapiArchitectureSpec> Architectures { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the ordered list of syscalls exposed by <c>XenoAtom.Melody.Linux</c>.</summary>
    [JsonPropertyName("syscalls"), JsonRequired]
    public List<UapiSyscallSpec> Syscalls { get; set; } = [];

    /// <summary>Gets or sets the list of kernel syscall names required by the freestanding native shim (<c>arch_*.h</c>).</summary>
    [JsonPropertyName("nativeShimSyscalls"), JsonRequired]
    public List<string> NativeShimSyscalls { get; set; } = [];

    /// <summary>Gets or sets the per-architecture <c>O_*</c> open flag bitmasks.</summary>
    [JsonPropertyName("openFlags"), JsonRequired]
    public List<UapiOpenFlagSpec> OpenFlags { get; set; } = [];

    /// <summary>Gets or sets the Linux UAPI <c>ioctl(2)</c> definitions and verified request encodings.</summary>
    [JsonPropertyName("ioctls"), JsonRequired]
    public List<UapiIoctlSpec> Ioctls { get; set; } = [];

    /// <summary>Gets or sets expected struct sizes, alignments, and key field offsets for <c>x86_64</c> and <c>aarch64</c>.</summary>
    [JsonPropertyName("structs"), JsonRequired]
    public List<UapiStructSpec> Structs { get; set; } = [];
}

/// <summary>
/// Provenance metadata documenting the pinned Linux kernel version and upstream source links.
/// </summary>
public sealed class UapiProvenance
{
    /// <summary>Gets or sets the pinned Linux kernel version string (for example, <c>6.12</c>).</summary>
    [JsonPropertyName("kernelVersion"), JsonRequired]
    public string KernelVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream Linux git tag (for example, <c>v6.12</c>).</summary>
    [JsonPropertyName("kernelTag"), JsonRequired]
    public string KernelTag { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream URL for <c>syscall_64.tbl</c>.</summary>
    [JsonPropertyName("x86_64SyscallTableUrl")]
    public string X86_64SyscallTableUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream URL for <c>scripts/syscall.tbl</c>.</summary>
    [JsonPropertyName("aarch64SyscallTableUrl")]
    public string AArch64SyscallTableUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream URL for <c>arch/arm64/kernel/Makefile.syscalls</c>.</summary>
    [JsonPropertyName("aarch64AbiMakefileUrl")]
    public string AArch64AbiMakefileUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets instructions for refreshing the UAPI specification (including <c>CppAst.NET</c> notes).</summary>
    [JsonPropertyName("refreshNotes")]
    public string RefreshNotes { get; set; } = string.Empty;
}

/// <summary>
/// Per-architecture configuration describing syscall table file, ABI filters, and C# target symbols.
/// </summary>
public sealed class UapiArchitectureSpec
{
    /// <summary>Gets or sets the Linux architecture identifier (for example, <c>x86_64</c> or <c>aarch64</c>).</summary>
    [JsonPropertyName("linuxArch"), JsonRequired]
    public string LinuxArch { get; set; } = string.Empty;

    /// <summary>Gets or sets the nested static C# class name inside <c>SyscallNumbers</c> (for example, <c>X64</c> or <c>Arm64</c>).</summary>
    [JsonPropertyName("csharpClassName"), JsonRequired]
    public string CSharpClassName { get; set; } = string.Empty;

    /// <summary>Gets or sets the corresponding <c>LinuxArchitecture</c> enum member name.</summary>
    [JsonPropertyName("csharpEnumMember"), JsonRequired]
    public string CSharpEnumMember { get; set; } = string.Empty;

    /// <summary>Gets or sets the pointer size in bytes (must be <c>8</c>).</summary>
    [JsonPropertyName("pointerSize"), JsonRequired]
    public int PointerSize { get; set; }

    /// <summary>Gets or sets the byte order (must be <c>little</c>).</summary>
    [JsonPropertyName("endianness"), JsonRequired]
    public string Endianness { get; set; } = string.Empty;

    /// <summary>Gets or sets the filename of the pinned <c>.tbl</c> syscall table relative to the specs directory.</summary>
    [JsonPropertyName("syscallTable"), JsonRequired]
    public string SyscallTable { get; set; } = string.Empty;

    /// <summary>Gets or sets the ABI selector tokens active for this architecture.</summary>
    [JsonPropertyName("abis"), JsonRequired]
    public List<string> Abis { get; set; } = [];
}

/// <summary>
/// Maps a canonical Linux kernel syscall name to its managed C# identifier and subsystem category.
/// </summary>
public sealed class UapiSyscallSpec
{
    /// <summary>Gets or sets the Linux kernel syscall name (without <c>__NR_</c>).</summary>
    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the C# PascalCase member name used in <c>LinuxSyscallId</c> and <c>SyscallNumbers</c>.</summary>
    [JsonPropertyName("csharpName"), JsonRequired]
    public string CSharpName { get; set; } = string.Empty;

    /// <summary>Gets or sets the subsystem category (for example, <c>io</c>, <c>filesystem</c>, <c>process</c>, <c>security</c>).</summary>
    [JsonPropertyName("category"), JsonRequired]
    public string Category { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the only architecture that defines the syscall (<c>x86_64</c> or <c>aarch64</c>),
    /// or <see langword="null"/> when both define it.
    /// </summary>
    [JsonPropertyName("architecture")]
    public string? Architecture { get; set; }

    /// <summary>Determines whether <paramref name="architecture"/> defines the syscall.</summary>
    /// <param name="architecture">The Linux architecture name (<c>x86_64</c> or <c>aarch64</c>).</param>
    /// <returns><see langword="true"/> if the syscall has a number on this architecture.</returns>
    public bool IsDefinedOn(string architecture) => Architecture is null || Architecture == architecture;
}

/// <summary>
/// Defines a Linux <c>O_*</c> open flag bitmask across <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public sealed class UapiOpenFlagSpec
{
    /// <summary>Gets or sets the C macro name (for example, <c>O_DIRECTORY</c>).</summary>
    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the numeric bitmask on <c>x86_64</c>.</summary>
    [JsonPropertyName("x86_64"), JsonRequired]
    public ulong X86_64 { get; set; }

    /// <summary>Gets or sets the numeric bitmask on <c>aarch64</c>.</summary>
    [JsonPropertyName("aarch64"), JsonRequired]
    public ulong AArch64 { get; set; }

    /// <summary>Gets or sets the originating Linux UAPI header path.</summary>
    [JsonPropertyName("header"), JsonRequired]
    public string Header { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the bitmask differs across architectures.</summary>
    [JsonPropertyName("archSpecific")]
    public bool ArchSpecific { get; set; }
}

/// <summary>
/// Defines a Linux UAPI <c>ioctl(2)</c> request and its expected encoded request number.
/// </summary>
public sealed class UapiIoctlSpec
{
    /// <summary>Gets or sets the C macro name (for example, <c>DMA_BUF_IOCTL_SYNC</c>).</summary>
    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the transfer direction (<c>None</c>, <c>Write</c>, <c>Read</c>, or <c>ReadWrite</c>).</summary>
    [JsonPropertyName("direction"), JsonRequired]
    public string Direction { get; set; } = string.Empty;

    /// <summary>Gets or sets the magic/type byte as the character with the same value (for example, <c>b</c>, <c>E</c>, or <c>\u00ff</c> for <c>0xFF</c>).</summary>
    [JsonPropertyName("magic"), JsonRequired]
    public string Magic { get; set; } = string.Empty;

    /// <summary>Gets or sets the 8-bit ioctl sequence number.</summary>
    [JsonPropertyName("number"), JsonRequired]
    public byte Number { get; set; }

    /// <summary>Gets or sets the C payload type name.</summary>
    [JsonPropertyName("payloadType"), JsonRequired]
    public string PayloadType { get; set; } = string.Empty;

    /// <summary>Gets or sets the payload size in bytes (must fit in 14 bits).</summary>
    [JsonPropertyName("payloadSize"), JsonRequired]
    public uint PayloadSize { get; set; }

    /// <summary>Gets or sets the expected 32-bit encoded <c>_IOC(dir, type, nr, size)</c> value.</summary>
    [JsonPropertyName("encoded"), JsonRequired]
    public uint Encoded { get; set; }

    /// <summary>Gets or sets the originating Linux UAPI header path.</summary>
    [JsonPropertyName("header"), JsonRequired]
    public string Header { get; set; } = string.Empty;
}

/// <summary>
/// Describes expected size, alignment, and key field offsets for a Linux UAPI struct on <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public sealed class UapiStructSpec
{
    /// <summary>Gets or sets the C struct name (for example, <c>struct epoll_event</c>).</summary>
    [JsonPropertyName("name"), JsonRequired]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the corresponding managed C# type name(s).</summary>
    [JsonPropertyName("csharpType"), JsonRequired]
    public string CSharpType { get; set; } = string.Empty;

    /// <summary>Gets or sets the originating Linux UAPI header path.</summary>
    [JsonPropertyName("header"), JsonRequired]
    public string Header { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the layout differs between <c>x86_64</c> and <c>aarch64</c>.</summary>
    [JsonPropertyName("archSpecific")]
    public bool ArchSpecific { get; set; }

    /// <summary>Gets or sets the <c>x86_64</c> struct layout.</summary>
    [JsonPropertyName("x86_64"), JsonRequired]
    public UapiStructLayout X86_64 { get; set; } = new();

    /// <summary>Gets or sets the <c>aarch64</c> struct layout.</summary>
    [JsonPropertyName("aarch64"), JsonRequired]
    public UapiStructLayout AArch64 { get; set; } = new();
}

/// <summary>
/// Size, alignment, and optional field offsets for a UAPI struct on one architecture.
/// </summary>
public sealed class UapiStructLayout
{
    /// <summary>Gets or sets the struct size in bytes.</summary>
    [JsonPropertyName("size"), JsonRequired]
    public int Size { get; set; }

    /// <summary>Gets or sets the struct alignment in bytes.</summary>
    [JsonPropertyName("alignment"), JsonRequired]
    public int Alignment { get; set; }

    /// <summary>Gets or sets optional verified field byte offsets keyed by C field name.</summary>
    [JsonPropertyName("fieldOffsets")]
    public Dictionary<string, int> FieldOffsets { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Normalized multi-architecture syscall table exported by the <c>export-json</c> command.
/// </summary>
public sealed class MergedSyscallSpec
{
    /// <summary>Gets or sets the export schema version.</summary>
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    /// <summary>Gets or sets the pinned Linux kernel version.</summary>
    [JsonPropertyName("kernelVersion")]
    public string KernelVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream Linux git tag.</summary>
    [JsonPropertyName("kernelTag")]
    public string KernelTag { get; set; } = string.Empty;

    /// <summary>Gets or sets the active ABI filters per architecture.</summary>
    [JsonPropertyName("architectureAbis")]
    public Dictionary<string, IReadOnlyList<string>> ArchitectureAbis { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets total counts across the merged table.</summary>
    [JsonPropertyName("counts")]
    public MergedSyscallCounts Counts { get; set; } = new();

    /// <summary>Gets or sets all syscalls merged across <c>x86_64</c> and <c>aarch64</c>, sorted deterministically by name.</summary>
    [JsonPropertyName("syscalls")]
    public List<MergedSyscallEntry> Syscalls { get; set; } = [];
}

/// <summary>
/// Summary counts for a <see cref="MergedSyscallSpec"/>.
/// </summary>
public sealed class MergedSyscallCounts
{
    /// <summary>Gets or sets the total number of distinct syscall names across both architectures.</summary>
    [JsonPropertyName("totalUnique")]
    public int TotalUnique { get; set; }

    /// <summary>Gets or sets the count of syscalls present in the filtered <c>x86_64</c> table.</summary>
    [JsonPropertyName("x86_64")]
    public int X86_64 { get; set; }

    /// <summary>Gets or sets the count of syscalls present in the filtered <c>aarch64</c> table.</summary>
    [JsonPropertyName("aarch64")]
    public int AArch64 { get; set; }

    /// <summary>Gets or sets the count of syscalls selected for managed <c>XenoAtom.Melody.Linux</c> generation.</summary>
    [JsonPropertyName("managedSpec")]
    public int ManagedSpec { get; set; }

    /// <summary>Gets or sets the count of syscalls selected for the native shim headers.</summary>
    [JsonPropertyName("nativeShimSpec")]
    public int NativeShimSpec { get; set; }
}

/// <summary>
/// A single merged syscall entry across <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public sealed class MergedSyscallEntry
{
    /// <summary>Gets or sets the Linux kernel syscall name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the managed C# identifier when listed in <c>uapi-spec.json</c>.</summary>
    [JsonPropertyName("csharpName")]
    public string? CSharpName { get; set; }

    /// <summary>Gets or sets the subsystem category when listed in <c>uapi-spec.json</c>.</summary>
    [JsonPropertyName("category")]
    public string? Category { get; set; }

    /// <summary>Gets or sets whether the syscall is included in the freestanding native shim.</summary>
    [JsonPropertyName("nativeShim")]
    public bool NativeShim { get; set; }

    /// <summary>Gets or sets the <c>x86_64</c> syscall number, or <see langword="null"/> if absent on <c>x86_64</c>.</summary>
    [JsonPropertyName("x86_64")]
    public int? X86_64 { get; set; }

    /// <summary>Gets or sets the <c>x86_64</c> ABI token, or <see langword="null"/>.</summary>
    [JsonPropertyName("x86_64Abi")]
    public string? X86_64Abi { get; set; }

    /// <summary>Gets or sets the <c>aarch64</c> syscall number, or <see langword="null"/> if absent on <c>aarch64</c>.</summary>
    [JsonPropertyName("aarch64")]
    public int? AArch64 { get; set; }

    /// <summary>Gets or sets the <c>aarch64</c> ABI token, or <see langword="null"/>.</summary>
    [JsonPropertyName("aarch64Abi")]
    public string? AArch64Abi { get; set; }
}

/// <summary>
/// Generation summary emitted as <c>uapi-summary.json</c> by the <c>generate</c> command.
/// </summary>
public sealed class UapiSummary
{
    /// <summary>Gets or sets the schema version of the summary file.</summary>
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    /// <summary>Gets or sets the pinned Linux kernel version.</summary>
    [JsonPropertyName("kernelVersion")]
    public string KernelVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream Linux git tag.</summary>
    [JsonPropertyName("kernelTag")]
    public string KernelTag { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of parsed <c>x86_64</c> syscalls.</summary>
    [JsonPropertyName("x86_64SyscallTableCount")]
    public int X86_64SyscallTableCount { get; set; }

    /// <summary>Gets or sets the number of parsed <c>aarch64</c> syscalls.</summary>
    [JsonPropertyName("aarch64SyscallTableCount")]
    public int AArch64SyscallTableCount { get; set; }

    /// <summary>Gets or sets the number of generated managed C# syscalls.</summary>
    [JsonPropertyName("managedSyscallCount")]
    public int ManagedSyscallCount { get; set; }

    /// <summary>Gets or sets the number of generated native shim syscalls.</summary>
    [JsonPropertyName("nativeShimSyscallCount")]
    public int NativeShimSyscallCount { get; set; }

    /// <summary>Gets or sets the number of documented open flags.</summary>
    [JsonPropertyName("openFlagCount")]
    public int OpenFlagCount { get; set; }

    /// <summary>Gets or sets the number of documented ioctl definitions.</summary>
    [JsonPropertyName("ioctlCount")]
    public int IoctlCount { get; set; }

    /// <summary>Gets or sets the number of documented UAPI structs.</summary>
    [JsonPropertyName("structCount")]
    public int StructCount { get; set; }

    /// <summary>Gets or sets deterministic SHA-256 digests of the generated artifacts keyed by file name.</summary>
    [JsonPropertyName("generatedFilesSha256")]
    public Dictionary<string, string> GeneratedFilesSha256 { get; set; } = new(StringComparer.Ordinal);
}
