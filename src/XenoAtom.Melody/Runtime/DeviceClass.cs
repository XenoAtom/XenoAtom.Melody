// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Runtime;

/// <summary>A class of devices that a service can ask for. It is one directory of <c>/dev</c>, so that a device that is plugged in later appears by itself.</summary>
/// <param name="Name">The name, as in <c>[UseDevice("input")]</c>.</param>
/// <param name="Path">The directory.</param>
/// <param name="Groups">The groups that own the device files. The service gets them, and so only the files of the directory that belong to one of them.</param>
internal sealed record DeviceClass(string Name, string Path, uint[] Groups)
{
    private const string DevicesRoot = "/dev", VulkanDrivers = "/usr/share/vulkan", DeviceNumbers = "/sys/dev/char";

    /// <summary>
    /// Gets whether nobody can have the class only to read. A driver for graphics does not ask how a card was opened, so a service that may only read could also draw, and show its own picture.
    /// </summary>
    internal bool IsAlwaysWritten { get; init; }

    /// <summary>Gets the directories where libraries read which devices there are and how to use them. The service can only read them, and starts without one that does not exist.</summary>
    internal string[] Descriptions { get; init; } = [];

    /// <summary>Finds more directories like <see cref="Descriptions"/>, which depend on the devices of the machine.</summary>
    internal Func<string[]> FindDescriptions { get; init; } = static () => [];

    /// <summary>Gets all classes.</summary>
    internal static DeviceClass[] All { get; } =
    [
        new("disks", DevicesRoot, [SystemDeviceGroups.Disk]), // They have no directory of their own. The drivers of disks ask how one was opened, so a service can have them only to read.
        // A card can appear while the service runs, anywhere in /sys/devices.
        new("display", "/dev/dri", [SystemDeviceGroups.Video, SystemDeviceGroups.Render]) { IsAlwaysWritten = true, Descriptions = [VulkanDrivers, "/sys/class/drm", DeviceNumbers, "/sys/devices"] },
        // Every app can have this class. It sees the GPUs, but not the serial numbers and the network addresses of other devices.
        new("gpu", "/dev/dri", [SystemDeviceGroups.Render]) { IsAlwaysWritten = true, Descriptions = [VulkanDrivers, DeviceNumbers], FindDescriptions = static () => FindGpus("/sys") },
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

    /// <summary>Finds the directories of the GPUs, where a driver of Vulkan reads which model it has.</summary>
    /// <param name="root">Where sysfs is mounted.</param>
    internal static string[] FindGpus(string root)
    {
        var classDirectory = new DirectoryInfo($"{root}/class/drm");
        if (!classDirectory.Exists) return [];

        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (DirectoryInfo node in classDirectory.GetDirectories("renderD*"))
        {
            // Such as /sys/devices/pci0000:00/0000:00:02.0/drm/renderD128. A virtual GPU is one directory deeper, in virtio0, and is still a PCI device for its driver.
            if (node.ResolveLinkTarget(returnFinalTarget: true) is not DirectoryInfo { Parent.Parent: { } device }) continue;
            if (device.Name.StartsWith("virtio", StringComparison.Ordinal)) device = device.Parent!;
            found.Add(device.FullName);
        }

        return [.. found];
    }
}
