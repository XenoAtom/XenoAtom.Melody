// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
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
/// <param name="Table">The number in its GPT, which no other disk should have.</param>
/// <param name="HasSystemPartitions">Whether it has the partitions for two copies of the system.</param>
internal sealed record Disk(string Path, string Model, DeviceFacts Facts, IReadOnlyDictionary<string, DeviceFacts> Partitions, bool IsBootDisk, string Content, Guid? Table, bool HasSystemPartitions)
{
    /// <summary>Gets the serial number, or <see langword="null"/> when the disk does not tell one.</summary>
    internal string? Serial { get; init; }

    /// <summary>The kernel counts the disks of one start of the machine, and the table can be the same on two disks. So the identity is also one of this process.</summary>
    private static readonly Guid s_process = Guid.NewGuid();

    /// <summary>Gets a text that no other disk has, see <see cref="DiskInfo.Id"/>.</summary>
    internal string Id { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{s_process}|{Path}|{Model}|{Facts.Number}|{Facts.Sequence}|{Facts.Bytes}|{Content}|{Table}"))), 0, 8);

    internal DiskInfo ToInfo() => new(Path, Model, Facts.Bytes, Facts.IsReadOnly, IsBootDisk, Content) { Id = Id, HasSystemPartitions = HasSystemPartitions, Serial = Serial };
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
                using OpenedDevice opened = machine.OpenToRead(path);
                DeviceFacts facts = opened.Facts;
                if (facts.Bytes == 0 || facts.StartSector > 0) continue; // A reader without a card, or a partition whose disk is not in the list yet.
                Dictionary<string, DeviceFacts> partitions = ReadPartitions(parts[device.Path], machine, onFailure);
                bool isBootDisk = system.Number is { } number && (facts.Number == number || partitions.Values.Any(partition => partition.Number == number));
                (string content, Guid? table, bool hasSystemPartitions) = ReadContent(opened);
                disks.Add(new Disk(path, Clean(device.Name), facts, partitions, isBootDisk, content, table, hasSystemPartitions) { Serial = device.Serial });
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

    private static Dictionary<string, DeviceFacts> ReadPartitions(IEnumerable<DeviceEntry> devices, IDiskMachine machine, Action<string> onFailure)
    {
        var partitions = new Dictionary<string, DeviceFacts>();
        foreach (DeviceEntry device in devices)
        {
            if (device.File is null) continue;
            string path = $"/dev/{device.File}";
            try
            {
                using OpenedDevice opened = machine.OpenToRead(path);
                partitions[path] = opened.Facts;
            }
            catch (IOException exception)
            {
                onFailure($"The partition {path} is left out: {exception.Message}");
            }
        }
        return partitions;
    }

    private static (string Content, Guid? Table, bool HasSystemPartitions) ReadContent(OpenedDevice disk)
    {
        try
        {
            GptInspectionResult table = disk.ReadTable();
            string content = table.Kind switch
            {
                DiskPartitionTableKind.Blank => DiskContent.Blank,
                DiskPartitionTableKind.Gpt when !table.PrimaryHeaderValid || !table.BackupHeaderValid => DiskContent.Damaged,
                DiskPartitionTableKind.Gpt when table.HasMelodyLayout || table.HasStandaloneMelodyOsLayout => DiskContent.Melody,
                _ => DiskContent.Other,
            };
            return (content, table.DiskGuid, content == DiskContent.Melody && table.HasStandaloneMelodyOsLayout);
        }
        catch (IOException)
        {
            return (DiskContent.Damaged, null, false);
        }
    }

    private static string GetParent(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    private static string Clean(string? model) => string.Concat((model ?? "").Where(static c => c is >= ' ' and <= '~').Take(MaxModelLength)).Trim();
}
