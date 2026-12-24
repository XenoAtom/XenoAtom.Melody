// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.EarlierTimesService;

/// <summary>Where the times come from.</summary>
[MelodySettings("test.times", SettingRisk.None, Json = typeof(TimesSettingsJson))]
internal sealed record TimesSettings
{
    /// <summary>The servers, the best one first.</summary>
    [MaxCount(4)]
    public string[] Servers { get; init; } = [];

    /// <summary>The name of the clock.</summary>
    [StringLength(20)]
    public string Label { get; init; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TimesSettings))]
internal sealed partial class TimesSettingsJson : JsonSerializerContext;
