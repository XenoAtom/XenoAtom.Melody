// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Linux;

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
    /// <summary>Gets the settings that have a value, also a default one, by their name.</summary>
    public Dictionary<string, string> Settings { get; init => field = value ?? []; } = [];

    /// <summary>Gets the time of the source of the image, or 1970.</summary>
    public DateTimeOffset ImageTime { get; init => field = value > DateTimeOffset.UnixEpoch ? value : DateTimeOffset.UnixEpoch; } = DateTimeOffset.UnixEpoch;

    /// <summary>Gets whether the process waits for a debugger before it creates the service.</summary>
    public bool WaitForDebugger { get; init; }
}

/// <summary>A descriptor with a name.</summary>
/// <param name="Name">The name.</param>
/// <param name="Descriptor">The descriptor.</param>
public sealed record NamedDescriptor(string Name, OwnedFd Descriptor);

/// <summary>The types of the contracts between System and the process of a service.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StartInfo))]
[JsonSerializable(typeof(ServiceCaller))]
public sealed partial class ControlJson : JsonSerializerContext;
