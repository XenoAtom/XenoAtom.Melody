// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace Clock.Contracts;

/// <summary>A network that knows the time. The clock uses it, and another service offers it.</summary>
[MelodyContract("sample.network", 1, Json = typeof(NetworkJson))]
public interface ISampleNetwork
{
    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent]
    IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Asks a computer of the network for the time.</summary>
    [Idempotent]
    [RequiresPermission("ask-time", PermissionLevel.Normal)]
    Task<DateTimeOffset> AskTimeAsync(CancellationToken cancellationToken = default);
}

/// <summary>The state of the network.</summary>
/// <param name="IsOnline">Whether other computers can be reached.</param>
public sealed record NetworkState(bool IsOnline);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(NetworkState))]
public sealed partial class NetworkJson : JsonSerializerContext;
