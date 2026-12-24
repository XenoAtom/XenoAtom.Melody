// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.TimeService;

/// <summary>Where the machine gets its time from.</summary>
[MelodySettings("melody.time", SettingRisk.None, Json = typeof(TimeSettingsJson))]
internal sealed record TimeSettings
{
    /// <summary>The time servers, the best one first. Without any, the machine uses those of DHCP, or time.cloudflare.com.</summary>
    [MaxCount(TimeService.MaxServerCount), TextFormat(TextFormat.HostAndPort)]
    public string[] Servers { get; init; } = [];
}

/// <summary>The types of <see cref="TimeSettings"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TimeSettings))]
internal sealed partial class TimeSettingsJson : JsonSerializerContext;
