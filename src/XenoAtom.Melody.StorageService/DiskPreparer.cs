// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService;

/// <summary>The disk must stay as it is. Nothing was written to it.</summary>
/// <param name="message">Why, for the person who asked for it.</param>
/// <param name="hasData">Whether data was found that <see cref="DiskList"/> does not see.</param>
internal sealed class DiskProtectedException(string message, bool hasData = false) : Exception(message)
{
    internal bool HasData { get; } = hasData;
}

/// <summary>A step failed after the first byte was written.</summary>
internal sealed class PreparationFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Partitions and formats a disk for Melody. This is the only code that can erase one.</summary>
/// <remarks>
/// <para>The rules, and in doubt the disk stays as it is:</para>
/// <list type="number">
/// <item>A disk that is not blank is only erased with <see cref="PrepareOptions.EraseExisting"/>. Also with it, a disk with a system of Melody stays as it is.</item>
/// <item>Blank means that every byte is zero. So the whole disk is read once, while nobody else can use it.</item>
/// <item>The disk that Melody runs from is never partitioned. When its data partition is blank, only that one is formatted.</item>
/// <item>A damaged partition table, or a file system that cannot be mounted, is never a reason to format.</item>
/// </list>
/// <para>
/// The partition table is written first, then a file system on each partition that is still blank. So a preparation that was interrupted between two steps goes on the next time, when the rest of the
/// disk is still blank too. One that was interrupted in the middle of a file system leaves a partition with data, which rule 1 protects like all other data.
/// </para>
/// <para>
/// A disk for a system (<see cref="PrepareOptions.WithSystem"/>) is only another shape of the table. Its partitions have other names until everything is there, because rule 1 protects the final ones for
/// ever: an interrupted preparation leaves a disk with other data, which a person can erase again.
/// </para>
/// <para>The disk stays open from the first check to the end. So its name cannot become the one of another disk meanwhile, also when it is pulled out.</para>
/// </remarks>
internal sealed class DiskPreparer(IDiskMachine machine)
{
    private const int ChunkSize = 1024 * 1024;
    private const long MiB = 1024 * 1024;
    private const ulong ReadOnlyAttribute = 1UL << 60;
    private const string BootLabel = "MELODYEFI", UnfinishedPrefix = "New ";

    /// <summary>What the partitions of a disk for a system have at least. The data partition gets the files of an image twice, before the other copy of the system is written.</summary>
    private const long MinimumSystemBootBytes = 256 * MiB, MinimumSystemCopyBytes = 1024 * MiB, MinimumSystemDataBytes = 1024 * MiB;

    private static readonly GptLayoutOptions s_layout = new();
    private static readonly long s_minimumBytes = s_layout.EspSizeBytes + GptLayoutOptions.MinimumDataSizeBytes + 2 * MiB; // The table needs one aligned MiB at each end.

    /// <summary>Prepares a disk. It blocks the thread while it reads and writes.</summary>
    /// <param name="disks">The disks of this moment.</param>
    /// <param name="disk">One of them.</param>
    /// <param name="options">Whether its data can be lost, and which partitions it gets.</param>
    /// <param name="report">Gets the progress, except <see cref="PrepareSteps.Done"/>.</param>
    /// <param name="cancellationToken">Stops while the disk is read, and later before the next step.</param>
    /// <exception cref="DiskProtectedException">A rule protects the disk.</exception>
    /// <exception cref="PreparationFailedException">A step failed.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    internal async Task PrepareAsync(DiskList disks, Disk disk, PrepareOptions options, Action<PrepareProgress> report, CancellationToken cancellationToken)
    {
        if (options.Id is { } id && id != disk.Id) throw Protect(disk, "it is not the disk anymore that was chosen, or somebody has changed its partitions since");
        if (options.WithSystem && disk.IsBootDisk) throw Protect(disk, "Melody runs from it");
        if (disk.Facts.IsReadOnly) throw Protect(disk, "nothing can be written to it");
        if (disk.Facts.StartSector != 0) throw Protect(disk, "the kernel does not tell whether it is a whole disk");
        if (disk.Facts.SectorSize != GptDiskFormatter.SectorSize) throw Protect(disk, $"it has sectors of {disk.Facts.SectorSize} bytes, and Melody can only use those of {GptDiskFormatter.SectorSize}");

        using OpenedDevice opened = Check(disk, () => machine.OpenToRead(disk.Path));
        if (opened.Facts != disk.Facts) throw Protect(disk, "it is not the disk anymore that was in the list");
        if (!disk.IsBootDisk && !disks.IsBootDiskKnown) throw Protect(disk, "it is not certain from which disk Melody runs, and it could be this one");
        SystemTable? system = null;
        FileSystemToCreate[] fileSystems = Check(disk, () => disk.IsBootDisk ? [CheckBootDisk(disk, opened, report, cancellationToken)] : Partition(disks, disk, options, report, out system, cancellationToken));

        for (int i = 0; i < fileSystems.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report(new PrepareProgress(PrepareSteps.Formatting, 100 * i / fileSystems.Length));
            await CreateAsync(disk, fileSystems[i]);
        }
        if (system is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NamePartitions(disk, system);
        }
        report(new PrepareProgress(PrepareSteps.Formatting, 100));
    }

