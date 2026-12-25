// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Control;

/// <summary>What System tells a service at its start.</summary>
/// <param name="Id">The id of the service.</param>
/// <param name="Version">The version of the service.</param>
/// <param name="IsDevelopment">Whether this is a development image. Then the service helps to find mistakes, which takes more time.</param>
/// <param name="StateDirectory">The directory of <see cref="UseStateDirectoryAttribute"/>, or <see langword="null"/>.</param>
/// <param name="Contracts">The contracts that the service may open, as in the names of their methods: <c>sample.network</c>, or <c>sample.network.v2</c> for another major version than 1.</param>
/// <param name="Descriptors">What System opened for the service, and what an earlier process of it gave to <see cref="IMelodySystem.KeepAsync"/>.</param>
public sealed record StartInfo(string Id, string Version, bool IsDevelopment, string? StateDirectory, string[] Contracts, NamedDescriptor[] Descriptors)
{
    /// <summary>Gets the settings, by the name of their group: a JSON object with the values that somebody has set.</summary>
    public Dictionary<string, string> Settings { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets whether System tries <see cref="Settings"/>: they are not saved yet. The service must not keep anything of them for a later start, and what it sets in the kernel has to go away with the
    /// settings that come next.
    /// </summary>
    public bool IsTrial { get; init; }

    /// <summary>Gets the time of the source of the image, or 1970.</summary>
    public DateTimeOffset ImageTime { get; init => field = value > DateTimeOffset.UnixEpoch ? value : DateTimeOffset.UnixEpoch; } = DateTimeOffset.UnixEpoch;
}

/// <summary>A descriptor with a name.</summary>
/// <param name="Name">The name.</param>
/// <param name="Descriptor">The descriptor.</param>
public sealed record NamedDescriptor(string Name, OwnedFd Descriptor);

/// <summary>A change of its settings that a service asks for.</summary>
/// <param name="Group">The name of the group.</param>
/// <param name="Edits">The edits, which count together.</param>
/// <param name="Id">The id that a client of the service has chosen, to follow the change with <c>melody.settings</c> and to confirm it, or <see langword="null"/> when there is none.</param>
/// <param name="Reason">Why, in one line, for the history of the machine, or <see langword="null"/>.</param>
public sealed record ServiceSettingsRequest(string Group, SettingEdit[] Edits, string? Id = null, string? Reason = null);

/// <summary>What System says to a <see cref="ServiceSettingsRequest"/>.</summary>
/// <param name="Problems">What is wrong with the change. Then nothing has happened.</param>
/// <param name="Values">The values that the service has to use now, as in <see cref="StartInfo.Settings"/>, but only with a mark in the place of each password, which has not changed. It is <see langword="null"/> when there
/// are problems, and also when the change is saved already, because the service has the same values as before.</param>
public sealed record ServiceSettingsAnswer(SettingProblem[] Problems, string? Values = null);

/// <summary>The types of the contracts between System and the process of a service.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StartInfo))]
[JsonSerializable(typeof(ServiceCaller))]
[JsonSerializable(typeof(RelayedPc))]
[JsonSerializable(typeof(SettingProblem[]))]
[JsonSerializable(typeof(ServiceSettingsRequest))]
[JsonSerializable(typeof(ServiceSettingsAnswer))]
public sealed partial class ControlJson : JsonSerializerContext;
