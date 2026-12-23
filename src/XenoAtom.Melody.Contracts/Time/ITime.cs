// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The clock of the machine, which is set from the network. To read the time, no service needs this contract: its own clock is the same one.</summary>
[MelodyContract("melody.time", 1, Json = typeof(TimeJson))]
public interface ITime
{
    /// <summary>Gets the state of the clock.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state now.</returns>
    [Idempotent]
    Task<ClockState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the state now, then each time a server has answered or somebody has set the time. The passing of the time alone is no change. A slow reader misses some states, but never the last one.
    /// </summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The whole state each time.</returns>
    [Idempotent]
    IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the time by hand, for a machine without a time server. The clock is then not synchronized until the next answer of a server, which counts whatever its time is.
    /// The call fails with <see cref="JsonRpcErrorCodes.InvalidParams"/> when the time is before the build of this Melody, or too far away for the kernel.
    /// </summary>
    /// <param name="time">The time.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the clock has the time.</returns>
    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);
}

/// <summary>The state of the clock.</summary>
/// <param name="Now">The time of the clock when the state was sent.</param>
/// <param name="IsSynchronized">Whether a server has given the time since the start of the machine. It stays <see langword="true"/> without a network. The condition <c>time.synchronized</c> has the same value.</param>
/// <param name="Server">The server that has given the last time, or <see langword="null"/>.</param>
/// <param name="OffsetMilliseconds">How far the clock was behind this server before it was corrected. Negative when it was ahead.</param>
/// <param name="LastAnswer">When this server answered, or <see langword="null"/>.</param>
public sealed record ClockState(DateTimeOffset Now, bool IsSynchronized, string? Server, double OffsetMilliseconds, DateTimeOffset? LastAnswer);

/// <summary>The types of <see cref="ITime"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClockState))]
public sealed partial class TimeJson : JsonSerializerContext;