    /// <summary>Runs a check. When the disk cannot be opened or read, it stays as it is.</summary>
    private static T Check<T>(Disk disk, Func<T> check)
    {
        try
        {
            return check();
        }
        catch (DiskInUseException)
        {
            throw Protect(disk, "it is in use");
        }
        catch (IOException exception)
        {
            throw Protect(disk, $"it cannot be read completely: {exception.Message}");
        }
    }

    /// <summary>A partition whose bytes are all zero, or that was just created with <see cref="PrepareOptions.EraseExisting"/>.</summary>
    /// <param name="Table">The number in the partition table of the disk, which no other disk has.</param>
    /// <param name="Device">The disk, or the partition itself when the disk is in use.</param>
    /// <param name="Offset">Where the partition begins on the device.</param>
    /// <param name="Bytes">Its size.</param>
    /// <param name="IsData">Whether it is the data partition, and not the one of the boot loader.</param>
    private sealed record FileSystemToCreate(Guid Table, string Device, long Offset, long Bytes, bool IsData);

    /// <summary>The table of a disk for a system, with the final names of its partitions.</summary>
    /// <param name="Id">The number of the table on the disk, which has other names until the file systems are there.</param>
    /// <param name="Partitions">The partitions.</param>
    private sealed record SystemTable(Guid Id, GptPartitionRecord[] Partitions);

    /// <summary>Rule 3.</summary>
    private FileSystemToCreate CheckBootDisk(Disk disk, OpenedDevice opened, Action<PrepareProgress> report, CancellationToken cancellationToken)
    {
        GptInspectionResult table = opened.ReadTable();
        if (!table.HasMelodyLayout || !table.BackupHeaderValid || table.MelodyDataPartition is not { } data) throw Protect(disk, "Melody runs from it, and it has no data partition that could be formatted");

        // The kernel read the table when it found the disk. Without this check, the device file could be another part of the disk than the table says now.
        string path = BlockDeviceDiscovery.GetPartitionDevicePath(disk.Path, data.PartitionNumber);
        if (!disk.Partitions.TryGetValue(path, out DeviceFacts? facts) || facts.StartSector != (long)data.FirstLba || facts.Bytes != (long)data.SizeBytes)
            throw Protect(disk, $"Melody runs from it, and the kernel does not know its data partition {path} as its table describes it");
        if (facts.IsReadOnly || (data.Attributes & ReadOnlyAttribute) != 0) throw Protect(disk, "Melody runs from it, and nothing can be written to its data partition");
        if (facts.Bytes < GptLayoutOptions.MinimumDataSizeBytes) throw Protect(disk, "Melody runs from it, and its data partition is too small");

        using (OpenedDevice partition = OpenAlone(disk, path, facts))
        {
            var check = new BlankCheck(partition.Stream, facts.Bytes, report, cancellationToken);
            if (!check.IsBlank(0, facts.Bytes)) throw Protect(disk, "Melody runs from it, and its data partition has data", hasData: true);
        }
        return new FileSystemToCreate(table.DiskGuid!.Value, path, 0, facts.Bytes, IsData: true);
    }

