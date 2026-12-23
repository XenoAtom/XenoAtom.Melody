// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Devlink;

/// <summary>How a machine tells its local network where it is, with DNS-SD: the names that <c>melody.devlink</c> writes and the PC looks for. Everybody in the network can write the same.</summary>
internal static class MachineAnnouncement
{
    /// <summary>The type of the service.</summary>
    public const string ServiceType = "_melody._tcp";

    /// <summary>The entry with the <see cref="PublicKeyHash"/> of the machine.</summary>
    public const string KeyEntry = "key";

    /// <summary>The entry with the version of Melody.</summary>
    public const string VersionEntry = "version";
}
