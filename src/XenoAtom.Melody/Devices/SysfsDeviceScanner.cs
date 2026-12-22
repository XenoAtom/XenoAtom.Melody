// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Reads the devices the kernel lists in sysfs. Devices come and go during a scan, so a directory that vanishes
/// is skipped and never ends the scan of the others.
/// </summary>
internal static class SysfsDeviceScanner
{
    private const int MaxScanDepth = 16;

    /// <summary>
    /// Scans every device of <paramref name="sysfsRoot"/> for its module aliases and its device node.
    /// </summary>
    public static void Scan(string sysfsRoot, List<string> modaliases, List<DeviceNodeInfo> deviceNodes)
    {
        // Fast flat scan of /sys/bus/*/devices/* — Linux exposes every hardware bus device with a MODALIAS
        // directly here (PCI, virtio, USB, HID, ACPI, platform, serio, SCSI, NVMe, PNP, etc.), avoiding
        // slow recursive traversal of thousands of attribute directories under /sys/devices.
        string busRoot = Path.Combine(sysfsRoot, "bus");
        foreach (string busDir in GetDirectories(busRoot))
        {
            foreach (string entryDir in GetDirectories(Path.Combine(busDir, "devices")))
            {
                ReadDevice(entryDir, sysfsRoot, Path.GetFileName(busDir), modaliases, deviceNodes);
            }
        }

        // Fast flat scan of /sys/class/*/* — Linux exposes every character/block/DRM/input/tty/virtio-ports
        // device node directly here.
        foreach (string subsystemDir in GetDirectories(Path.Combine(sysfsRoot, "class")))
        {
            ScanClass(Path.GetFileName(subsystemDir), sysfsRoot, modaliases, deviceNodes);
        }

        // Also scan /sys/block/* for block devices and their partition subdirectories (e.g. vda/vda1).
        foreach (string blockDir in GetDirectories(Path.Combine(sysfsRoot, "block")))
        {
            ReadDevice(blockDir, sysfsRoot, "block", modaliases, deviceNodes);
            foreach (string childDir in GetDirectories(blockDir))
            {
                if (File.Exists(Path.Combine(childDir, "partition")))
                {
                    ReadDevice(childDir, sysfsRoot, "block", modaliases, deviceNodes);
                }
            }
        }

        // Fallback to bounded recursive /sys/devices scan only when /sys/bus is absent (e.g. minimal/synthetic sysfs).
        if (!Directory.Exists(busRoot))
        {
            ScanDirectoryRecursive(Path.Combine(sysfsRoot, "devices"), sysfsRoot, depth: 0, modaliases, deviceNodes);
        }
    }

    /// <summary>
    /// Scans the devices of one class (<c>/sys/class/&lt;subsystem&gt;</c>).
    /// </summary>
    public static void ScanClass(string subsystem, string sysfsRoot, List<string> modaliases, List<DeviceNodeInfo> deviceNodes)
    {
        foreach (string entryDir in GetDirectories(Path.Combine(sysfsRoot, "class", subsystem)))
        {
            ReadDevice(entryDir, sysfsRoot, subsystem, modaliases, deviceNodes);
        }
    }

    private static void ScanDirectoryRecursive(
        string directory,
        string sysfsRoot,
        int depth,
        List<string> modaliases,
        List<DeviceNodeInfo> deviceNodes)
    {
        if (depth > MaxScanDepth)
        {
            return;
        }

        ReadDevice(directory, sysfsRoot, fallbackSubsystem: null, modaliases, deviceNodes);
        foreach (string child in GetDirectories(directory))
        {
            // Do NOT descend into symlinks under /sys/devices (e.g. subsystem, driver, firmware_node) to prevent loops!
            if (new DirectoryInfo(child).LinkTarget is null)
            {
                ScanDirectoryRecursive(child, sysfsRoot, depth + 1, modaliases, deviceNodes);
            }
        }
    }

    private static string[] GetDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads one device directory: adds its module aliases to <paramref name="modaliases"/>, and to
    /// <paramref name="deviceNodes"/> its node when it has one (<c>DEVNAME</c>). A device that vanishes meanwhile is skipped.
    /// </summary>
    public static void ReadDevice(
        string dirPath,
        string sysfsRoot,
        string? fallbackSubsystem,
        List<string> modaliases,
        List<DeviceNodeInfo> deviceNodes)
    {
        string? modalias = null;
        string modaliasFile = Path.Combine(dirPath, "modalias");
        if (File.Exists(modaliasFile))
        {
            try
            {
                string raw = File.ReadAllText(modaliasFile, Encoding.UTF8).Trim();
                if (raw.Length > 0)
                {
                    modalias = raw;
                    modaliases.Add(raw);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        string ueventFile = Path.Combine(dirPath, "uevent");
        if (!File.Exists(ueventFile))
        {
            return;
        }

        try
        {
            string? devName = null;
            string? subsystem = fallbackSubsystem;
            string? ueventModalias = null;
            int? major = null;
            int? minor = null;

            foreach (string line in File.ReadLines(ueventFile))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string k = line[..eq];
                string v = line[(eq + 1)..];
                switch (k)
                {
                    case "DEVNAME":
                        devName = v;
                        break;
                    case "SUBSYSTEM":
                        subsystem = v;
                        break;
                    case "MODALIAS":
                        ueventModalias = v;
                        break;
                    case "MAJOR":
                        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int maj))
                        {
                            major = maj;
                        }

                        break;
                    case "MINOR":
                        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int min))
                        {
                            minor = min;
                        }

                        break;
                }
            }

            if (!string.IsNullOrWhiteSpace(ueventModalias) && !string.Equals(ueventModalias, modalias, StringComparison.Ordinal))
            {
                modalias = ueventModalias;
                modaliases.Add(ueventModalias);
            }

            if (string.IsNullOrEmpty(subsystem))
            {
                string subLink = Path.Combine(dirPath, "subsystem");
                if (Directory.Exists(subLink))
                {
                    string? target = new DirectoryInfo(subLink).ResolveLinkTarget(returnFinalTarget: true)?.Name;
                    if (!string.IsNullOrEmpty(target))
                    {
                        subsystem = target;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(devName))
            {
                string resolved = new DirectoryInfo(dirPath).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dirPath;
                string relative = Path.GetRelativePath(Path.GetFullPath(sysfsRoot), resolved).Replace('\\', '/');
                if (!relative.StartsWith("../", StringComparison.Ordinal) && relative != "..")
                {
                    deviceNodes.Add(new DeviceNodeInfo(
                        "/" + relative,
                        subsystem ?? string.Empty,
                        devName,
                        major,
                        minor,
                        LastSeqNum: 0,
                        Modalias: modalias));
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