    /// <summary>Checks a disk that Melody does not run from, and writes its partition table if it has none.</summary>
    /// <returns>The partitions that need a file system.</returns>
    private FileSystemToCreate[] Partition(DiskList disks, Disk disk, PrepareOptions options, Action<PrepareProgress> report, out SystemTable? system, CancellationToken cancellationToken)
    {
        bool eraseExisting = options.EraseExisting;
        system = null;
        using OpenedDevice alone = OpenAlone(disk, disk.Path, disk.Facts);
        Stream stream = alone.Stream;
        GptInspectionResult table = alone.ReadTable();
        if (table.Kind == DiskPartitionTableKind.Gpt)
        {
            // Rule 4, and the disk from which another Melody starts. EraseExisting does not change them.
            if (!table.PrimaryHeaderValid || !table.BackupHeaderValid) throw Protect(disk, "its partition table is damaged, so nobody knows what is on it");
            if (table.Partitions.Any(static partition => partition.Name.StartsWith("MelodyOS", StringComparison.Ordinal))) throw Protect(disk, "a system of Melody is on it");

            // With two cables or two controllers, one disk has two names. The kernel does not know it, so it opens one alone while the other is mounted.
            if (disks.Disks.FirstOrDefault(other => other.Path != disk.Path && other.Table == table.DiskGuid) is { } same) throw Protect(disk, $"it has the same partition table as {same.Path}, so both can be one disk");
        }

        if (!options.WithSystem && !eraseExisting && table.HasMelodyLayout) return FindBlankPartitions(disk, stream, table, report, cancellationToken);
        (long bootBytes, long copyBytes) = options.WithSystem ? GetSystemSizes(disks) : default;
        long minimumBytes = options.WithSystem ? bootBytes + (2 * copyBytes) + MinimumSystemDataBytes + (2 * MiB) : s_minimumBytes;
        if (disk.Facts.Bytes < minimumBytes) throw Protect(disk, $"it has {disk.Facts.Bytes / MiB} MiB, and Melody needs {minimumBytes / MiB}");
        if (!eraseExisting && (table.Kind != DiskPartitionTableKind.Blank || !new BlankCheck(stream, disk.Facts.Bytes, report, cancellationToken).IsBlank(0, disk.Facts.Bytes)))
            throw Protect(disk, "it has data", hasData: true);

        cancellationToken.ThrowIfCancellationRequested();
        report(new PrepareProgress(PrepareSteps.Partitioning, 0));
        Guid id;
        GptPartitionRecord boot, data;
        try
        {
            if (options.WithSystem)
            {
                system = new SystemTable(id = Guid.NewGuid(), GptDiskFormatter.CreateSystemPartitions(disk.Facts.Bytes, bootBytes, copyBytes, RuntimeInformation.ProcessArchitecture)!);
                (boot, data) = (system.Partitions[0], system.Partitions[^1]);
                GptDiskFormatter.WriteTable(stream, disk.Facts.Bytes, id, [.. system.Partitions.Select(static partition => partition with { Name = UnfinishedPrefix + partition.Name })], areNew: true);
            }
            else
            {
                GptPartitionLayout layout = GptDiskFormatter.Format(stream, disk.Facts.Bytes, s_layout);
                (id, boot, data) = (layout.DiskGuid, layout.EspPartition, layout.DataPartition);
            }
        }
        catch (IOException exception)
        {
            throw new PreparationFailedException($"The partition table of {disk.Path} cannot be written: {exception.Message}", exception);
        }
        report(new PrepareProgress(PrepareSteps.Partitioning, 100));
        return [Locate(disk, id, boot, isData: false), Locate(disk, id, data, isData: true)];
    }

    /// <summary>
    /// Finds out how large the partitions for a system are. The running one goes on the disk, and later ones can be larger: each copy has room for twice its image, and the boot partition is not smaller
    /// than that of the running system, where the builder has left room for a third kernel.
    /// </summary>
    private (long Boot, long Copy) GetSystemSizes(DiskList disks)
    {
        long boot = MinimumSystemBootBytes, copy = MinimumSystemCopyBytes;
        if (Array.Find(disks.Disks, static disk => disk.IsBootDisk) is { } running)
        {
            if (running.HasSystemPartitions && running.Partitions.TryGetValue(BlockDeviceDiscovery.GetPartitionDevicePath(running.Path, 1), out DeviceFacts? facts)) boot = Math.Max(boot, facts.Bytes);
            DeviceNumber? system = machine.GetSystemDevice().Number;
            string path = running.Partitions.FirstOrDefault(partition => partition.Value.Number == system).Key ?? running.Path;
            using OpenedDevice image = machine.OpenToRead(path);
            copy = Math.Max(copy, 2 * GetImageBytes(image));
        }
        return (boot, copy);
    }

