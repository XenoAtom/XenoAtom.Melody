// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService;

/// <summary>A disk of the machine.</summary>
/// <param name="Path">Its device file.</param>
/// <param name="Model">What it says of itself, cut and without control characters.</param>
/// <param name="Facts">What the kernel knows of it.</param>
/// <param name="Partitions">The partitions that the kernel knows, by their device files.</param>
/// <param name="IsBootDisk">Whether Melody runs from it.</param>
/// <param name="Content">What is on it, one of <see cref="DiskContent"/>.</param>
internal sealed record Disk(string Path, string Model, DeviceFacts Facts, IReadOnlyDictionary<string, DeviceFacts> Partitions, bool IsBootDisk, string Content)
{
    internal DiskInfo ToInfo() => new(Path, Model, Facts.Bytes, Facts.IsReadOnly, IsBootDisk, Content);
}

/// <summary>The disks at one moment.</summary>
/// <param name="Disks">The disks, sorted by their path.</param>
/// <param name="IsBootDiskKnown">Whether it is certain which disk Melody runs from, or that it runs from none.</param>
internal sealed record DiskList(Disk[] Disks, bool IsBootDiskKnown)
{
    // All of them have to fit into one message, also when each character of a model needs six bytes in JSON.
    internal const int MaxDisks = 100, MaxModelLength = 64;

    internal static DiskList Empty { get; } = new([], IsBootDiskKnown: false);

    internal Disk? Find(string path) => Array.Find(Disks, disk => disk.Path == path);

    /// <summary>Finds the disks among the block devices, and reads the partition table of each one. This can wait for a slow disk.</summary>
    /// <param name="devices">All block devices, from <see cref="IDevices"/>.</param>
    /// <param name="machine">Reads them.</param>
    /// <param name="onFailure">Gets why a device was left out.</param>
    internal static DiskList Read(DeviceEntry[] devices, IDiskMachine machine, Action<string> onFailure)
    {
        SystemDevice system = machine.GetSystemDevice();
        var disks = new List<Disk>();
        ILookup<string, DeviceEntry> parts = devices.ToLookup(static device => GetParent(device.Path));
        HashSet<string> paths = [.. devices.Select(static device => device.Path)];
        foreach (DeviceEntry device in devices.OrderBy(static device => device.File, StringComparer.Ordinal))
        {
            if (device.File is null || paths.Contains(GetParent(device.Path)) || BlockDeviceDiscovery.IsExcludedBlockDevice(device.File)) continue;
            string path = $"/dev/{device.File}";
            try
            {
                DeviceFacts facts = machine.GetFacts(path);
                if (facts.Bytes == 0) continue; // A reader without a card.
                Dictionary<string, DeviceFacts> partitions = parts[device.Path].Where(static part => part.File is not null).ToDictionary(static part => $"/dev/{part.File}", part => machine.GetFacts($"/dev/{part.File}"));
                bool isBootDisk = system.Number is { } number && (facts.Number == number || partitions.Values.Any(partition => partition.Number == number));
                disks.Add(new Disk(path, Clean(device.Name), facts, partitions, isBootDisk, ReadContent(path, facts, machine)));
            }
            catch (IOException exception)
            {
                onFailure($"The disk {path} is left out: {exception.Message}");
            }
        }

        if (disks.Count > MaxDisks) onFailure($"Only the first {MaxDisks} of {disks.Count} disks can be used");

        // A disk that is missing here could be the one that Melody runs from.
        bool isKnown = system.IsKnown && (system.Number is null || disks.Exists(static disk => disk.IsBootDisk));
        return new DiskList([.. disks.Take(MaxDisks)], isKnown);
    }

    private static string ReadContent(string path, DeviceFacts facts, IDiskMachine machine)
    {
        try
        {
            using Stream stream = machine.OpenToRead(path);
            GptInspectionResult table = GptDiskFormatter.Inspect(stream, facts.Bytes);
            return table.Kind switch
            {
                DiskPartitionTableKind.Blank => DiskContent.Blank,
                DiskPartitionTableKind.Gpt when !table.PrimaryHeaderValid || !table.BackupHeaderValid => DiskContent.Damaged,
                DiskPartitionTableKind.Gpt when table.HasMelodyLayout || table.HasStandaloneMelodyOsLayout => DiskContent.Melody,
                _ => DiskContent.Other,
            };
        }
        catch (IOException)
        {
            return DiskContent.Damaged;
        }
    }

    private static string GetParent(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    private static string Clean(string? model) => string.Concat((model ?? "").Where(static c => c is >= ' ' and <= '~').Take(MaxModelLength)).Trim();
}
