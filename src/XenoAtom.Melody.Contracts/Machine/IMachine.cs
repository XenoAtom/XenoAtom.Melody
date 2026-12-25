// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The machine itself: its name and its time zone. System offers it. Both come from the settings <c>melody.machine</c>, see <see cref="MachineSettings"/>.</summary>
/// <remarks>
/// The process of a service gets both at its start, as <see cref="Environment.MachineName"/> and <see cref="TimeZoneInfo.Local"/>, and does not see a later change there. A service that has to follow a
/// change without a new start uses this contract.
/// </remarks>
[MelodyContract("melody.machine", 1, Json = typeof(MachineJson))]
public interface IMachine
{
    /// <summary>Gives the name and the time zone now, then again each time one of them changes. A slow reader misses some states, but never the last one.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The whole state each time.</returns>
    [Idempotent]
    IAsyncEnumerable<MachineState> WatchStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>The name and the time zone of the machine.</summary>
/// <param name="Name">The name, such as <c>lab-machine</c>: at most 63 letters from a to z, digits and hyphens.</param>
/// <param name="TimeZone">The time zone, such as <c>Europe/Paris</c>, for <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>. It is <c>UTC</c> when nobody has set one.</param>
public sealed record MachineState(string Name, string TimeZone);

/// <summary>The types of <see cref="IMachine"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(MachineState))]
public sealed partial class MachineJson : JsonSerializerContext;
