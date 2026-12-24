// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace Clock.Service;

/// <summary>Where the clock gets the time from.</summary>
[MelodySettings("sample.clock", SettingRisk.None, Json = typeof(ClockSettingsJson))]
internal sealed record ClockSettings
{
    /// <summary>Whether the clock takes the time from the network. Without it, somebody has to set the time by hand.</summary>
    public bool UseNetwork { get; init; } = true;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockSettings))]
internal sealed partial class ClockSettingsJson : JsonSerializerContext;
