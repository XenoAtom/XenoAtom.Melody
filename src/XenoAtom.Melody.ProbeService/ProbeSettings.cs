// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.ProbeService;

/// <summary>The settings of the probe, for the tests of settings that do not work.</summary>
[MelodySettings("test.probe", SettingRisk.None, Json = typeof(ProbeSettingsJson))]
internal sealed record ProbeSettings
{
    /// <summary>A text that changes nothing.</summary>
    public string? Label { get; init; }

    /// <summary>When the process of the probe ends by itself.</summary>
    public ProbeEnd End { get; init; }
}

/// <summary>When the process of the probe ends.</summary>
internal enum ProbeEnd
{
    /// <summary>Not by itself.</summary>
    Never,

    /// <summary>Before the probe is ready.</summary>
    AtStart,

    /// <summary>A second after the probe was ready.</summary>
    WhenReady,
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProbeSettings))]
internal sealed partial class ProbeSettingsJson : JsonSerializerContext;
