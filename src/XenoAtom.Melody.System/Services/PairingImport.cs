// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Moves the pairing of the machine from the first partition of its disk, where the PC has written it, to <c>/melody</c>. Everybody who has the stick for a moment can read the first partition,
/// and Windows shows it.
/// </summary>
internal static class PairingImport
{
    private static readonly Logger Log = LogManager.GetLogger("pairing");

    /// <summary>Takes the pairing, if there is a new one. It never throws, because a machine without a pairing still has to start. The drivers of FAT are already loaded.</summary>
    /// <param name="espPartition">The partition that the boot loader was started from.</param>
    /// <param name="isStored">Whether <c>/melody</c> is on a disk.</param>
    internal static void Run(Guid espPartition, bool isStored)
    {
        try
        {
            if (SystemCopies.FindDisk(BlockDeviceDiscovery.EnumerateDisks(), espPartition) is not { } disk) return;
            using EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly: false);
            Run(esp, PairingFile.InstalledPath, isStored);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
        {
            Log.Error(exception, "The first partition of the disk cannot be read or written, so a new pairing on it is not used, or is still there.");
        }
    }

    /// <summary>Takes the pairing from a partition.</summary>
    /// <param name="esp">The partition.</param>
    /// <param name="installedPath">Where the machine keeps its pairing.</param>
    /// <param name="isStored">Whether the machine still has it after its next start. Otherwise the file on the partition stays.</param>
    internal static void Run(EspVolume esp, string installedPath, bool isStored)
    {
        PairingFile pairing;
        byte[]? content;
        try
        {
            content = esp.ReadFile(SystemDiskLayout.PairingFile, PairingFile.MaxLength);
            if (content is null) return;
            pairing = PairingFile.Parse(content);
        }
        catch (InvalidDataException exception)
        {
            // It stays, for a person who looks for the reason. The machine keeps the pairing that it has.
            Log.Error($"The pairing on the first partition of the disk cannot be used: {exception.Message} Make it again with 'melody usb'.");
            return;
        }

        // The power has failed before the file on the partition was deleted. The machine may have learned about more since then.
        bool isKnown = ReadInstalled(installedPath) is { } installed && installed.GetMachineKeyHash() == pairing.GetMachineKeyHash() && installed.PcKey == pairing.PcKey;
        if (!isKnown)
        {
            using var folder = new SecureDirectory(Path.GetDirectoryName(installedPath)!);
            folder.WriteAtomically(Path.GetFileName(installedPath), content, isPrivate: true);
        }

        if (isStored) esp.EraseFile(SystemDiskLayout.PairingFile);
        if (!isKnown) Log.Info($"This machine is '{pairing.Name}' now, and is paired with the PC that has made its stick or its disk.{(isStored ? "" : " The pairing stays on the first partition of the disk, because /melody is only in memory.")}");
    }

    private static PairingFile? ReadInstalled(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > PairingFile.MaxLength) return null;
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return PairingFile.Parse(content);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            return null; // The new one replaces it.
        }
    }
}
