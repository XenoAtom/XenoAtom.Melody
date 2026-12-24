// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>The paired PC for which a service passes calls on, see <see cref="MelodyClient.OpenTransportAsync(string, int, RelayedPc, CancellationToken)"/>.</summary>
/// <param name="Key">The SHA-256 of the public key that the PC has proven, as 64 hexadecimal digits in lower case. Only this tells two PCs apart.</param>
/// <param name="Name">The name of the PC, for people. Two PCs can have the same one.</param>
public sealed record RelayedPc(string Key, string Name);
