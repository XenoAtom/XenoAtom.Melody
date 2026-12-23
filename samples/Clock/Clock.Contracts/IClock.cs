// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace Clock.Contracts;

/// <summary>The right time, also when the clock of the machine is wrong.</summary>
[MelodyContract("sample.clock", 1, Json = typeof(ClockJson))]
public interface IClock
{
    /// <summary>Gets the state of the clock.</summary>
    [Idempotent]
    Task<ClockState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Sets the time by hand, until the clock synchronizes itself again.</summary>
    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent]
    IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>The state of the clock.</summary>
/// <param name="Offset">What to add to the clock of the machine to get the right time.</param>
/// <param name="IsSynchronized">Whether the time comes from the network.</param>
public sealed record ClockState(TimeSpan Offset, bool IsSynchronized);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockState))]
[JsonSerializable(typeof(ClockState2))]
public sealed partial class ClockJson : JsonSerializerContext;