    /// <summary>Reads the size of the read-only image that a device begins with, from the superblock of EROFS. A device with something else is as large as it is.</summary>
    private static long GetImageBytes(OpenedDevice device)
    {
        const int Offset = 1024, BlockBitsOffset = 12, BlocksOffset = 36;
        const uint Magic = 0xE0F5E1E2;
        var superblock = new byte[128];
        device.Stream.Seek(Offset, SeekOrigin.Begin);
        device.Stream.ReadExactly(superblock);
        long bytes = BinaryPrimitives.ReadUInt32LittleEndian(superblock) == Magic && superblock[BlockBitsOffset] is >= 9 and <= 16 and var bits
            ? (long)BinaryPrimitives.ReadUInt32LittleEndian(superblock.AsSpan(BlocksOffset)) << bits
            : device.Facts.Bytes;
        return Math.Min(bytes, device.Facts.Bytes);
    }

    /// <summary>Gives the partitions of a disk for a system their final names, after both file systems are there. Nothing else in the table changes.</summary>
    private void NamePartitions(Disk disk, SystemTable table)
    {
        try
        {
            using OpenedDevice alone = machine.OpenAlone(disk.Path);
            if (alone.Facts != disk.Facts || alone.ReadTable().DiskGuid != table.Id) throw new PreparationFailedException($"{disk.Path} is not the disk anymore that was checked.");
            GptDiskFormatter.WriteTable(alone.Stream, disk.Facts.Bytes, table.Id, table.Partitions, areNew: false);
            if (alone.ReadTable() is not { HasStandaloneMelodyOsLayout: true, BackupHeaderValid: true }) throw new PreparationFailedException($"The partition table of {disk.Path} was written, but it is not what the disk has now.");
        }
        catch (IOException exception)
        {
            throw new PreparationFailedException($"The partition table of {disk.Path} cannot be written: {exception.Message}", exception);
        }
    }

    /// <summary>Goes on with a disk that Melody has partitioned. An interruption came before it had both file systems. Nothing else may be on it.</summary>
    private static FileSystemToCreate[] FindBlankPartitions(Disk disk, Stream stream, GptInspectionResult table, Action<PrepareProgress> report, CancellationToken cancellationToken)
    {
        FileSystemToCreate boot = Locate(disk, table.DiskGuid!.Value, table.Partitions[0], isData: false), data = Locate(disk, table.DiskGuid.Value, table.MelodyDataPartition!, isData: true);

        // Another system can have written its own table to the first sector only. It does not know the GPT, which is then an old one.
        var first = new byte[GptDiskFormatter.SectorSize];
        stream.Seek(0, SeekOrigin.Begin);
        stream.ReadExactly(first);
        if (!first.AsSpan().SequenceEqual(ProtectiveMbr.Create((ulong)(disk.Facts.Bytes / GptDiskFormatter.SectorSize))) || table.Partitions.Any(static partition => partition.Attributes != 0) ||
            boot.Bytes < GptLayoutOptions.MinimumEspSizeBytes || data.Bytes < GptLayoutOptions.MinimumDataSizeBytes)
            throw Protect(disk, "its partitions have the names of Melody, but Melody has not created them like this");

        // What is between and behind the partitions has to be blank too.
        const long CopyBytes = (1 + GptDiskFormatter.PartitionArraySectors) * GptDiskFormatter.SectorSize, TableBytes = CopyBytes + GptDiskFormatter.SectorSize;
        long bootEnd = boot.Offset + boot.Bytes;
        var check = new BlankCheck(stream, disk.Facts.Bytes - TableBytes - CopyBytes, report, cancellationToken);
        if (!check.IsBlank(TableBytes, boot.Offset - TableBytes) || !check.IsBlank(bootEnd, disk.Facts.Bytes - CopyBytes - bootEnd)) throw Protect(disk, "it has the partitions of Melody, with data", hasData: true);
        if (check.IsBlank(boot.Offset, boot.Bytes)) return [boot, data];
        return HasFileSystem(stream, boot) ? [data] : throw Protect(disk, "its boot partition has data, but no complete file system", hasData: true);
    }

    private static FileSystemToCreate Locate(Disk disk, Guid table, GptPartitionRecord partition, bool isData) =>
        new(table, disk.Path, checked((long)partition.FirstLba * GptDiskFormatter.SectorSize), (long)partition.SizeBytes, isData);

    private OpenedDevice OpenAlone(Disk disk, string path, DeviceFacts expected)
    {
        OpenedDevice device = machine.OpenAlone(path);
        if (device.Facts == expected) return device;
        device.Dispose();
        throw Protect(disk, $"{path} is not the device anymore that was in the list");
    }

