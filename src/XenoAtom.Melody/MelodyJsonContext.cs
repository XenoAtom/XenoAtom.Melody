// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody;

/// <summary>
/// Source-generated JSON serialization context for Melody manifests, policies and boot records.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ComponentManifest))]
[JsonSerializable(typeof(ResourceUsageRequest))]
[JsonSerializable(typeof(DirectoryRequest))]
[JsonSerializable(typeof(DeviceRequest))]
[JsonSerializable(typeof(IsolationRequest))]
[JsonSerializable(typeof(PolicyCatalogDocument))]
[JsonSerializable(typeof(PolicyRuleDocument))]
[JsonSerializable(typeof(DirectoryPolicyEntry))]
[JsonSerializable(typeof(DevicePolicyEntry))]
[JsonSerializable(typeof(ResourceQuota))]
[JsonSerializable(typeof(BootRecord))]
internal sealed partial class MelodyJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Indented source-generated JSON serialization context for durable boot records and policy files.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(BootRecord))]
[JsonSerializable(typeof(ComponentManifest))]
[JsonSerializable(typeof(PolicyCatalogDocument))]
internal sealed partial class MelodyIndentedJsonContext : JsonSerializerContext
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
