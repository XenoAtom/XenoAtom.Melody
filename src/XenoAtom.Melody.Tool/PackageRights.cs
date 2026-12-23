// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

/// <summary>The rights that a package asks for, and those that a person has accepted.</summary>
internal static class PackageRights
{
    /// <summary>Finds the rights that a person still has to accept, of a package that can be installed. The machine decides by the same rule: who accepts a limit accepts each lower one.</summary>
    /// <param name="check">What the package asks for.</param>
    /// <param name="accepted">The names of the rights that a person has accepted now.</param>
    /// <exception cref="MelodyDeviceException">The package cannot be installed, whatever somebody accepts.</exception>
    public static RequestedRight[] FindMissing(PackageCheck check, IReadOnlyCollection<string> accepted) => check.Errors.Length > 0
        ? throw new MelodyDeviceException($"{check.Id} {check.Version} cannot be installed:\n{string.Join('\n', check.Errors)}", "Nothing was changed.")
        : [.. check.Rights.Where(right => right.NeedsAcceptance && RightLevels.NeedsAcceptance(new PackageRight(right.Name, right.Level, right.Description), accepted))];
}
