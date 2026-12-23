// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.Runtime;

/// <summary>A class of devices that a service can ask for. It is one directory of <c>/dev</c>, so that a device that is plugged in later appears by itself.</summary>
/// <param name="Name">The name, as in <c>[UseDevice("input")]</c>.</param>
/// <param name="Path">The directory.</param>
/// <param name="Groups">The groups that own the device files. The service gets them, and so only the files of the directory that belong to one of them.</param>
internal sealed record DeviceClass(string Name, string Path, uint[] Groups)
{
    /// <summary>Gets all classes.</summary>
    internal static DeviceClass[] All { get; } =
    [
        new("display", "/dev/dri", [SystemDeviceGroups.Video, SystemDeviceGroups.Render]),
        new("gpu", "/dev/dri", [SystemDeviceGroups.Render]),
        new("input", "/dev/input", [SystemDeviceGroups.Input]),
    ];

    /// <summary>Finds a class.</summary>
    /// <returns><see langword="null"/> if there is no such class.</returns>
    internal static DeviceClass? Find(string name) => Array.Find(All, device => device.Name == name);
}