    /// <summary>
    /// Creates a file system through the offset of its partition, because the kernel does not know a new partition yet. The program opens the device for itself alone, and fails when a part of it is
    /// mounted. Only root could have written to it since the check.
    /// </summary>
    private async Task CreateAsync(Disk disk, FileSystemToCreate target)
    {
        try
        {
            using OpenedDevice now = machine.OpenToRead(disk.Path);
            if (now.Facts != disk.Facts || now.ReadTable().DiskGuid != target.Table) throw new PreparationFailedException($"{disk.Path} is not the disk anymore that was checked.");
        }
        catch (IOException exception)
        {
            throw new PreparationFailedException($"{disk.Path} cannot be read anymore: {exception.Message}", exception);
        }

        string kibibytes = (target.Bytes / 1024).ToString(CultureInfo.InvariantCulture);
        string? failure = target.IsData
            // Without nodiscard, it tells the disk to forget the old content first. That is of no use here, and with a wrong offset it would take the partition table with it.
            ? await machine.RunAsync("mke2fs", ["-t", "ext4", "-F", "-L", "MelodyData", "-q", "-E", string.Create(CultureInfo.InvariantCulture, $"offset={target.Offset},nodiscard"), target.Device, $"{kibibytes}k"])
            // One sector for each cluster. With more, there are fewer than the 65,525 clusters that FAT32 needs, and some firmware reads it as FAT16.
            : await machine.RunAsync("mkfs.fat", ["-F", "32", "-s", "1", "-n", BootLabel, "--offset", (target.Offset / GptDiskFormatter.SectorSize).ToString(CultureInfo.InvariantCulture), target.Device, kibibytes]);
        if (failure is not null) throw new PreparationFailedException($"{target.Device} cannot be formatted. {failure}");

        try
        {
            using OpenedDevice device = machine.OpenToRead(target.Device);
            if (!HasFileSystem(device.Stream, target)) throw new PreparationFailedException($"{target.Device} was formatted, but the file system is not where it should be.");
        }
        catch (IOException exception)
        {
            throw new PreparationFailedException($"{target.Device} was formatted, but cannot be read: {exception.Message}", exception);
        }
    }

    /// <summary>Looks for what the programs write. <c>mkfs.fat</c> writes the first sector, then both tables, and the folder with the label last, so all of them must be there.</summary>
    private static bool HasFileSystem(Stream stream, FileSystemToCreate target)
    {
        if (target.IsData) return BinaryPrimitives.ReadUInt16LittleEndian(Read(1024 + 0x38, 2)) == 0xEF53;
        byte[] boot = Read(0, GptDiskFormatter.SectorSize);
        if (!boot.AsSpan(0x52, 5).SequenceEqual("FAT32"u8)) return false;
        long tables = (long)BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(14)) * GptDiskFormatter.SectorSize, tableBytes = (long)BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(36)) * GptDiskFormatter.SectorSize;
        return IsTable(tables) && IsTable(tables + tableBytes) && Read(tables + (2 * tableBytes), 11).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(BootLabel.PadRight(11)));

        bool IsTable(long offset) => BinaryPrimitives.ReadUInt32LittleEndian(Read(offset, 4)) == 0x0FFFFFF8;

        byte[] Read(long offset, int count)
        {
            var bytes = new byte[count];
            stream.Seek(target.Offset + offset, SeekOrigin.Begin);
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    private static DiskProtectedException Protect(Disk disk, string reason, bool hasData = false) => new($"{disk.Path} stays as it is: {reason}.", hasData);

    /// <summary>Rule 2: reads parts of a device, and tells how much is done of all of them together.</summary>
    private sealed class BlankCheck(Stream stream, long totalBytes, Action<PrepareProgress> report, CancellationToken cancellationToken)
    {
        private long _done;
        private int _percent = -1;

        /// <summary>Reads a part completely, or until the first byte that is not zero.</summary>
        /// <exception cref="IOException">Not all of it can be read.</exception>
        internal bool IsBlank(long offset, long bytes)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
            try
            {
                stream.Seek(offset, SeekOrigin.Begin);
                for (long left = bytes; left > 0;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int percent = (int)(100 * (_done / 1024) / Math.Max(totalBytes / 1024, 1));
                    if (percent != _percent) report(new PrepareProgress(PrepareSteps.Checking, _percent = percent));

                    int read = stream.Read(buffer, 0, (int)Math.Min(left, ChunkSize));
                    if (read == 0) throw new EndOfStreamException($"it ends {left} bytes too early");
                    if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) return false;
                    left -= read;
                    _done += read;
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
