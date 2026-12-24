// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.LaterTimesService;

/// <summary>Where the times come from.</summary>
[MelodySettings("test.times", SettingRisk.None, Json = typeof(TimesSettingsJson))]
internal sealed record TimesSettings : IReplaceSettings<TimesSettings>
{
    /// <summary>The servers, the best one first. The sources replace them.</summary>
    [ReplacedBy(nameof(Sources)), MaxCount(4)]
    public string[] Servers { get; init; } = [];

    /// <summary>The name of the clock. The title replaces it.</summary>
    [ReplacedBy(nameof(Title)), StringLength(20)]
    public string Label { get; init; } = "";

    /// <summary>The sources by their address.</summary>
    [MaxCount(4)]
    public Dictionary<string, TimesSource> Sources { get; init; } = [];

    /// <summary>The title of the clock.</summary>
    [StringLength(20)]
    public string Title { get; init; } = "";

    public static TimesSettings Replace(TimesSettings old) => new()
    {
        Sources = old.Servers.Distinct().Index().ToDictionary(static server => server.Item, static server => new TimesSource { Order = server.Index + 1 }),
        Title = old.Label,
    };
}

/// <summary>A source of the time.</summary>
internal sealed record TimesSource
{
    /// <summary>When it is asked. The lowest number comes first.</summary>
    [Range(1, 100)]
    public int Order { get; init; } = 50;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TimesSettings))]
internal sealed partial class TimesSettingsJson : JsonSerializerContext;
