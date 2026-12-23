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
/// Source-generated JSON serialization context for the frames of the guest dev channel. PID 1 reads its boot record with the
/// context above, and a program contains all types of a context that it uses.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(GuestChannelRequestEnvelope))]
[JsonSerializable(typeof(GuestChannelResponseEnvelope))]
[JsonSerializable(typeof(GuestInspectRequestPayload))]
[JsonSerializable(typeof(GuestInspectResult))]
[JsonSerializable(typeof(GuestDisplayInfo))]
[JsonSerializable(typeof(GuestServiceInfo))]
[JsonSerializable(typeof(GuestLogsRequestPayload))]
[JsonSerializable(typeof(GuestLogsResult))]
[JsonSerializable(typeof(GuestSyncRequestPayload))]
[JsonSerializable(typeof(GuestSyncFileEntry))]
[JsonSerializable(typeof(GuestSyncResult))]
[JsonSerializable(typeof(GuestSyncFileAck))]
[JsonSerializable(typeof(GuestRebuildRequestPayload))]
[JsonSerializable(typeof(GuestRebuildResult))]
[JsonSerializable(typeof(GuestUpdateRequestPayload))]
[JsonSerializable(typeof(GuestUpdateResult))]
internal sealed partial class GuestChannelJsonContext : JsonSerializerContext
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
