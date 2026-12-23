using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// AOT/trim-safe <see cref="System.Text.Json"/> source generation context for UAPI specs and exports.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowTrailingCommas = false,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(UapiSpec))]
[JsonSerializable(typeof(MergedSyscallSpec))]
[JsonSerializable(typeof(UapiSummary))]
internal sealed partial class UapiJsonContext : JsonSerializerContext
{
}
