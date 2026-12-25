// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.DisplayService;

/// <summary>How the machine makes its picture.</summary>
[MelodySettings("melody.display", SettingRisk.LosesScreen, IsLive = true, Json = typeof(DisplaySettingsJson))]
internal sealed record DisplaySettings
{
    /// <summary>Whether the display may use the GPU. Without it, the CPU copies each image, which is slower and also works with a faulty driver.</summary>
    public bool UseGpu { get; init; } = true;
}

/// <summary>The types of <see cref="DisplaySettings"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DisplaySettings))]
internal sealed partial class DisplaySettingsJson : JsonSerializerContext;
