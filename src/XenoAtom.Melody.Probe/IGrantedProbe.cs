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

    /// <summary>Takes a picture with <c>melody.display</c>. A PC cannot do that itself, because the picture is a descriptor.</summary>
    /// <param name="surface">The number of the surface, or <see langword="null"/> for the screen.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns>The picture, or <see langword="null"/> if there is no such surface, or no screen.</returns>
    Task<ProbePicture?> CaptureAsync(int? surface, CancellationToken cancellationToken = default);
}

/// <summary>What a picture shows, small enough for a message.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Hash">The SHA-256 of the red, green and blue bytes of all pixels.</param>
public sealed record ProbePicture(int Width, int Height, string Hash);
