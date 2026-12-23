// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody;

/// <summary>
/// Source-generated JSON serialization context for the boot record.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(BootRecord))]
internal sealed partial class MelodyJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Source-generated JSON serialization context for the description of an image, and of the trial of a copy.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(SystemImageInfo))]
[JsonSerializable(typeof(SystemTrial))]
internal sealed partial class SystemImageJsonContext : JsonSerializerContext
{
}
