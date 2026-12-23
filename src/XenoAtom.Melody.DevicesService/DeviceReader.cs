// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.DevicesService;

/// <summary>Reads what <c>/sys</c> says of a device.</summary>
internal static class DeviceReader
{
    /// <summary>A device can say what it wants, for example a USB stick.</summary>
    internal const int MaxNameLength = 128;

    /// <summary>The disks at NVMe and SATA have at most 20 characters.</summary>
    internal const int MaxSerialLength = 32;

    /// <summary>
    /// How far the hardware is from a device of a class: the disk <c>nvme0n1</c> belongs to the controller <c>nvme0</c>, and this one to a PCI device.
    /// </summary>
    private const int MaxLevels = 4;

    internal static DeviceEntry Read(DeviceNodeInfo device, string sysfsRoot)
    {
        // The folder of the device, then the one of the device behind it, and so on. A partition has none behind it.
        var folders = new List<string> { Path.Combine(sysfsRoot, device.DevPath.TrimStart('/')) };
        while (folders.Count < MaxLevels && Path.Combine(folders[^1], "device") is var next && Directory.Exists(next)) folders.Add(next);

        return new DeviceEntry(device.DevPath, device.Subsystem, ReadName(folders), ReadId(folders, device.Subsystem),
            First(folders, static folder => ReadLink(folder, "driver")), device.FullDevicePath is null ? null : device.DevName)
        {
            Serial = device.Subsystem == "block" ? ReadSerial(folders) : null,
        };
    }

    /// <summary>Reads the serial number of a disk. The kernel has no file for it in the folder of a partition.</summary>
    private static string? ReadSerial(List<string> folders)
    {
        // A disk at SATA or USB has it behind the four bytes at the begin of a page of SCSI.
        const string Page = "vpd_pg80";
        const int PageHeaderLength = 4;
        string? text = First([.. folders.Take(2)], static folder => ReadText(folder, "serial"));
        if (text is null && folders.Count > 1 && ReadText(folders[1], Page) is { Length: > PageHeaderLength } page) text = page[PageHeaderLength..];
        string serial = new([.. (text ?? "").Where(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(MaxSerialLength)]);
        return serial.Length == 0 ? null : serial;
    }

    private static string? ReadName(List<string> folders)
    {
        // The name of the hardware much further away is the one of another thing.
        foreach (string folder in folders.Take(2))
        {
            foreach (string file in (ReadOnlySpan<string>)["model", "product", "name"])
            {
                if (ReadText(folder, file) is not { } text) continue;
                string name = new([.. text.Where(static c => !char.IsControl(c))]);
                if (name.Length > MaxNameLength) name = name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
                if (name.Length > 0) return name;
            }
        }

        return null;
    }

    private static string? ReadId(List<string> folders, string subsystem)
    {
        for (int i = 0; i < folders.Count; i++)
        {
            string folder = folders[i];
            (string? vendor, string? product) = (ReadNumber(folder, "vendor"), ReadNumber(folder, "device")); // PCI, virtio
            if (vendor is null || product is null) (vendor, product) = (ReadNumber(folder, "idVendor"), ReadNumber(folder, "idProduct")); // USB
            if (vendor is null || product is null) (vendor, product) = (ReadNumber(folder, "id/vendor"), ReadNumber(folder, "id/product")); // Input
            if (vendor is not null && product is not null) return $"{(i == 0 ? subsystem : ReadLink(folder, "subsystem"))}:{vendor}:{product}";
        }

        return null;
    }

    private static T? First<T>(List<string> folders, Func<string, T?> read) where T : class
    {
        foreach (string folder in folders)
        {
            if (read(folder) is { } value) return value;
        }

        return null;
    }

    /// <summary>Reads a number such as <c>0x8086</c> or <c>046d</c>. The vendor of a SCSI disk is a name.</summary>
    private static string? ReadNumber(string folder, string file)
    {
        if (ReadText(folder, file) is not { } text) return null;
        ReadOnlySpan<char> digits = text.StartsWith("0x", StringComparison.Ordinal) ? text.AsSpan(2) : text;
        return digits.Length >= 4 && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint number) ? number.ToString("x4", CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Reads a file, or returns <see langword="null"/> when it is missing or empty. A device can go at any time.</summary>
    internal static string? ReadText(string folder, string file)
    {
        string path = Path.Combine(folder, file);
        try
        {
            return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } text ? text : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads the name of the folder behind a link.</summary>
    private static string? ReadLink(string folder, string link)
    {
        try
        {
            return new FileInfo(Path.Combine(folder, link)).LinkTarget is { } target ? Path.GetFileName(target) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
