// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace Clock.Contracts;

/// <summary>The second version of <see cref="IClock"/>. Its state says where the time comes from, and not only whether it is the network.</summary>
[MelodyContract("sample.clock", 2, Json = typeof(ClockJson))]
public interface IClock2
{
    /// <summary>Gets the state of the clock.</summary>
    [Idempotent]
    Task<ClockState2> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Sets the time by hand, until the clock synchronizes itself again.</summary>
    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes.</summary>
    [Idempotent]
    IAsyncEnumerable<ClockState2> WatchStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>The state of the clock in <see cref="IClock2"/>.</summary>
/// <param name="Offset">What to add to the clock of the machine to get the right time.</param>
/// <param name="Source">Where the time comes from: <c>machine</c> until somebody has set it, <c>hand</c> or <c>network</c>. Later versions can have more.</param>
public sealed record ClockState2(TimeSpan Offset, string Source);
