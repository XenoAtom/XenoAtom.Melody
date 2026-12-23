// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.Runtime;

/// <summary>A class of devices that a service can ask for. It is one directory of <c>/dev</c>, so that a device that is plugged in later appears by itself.</summary>
/// <param name="Name">The name, as in <c>[UseDevice("input")]</c>.</param>
/// <param name="Path">The directory.</param>
/// <param name="Groups">The groups that own the device files. The service gets them, and so only the files of the directory that belong to one of them.</param>
internal sealed record DeviceClass(string Name, string Path, uint[] Groups)
{
    private const string DevicesRoot = "/dev";

    /// <summary>
    /// Gets whether nobody can have the class only to read. A driver for graphics does not ask how a card was opened, so a service that may only read could also draw, and show its own picture.
    /// </summary>
    internal bool IsAlwaysWritten { get; init; }

    /// <summary>Gets all classes.</summary>
    internal static DeviceClass[] All { get; } =
    [
        new("disks", DevicesRoot, [SystemDeviceGroups.Disk]), // They have no directory of their own. The drivers of disks ask how one was opened, so a service can have them only to read.
        new("display", "/dev/dri", [SystemDeviceGroups.Video, SystemDeviceGroups.Render]) { IsAlwaysWritten = true },
        new("gpu", "/dev/dri", [SystemDeviceGroups.Render]) { IsAlwaysWritten = true },
        new("input", "/dev/input", [SystemDeviceGroups.Input]),
    ];

    /// <summary>Finds a class.</summary>
    /// <returns><see langword="null"/> if there is no such class.</returns>
    internal static DeviceClass? Find(string name) => Array.Find(All, device => device.Name == name);

    /// <summary>
    /// Opens the directory, and creates it when there is no device yet. The kernel removes a directory of <c>/dev</c> with the last device
    /// in it, and creates another one for the next device, which a running service would not see. A file that is no device prevents this.
    /// </summary>
    /// <exception cref="LinuxException">The directory cannot be opened, or a part of the path is a link.</exception>
    /// <exception cref="IOException">The directory or the file cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root.</exception>
    internal OwnedFd OpenDirectory()
    {
        string keep = $"{Path}/.keep";
        if (Path != DevicesRoot && !File.Exists(keep))
        {
            Directory.CreateDirectory(Path);
            File.WriteAllBytes(keep, []);
        }

        var how = OpenHow.Create(OpenFlags.Path | OpenFlags.Directory | OpenFlags.CloExec, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(Path), in how).ThrowIfError($"open the devices '{Path}'");
    }
}
