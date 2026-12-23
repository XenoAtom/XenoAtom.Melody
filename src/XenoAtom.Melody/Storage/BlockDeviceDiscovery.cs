// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Metadata describing a discovered block storage device (whole disk) under <c>/sys/block</c>.
/// </summary>
public sealed record BlockDeviceInfo(
    string Name,
    string DevicePath,
    long SizeBytes,
    bool IsReadOnly,
    bool IsRemovable,
    string Model,
    string Vendor,
    GptInspectionResult Inspection,
    IReadOnlyList<string> Partitions,
    string Serial = "")
{
    /// <summary>Gets the disk size in mebibytes.</summary>
    public long SizeMiB => SizeBytes / (1024L * 1024L);

    /// <summary>
    /// Gets the device of the partition with the read-only image of one copy of the system.
    /// </summary>
    /// <param name="copy">The letter of the copy, <c>A</c> or <c>B</c>.</param>
    /// <returns>The path of the device, which can still be missing, or <see langword="null"/> when the disk has no such partition.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public string? GetOsDevicePath(char copy) => GetDevicePath(Inspection.GetOsPartition(copy));

    /// <summary>Gets the device of the partition <c>MelodyData</c>, or <see langword="null"/> when the disk has none.</summary>
    public string? DataDevicePath => GetDevicePath(Inspection.MelodyDataPartition);

    private string? GetDevicePath(GptPartitionRecord? partition) =>
        partition is null ? null : BlockDeviceDiscovery.GetPartitionDevicePath(DevicePath, partition.PartitionNumber);
}

/// <summary>
/// Discovers block storage devices via Linux <c>/sys/block</c> and computes Linux partition device paths.
/// </summary>
public static class BlockDeviceDiscovery
{
    /// <summary>
    /// Computes the Linux partition device node path for whole disk <paramref name="diskDevicePath"/> and
    /// 1-based <paramref name="partitionNumber"/> (handling both <c>/dev/vda</c> -&gt; <c>/dev/vda2</c> and
    /// <c>/dev/nvme0n1</c> -&gt; <c>/dev/nvme0n1p2</c>).
    /// </summary>
    public static string GetPartitionDevicePath(string diskDevicePath, int partitionNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diskDevicePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partitionNumber);

        string trimmed = diskDevicePath.TrimEnd('/');
        char last = trimmed[^1];
        bool needsPSeparator = char.IsAsciiDigit(last);
        return needsPSeparator
            ? $"{trimmed}p{partitionNumber.ToString(CultureInfo.InvariantCulture)}"
            : $"{trimmed}{partitionNumber.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Enumerates candidate whole-disk block devices from <paramref name="sysBlockRoot"/> (excluding virtual/loop/ram/optical devices).
    /// </summary>
    public static IReadOnlyList<BlockDeviceInfo> EnumerateDisks(
        string sysBlockRoot = "/sys/block",
        string devRoot = "/dev")
    {
        if (!Directory.Exists(sysBlockRoot))
        {
            return [];
        }

        var result = new List<BlockDeviceInfo>();
        foreach (string dir in Directory.EnumerateDirectories(sysBlockRoot).OrderBy(static d => d, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name) || IsExcludedBlockDevice(name))
            {
                continue;
            }

            long sectors = ReadSysInt64(Path.Combine(dir, "size"));
            if (sectors <= 0)
            {
                continue;
            }

            long sizeBytes = sectors * GptDiskFormatter.SectorSize;
            bool isReadOnly = ReadSysInt64(Path.Combine(dir, "ro")) != 0;
            bool isRemovable = ReadSysInt64(Path.Combine(dir, "removable")) != 0;
            string model = ReadSysText(Path.Combine(dir, "device", "model"));
            string vendor = ReadSysText(Path.Combine(dir, "device", "vendor"));
            string serial = ReadSysText(Path.Combine(dir, "serial"));
            if (string.IsNullOrEmpty(serial))
            {
                serial = ReadSysText(Path.Combine(dir, "device", "serial"));
            }
            string devicePath = $"{devRoot.TrimEnd('/')}/{name}";

            var partitions = new List<string>();
            foreach (string childDir in Directory.EnumerateDirectories(dir).OrderBy(static d => d, StringComparer.Ordinal))
            {
                string childName = Path.GetFileName(childDir);
                if (!string.IsNullOrEmpty(childName) &&
                    childName.StartsWith(name, StringComparison.Ordinal) &&
                    File.Exists(Path.Combine(childDir, "partition")))
                {
                    partitions.Add($"{devRoot.TrimEnd('/')}/{childName}");
                }
            }

            GptInspectionResult inspection = ProbeDiskInspection(devicePath, sizeBytes);
            result.Add(new BlockDeviceInfo(name, devicePath, sizeBytes, isReadOnly, isRemovable, model, vendor, inspection, partitions, serial));
        }

