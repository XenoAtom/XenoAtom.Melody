// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Probe;

/// <summary>The probe with grants: what it can do is what the other one cannot.</summary>
[MelodyContract("test.granted", 1, Json = typeof(ProbeJson))]
public interface IGrantedProbe
{
    /// <summary>Gets what the kernel says about the process.</summary>
    [Idempotent]
    Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken = default);

    /// <summary>Tries something that needs a grant. See <see cref="IProbe.TryAsync"/>.</summary>
    Task<string> TryAsync(string action, string argument = "", CancellationToken cancellationToken = default);

    /// <summary>Calls <c>melody.services</c> with the client of the library.</summary>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns>The ids of the services.</returns>
    Task<string[]> ListServicesAsync(CancellationToken cancellationToken = default);
}
