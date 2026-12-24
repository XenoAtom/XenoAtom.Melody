// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The name and the time zone of the machine.</summary>
/// <remarks>System has this group itself and uses the values. A service reads them with <see cref="IMachine"/>.</remarks>
[MelodySettings("melody.machine", SettingRisk.None, Json = typeof(MachineSettingsJson))]
public sealed record MachineSettings
{
    /// <summary>The name of the machine in its network. Without one, it has the name that it got when it was paired with a PC, or melody.</summary>
    [TextFormat(TextFormat.MachineName)]
    public string? Name { get; init; }

    /// <summary>The time zone of the machine, such as Europe/Paris. The clock itself always runs in UTC.</summary>
    [TextFormat(TextFormat.TimeZone)]
    public string TimeZone { get; init; } = "UTC";
}

/// <summary>The types of <see cref="MachineSettings"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MachineSettings))]
public sealed partial class MachineSettingsJson : JsonSerializerContext;