        return result;
    }

    /// <summary>
    /// Formats a concise human-readable disk inventory table for the serial recovery/installer console.
    /// </summary>
    public static string FormatDiskTable(IReadOnlyList<BlockDeviceInfo> disks)
    {
        if (disks.Count == 0)
        {
            return "No block storage devices detected under /sys/block.";
        }

        var sb = new StringBuilder();
        sb.AppendLine("Detected block storage devices:");
        foreach (BlockDeviceInfo disk in disks)
        {
            string state = disk.Inspection.Kind.ToString();
            if (disk.Inspection.Kind == DiskPartitionTableKind.Gpt &&
                (!disk.Inspection.PrimaryHeaderValid || !disk.Inspection.BackupHeaderValid))
            {
                state = "GPT (damaged)";
            }
            else if (disk.Inspection.HasStandaloneMelodyOsLayout || disk.Inspection.HasMelodyLayout)
            {
                string layout = disk.Inspection.HasStandaloneMelodyOsLayout ? "UEFI MelodyOS" : "Melody installed";
                string data = disk.DataDevicePath is { } part ? $"MelodyData={part}" : "stateless";
                state = $"GPT ({layout}, {data})";
            }

            string label = string.IsNullOrEmpty(disk.Model) ? disk.Vendor : $"{disk.Vendor} {disk.Model}".Trim();
            string flags = disk.IsReadOnly ? " [RO]" : string.Empty;
            sb.Append("  ")
              .Append(disk.DevicePath)
              .Append("  ")
              .Append(disk.SizeMiB)
              .Append(" MiB  status=")
              .Append(state)
              .Append(flags);
            if (!string.IsNullOrEmpty(label))
            {
                sb.Append("  (").Append(label).Append(')');
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    internal static bool IsExcludedBlockDevice(string name) =>
        name.StartsWith("loop", StringComparison.Ordinal) ||
        name.StartsWith("ram", StringComparison.Ordinal) ||
        name.StartsWith("zram", StringComparison.Ordinal) ||
        name.StartsWith("dm-", StringComparison.Ordinal) ||
        name.StartsWith("sr", StringComparison.Ordinal) ||
        name.StartsWith("fd", StringComparison.Ordinal) ||
        name.StartsWith("nbd", StringComparison.Ordinal);

    private static GptInspectionResult ProbeDiskInspection(string devicePath, long sizeBytes)
    {
        try
        {
            if (!File.Exists(devicePath))
            {
                return new GptInspectionResult(DiskPartitionTableKind.RawData, null, [], false, false);
            }

            using var stream = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return GptDiskFormatter.Inspect(stream, sizeBytes);
        }
        catch
        {
            return new GptInspectionResult(DiskPartitionTableKind.RawData, null, [], false, false);
        }
    }

    private static long ReadSysInt64(string path)
    {
        string text = ReadSysText(path);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : 0;
    }

    private static string ReadSysText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
