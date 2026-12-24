// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Probe;

/// <summary>A service with two versions whose settings have other names and types. Both have the same id, so one replaces the other.</summary>
[MelodyContract("test.times", 1, Json = typeof(ProbeJson))]
public interface ITimesProbe
{
    /// <summary>Tells all settings that the process has got, also the defaults, as JSON.</summary>
    [Idempotent]
    Task<string> GetSettingsAsync(CancellationToken cancellationToken = default);
}
