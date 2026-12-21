// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Detected partition-table or signature state of a block device or raw disk image.
/// </summary>
public enum DiskPartitionTableKind
{
    /// <summary>Leading sectors are all zero (uninitialized blank disk).</summary>
    Blank = 0,

    /// <summary>Valid GUID Partition Table (GPT) header detected at LBA 1.</summary>
    Gpt = 1,

    /// <summary>Legacy MBR boot signature (<c>0x55AA</c>) detected without a GPT header.</summary>
    Mbr = 2,

    /// <summary>Non-zero data without a recognized GPT or MBR signature (for example a raw superblock).</summary>
    RawData = 3,
}

/// <summary>
/// Options for formatting a block device with Melody's standard 2-partition GPT layout
/// (Partition 1: FAT32 EFI System Partition, Partition 2: ext4 <c>MelodyData</c>).
/// </summary>
public sealed class GptLayoutOptions
{
    /// <summary>Minimum ESP size (36 MiB) required for standard FAT32 formatting.</summary>
    public const long MinimumEspSizeBytes = 36L * 1024 * 1024;

    /// <summary>Minimum ext4 data partition size (64 MiB).</summary>
    public const long MinimumDataSizeBytes = 64L * 1024 * 1024;

    /// <summary>Gets or sets the EFI System Partition size in bytes. Defaults to 64 MiB.</summary>
    public long EspSizeBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Gets or sets the GPT partition name for Partition 1 (ESP). Defaults to <c>MelodyEFI</c>.</summary>
    public string EspPartitionName { get; set; } = "MelodyEFI";

    /// <summary>Gets or sets the GPT partition name for Partition 2 (ext4 data). Defaults to <c>MelodyData</c>.</summary>
    public string DataPartitionName { get; set; } = "MelodyData";

    /// <summary>Gets or sets an optional deterministic disk GUID (random if null).</summary>
    public Guid? DiskGuid { get; set; }

    /// <summary>Gets or sets an optional deterministic ESP partition GUID (random if null).</summary>
    public Guid? EspPartitionGuid { get; set; }

    /// <summary>Gets or sets an optional deterministic data partition GUID (random if null).</summary>
    public Guid? DataPartitionGuid { get; set; }
}

/// <summary>
/// Describes a single GPT partition entry.
/// </summary>
public sealed record GptPartitionRecord(
    int PartitionNumber,
    Guid TypeGuid,
    Guid UniqueGuid,
    ulong FirstLba,
    ulong LastLba,
    ulong Attributes,
    string Name)
{
    /// <summary>Gets the partition size in bytes (assuming 512-byte sectors).</summary>
    public ulong SizeBytes => (LastLba - FirstLba + 1UL) * 512UL;
}

/// <summary>
/// Summary of a newly written Melody GPT layout.
/// </summary>
public sealed record GptPartitionLayout(
    long DiskSizeBytes,
    Guid DiskGuid,
    GptPartitionRecord EspPartition,
    GptPartitionRecord DataPartition);

/// <summary>
/// Result of inspecting the partition table on a block device or disk image.
/// </summary>
public sealed record GptInspectionResult(
    DiskPartitionTableKind Kind,
    Guid? DiskGuid,
    IReadOnlyList<GptPartitionRecord> Partitions,
    bool PrimaryHeaderValid,
    bool BackupHeaderValid)
{
    /// <summary>
    /// Gets the <c>MelodyOS</c> read-only EROFS partition if present on this GPT disk.
    /// </summary>
    public GptPartitionRecord? MelodyOsPartition =>
        Kind == DiskPartitionTableKind.Gpt && PrimaryHeaderValid
            ? Partitions.FirstOrDefault(static p =>
                string.Equals(p.Name, "MelodyOS", StringComparison.Ordinal) &&
                (p.TypeGuid == GptDiskFormatter.LinuxRootX64TypeGuid ||
                 p.TypeGuid == GptDiskFormatter.LinuxRootArm64TypeGuid ||
                 p.TypeGuid == GptDiskFormatter.LinuxFilesystemDataTypeGuid))
            : null;

    /// <summary>
    /// Gets the <c>MelodyData</c> persistent ext4 partition if present on this GPT disk.
    /// </summary>
    public GptPartitionRecord? MelodyDataPartition =>
        Kind == DiskPartitionTableKind.Gpt && PrimaryHeaderValid
            ? Partitions.FirstOrDefault(static p =>
                p.TypeGuid == GptDiskFormatter.LinuxFilesystemDataTypeGuid &&
                string.Equals(p.Name, "MelodyData", StringComparison.Ordinal))
            : null;

    /// <summary>
    /// Gets a value indicating whether the disk contains Melody's standalone <c>MelodyEFI</c> + <c>MelodyOS</c> GPT layout.
    /// </summary>
    public bool HasStandaloneMelodyOsLayout =>
        Kind == DiskPartitionTableKind.Gpt &&
        PrimaryHeaderValid &&
        Partitions.Any(static p => p.TypeGuid == GptDiskFormatter.EfiSystemPartitionTypeGuid && string.Equals(p.Name, "MelodyEFI", StringComparison.Ordinal)) &&
        MelodyOsPartition is not null;

    /// <summary>
    /// Gets a value indicating whether the disk contains Melody's standard <c>MelodyEFI</c> and <c>MelodyData</c> GPT partitions.
    /// </summary>
    public bool HasMelodyLayout =>
        Kind == DiskPartitionTableKind.Gpt &&
        PrimaryHeaderValid &&
        Partitions.Any(static p => p.TypeGuid == GptDiskFormatter.EfiSystemPartitionTypeGuid && string.Equals(p.Name, "MelodyEFI", StringComparison.Ordinal)) &&
        MelodyDataPartition is not null;
}

/// <summary>
/// Pure C# GUID Partition Table (GPT) formatter and inspector (UEFI 2.10 compliant, 512-byte LBAs,
/// 1 MiB partition alignment, Protective MBR, primary + backup headers and arrays with IEEE CRC32).
/// </summary>
public static class GptDiskFormatter
{
    /// <summary>GPT sector size in bytes.</summary>
    public const int SectorSize = 512;

    /// <summary>Number of partition entries in the standard GPT partition array.</summary>
    public const int PartitionEntryCount = 128;

    /// <summary>Size of a single GPT partition entry in bytes.</summary>
    public const int PartitionEntrySize = 128;

    /// <summary>Number of 512-byte sectors occupied by the 128-entry partition array (32 sectors = 16 KiB).</summary>
    public const int PartitionArraySectors = (PartitionEntryCount * PartitionEntrySize) / SectorSize;

    /// <summary>1 MiB partition alignment in 512-byte sectors (2048 sectors).</summary>
    public const ulong AlignmentSectors = 2048UL;

    /// <summary>Standard GPT EFI System Partition type GUID (<c>C12A7328-F81F-11D2-BA4B-00A0C93EC93B</c>).</summary>
    public static readonly Guid EfiSystemPartitionTypeGuid = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    /// <summary>Standard GPT Linux Filesystem Data type GUID (<c>0FC63DAF-8483-4772-8E79-3D69D8477DE4</c>).</summary>
    public static readonly Guid LinuxFilesystemDataTypeGuid = new("0FC63DAF-8483-4772-8E79-3D69D8477DE4");

    /// <summary>Discoverable Partitions Linux root (x86-64) type GUID (<c>4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709</c>).</summary>
    public static readonly Guid LinuxRootX64TypeGuid = new("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");

    /// <summary>Discoverable Partitions Linux root (ARM64) type GUID (<c>B921B045-1DF0-41C3-AF44-4C6F280D3FAE</c>).</summary>
    public static readonly Guid LinuxRootArm64TypeGuid = new("B921B045-1DF0-41C3-AF44-4C6F280D3FAE");

    private static readonly byte[] GptSignature = "EFI PART"u8.ToArray();
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>
    /// Writes a Protective MBR plus valid Primary and Backup GPT headers and partition arrays to
    /// <paramref name="diskStream"/> for Melody's 2-partition layout (ESP + <c>MelodyData</c>).
    /// </summary>
    /// <param name="diskStream">Seekable, writable block device or raw disk image stream.</param>
    /// <param name="diskSizeBytes">Total size of the disk in bytes.</param>
    /// <param name="options">Optional layout configuration.</param>
    /// <returns>The created <see cref="GptPartitionLayout"/>.</returns>
    public static GptPartitionLayout Format(Stream diskStream, long diskSizeBytes, GptLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(diskStream);
        if (!diskStream.CanSeek || !diskStream.CanWrite)
        {
            throw new ArgumentException("Disk stream must support seeking and writing.", nameof(diskStream));
        }

        options ??= new GptLayoutOptions();
        if (options.EspSizeBytes < GptLayoutOptions.MinimumEspSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"ESP size must be at least {GptLayoutOptions.MinimumEspSizeBytes / (1024 * 1024)} MiB for FAT32.");
        }

        ulong totalSectors = (ulong)(diskSizeBytes / SectorSize);
        ulong firstUsableLba = 2UL + PartitionArraySectors; // LBA 34
        ulong lastLba = totalSectors > 0 ? totalSectors - 1UL : 0UL;
        if (totalSectors < AlignmentSectors * 4UL)
        {
            throw new ArgumentOutOfRangeException(nameof(diskSizeBytes), diskSizeBytes, "Disk is too small for a 1 MiB-aligned GPT layout.");
        }

        ulong lastUsableLba = lastLba - PartitionArraySectors - 1UL;
        ulong espFirstLba = AlignmentSectors; // 1 MiB
        ulong espSectors = AlignUp((ulong)(options.EspSizeBytes / SectorSize), AlignmentSectors);
        ulong espLastLba = espFirstLba + espSectors - 1UL;

        ulong dataFirstLba = espLastLba + 1UL;
        ulong dataLastLba = AlignDown(lastUsableLba + 1UL, AlignmentSectors) - 1UL;
        if (dataLastLba <= dataFirstLba || (dataLastLba - dataFirstLba + 1UL) * SectorSize < (ulong)GptLayoutOptions.MinimumDataSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(diskSizeBytes),
                diskSizeBytes,
                $"Disk size ({diskSizeBytes / (1024 * 1024)} MiB) does not leave at least {GptLayoutOptions.MinimumDataSizeBytes / (1024 * 1024)} MiB for MelodyData after the ESP.");
        }

        Guid diskGuid = options.DiskGuid ?? Guid.NewGuid();
        Guid espGuid = options.EspPartitionGuid ?? Guid.NewGuid();
        Guid dataGuid = options.DataPartitionGuid ?? Guid.NewGuid();

        var espRecord = new GptPartitionRecord(1, EfiSystemPartitionTypeGuid, espGuid, espFirstLba, espLastLba, 0UL, options.EspPartitionName);
        var dataRecord = new GptPartitionRecord(2, LinuxFilesystemDataTypeGuid, dataGuid, dataFirstLba, dataLastLba, 0UL, options.DataPartitionName);

        // 1. Build 16 KiB partition entry array (128 * 128 bytes)
        byte[] entryArray = new byte[PartitionEntryCount * PartitionEntrySize];
        WritePartitionEntry(entryArray.AsSpan(0, PartitionEntrySize), espRecord);
        WritePartitionEntry(entryArray.AsSpan(PartitionEntrySize, PartitionEntrySize), dataRecord);
        uint entryArrayCrc = ComputeCrc32(entryArray);

        // 2. Build Protective MBR (LBA 0)
        byte[] mbr = BuildProtectiveMbr(totalSectors);

        // 3. Build Primary GPT header (LBA 1) and Backup GPT header (LastLba)
        byte[] primaryHeader = BuildGptHeader(
            currentLba: 1UL,
            backupLba: lastLba,
            firstUsableLba: firstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesLba: 2UL,
            partitionArrayCrc: entryArrayCrc);

        ulong backupEntriesLba = lastLba - PartitionArraySectors;
        byte[] backupHeader = BuildGptHeader(
            currentLba: lastLba,
            backupLba: 1UL,
            firstUsableLba: firstUsableLba,
            lastUsableLba: lastUsableLba,
            diskGuid: diskGuid,
            partitionEntriesLba: backupEntriesLba,
            partitionArrayCrc: entryArrayCrc);

        // 4. Write Protective MBR + Primary GPT header + Primary partition array
        diskStream.Seek(0, SeekOrigin.Begin);
        diskStream.Write(mbr);
        diskStream.Write(primaryHeader);
        diskStream.Write(entryArray);

        // 5. Wipe the first 8 KiB of both new partitions so no stale filesystem superblocks linger.
        byte[] zeroChunk = new byte[8192];
        diskStream.Seek((long)(espFirstLba * SectorSize), SeekOrigin.Begin);
        diskStream.Write(zeroChunk);
        diskStream.Seek((long)(dataFirstLba * SectorSize), SeekOrigin.Begin);
        diskStream.Write(zeroChunk);

        // 6. Write Backup partition array + Backup GPT header at end of disk
        diskStream.Seek((long)(backupEntriesLba * SectorSize), SeekOrigin.Begin);
        diskStream.Write(entryArray);
        diskStream.Write(backupHeader);
        diskStream.Flush();

        return new GptPartitionLayout(diskSizeBytes, diskGuid, espRecord, dataRecord);
    }

    /// <summary>
    /// Inspects <paramref name="diskStream"/> read-only to determine whether it is blank, GPT, MBR, or raw data,
    /// validating both primary and backup GPT CRC32 checksums when present.
    /// </summary>
    public static GptInspectionResult Inspect(Stream diskStream, long diskSizeBytes)
    {
        ArgumentNullException.ThrowIfNull(diskStream);
        if (!diskStream.CanSeek || !diskStream.CanRead)
        {
            throw new ArgumentException("Disk stream must support seeking and reading.", nameof(diskStream));
        }

        int probeLen = (int)Math.Min(diskSizeBytes, 34L * SectorSize);
        if (probeLen < SectorSize * 2)
        {
            return new GptInspectionResult(DiskPartitionTableKind.Blank, null, [], false, false);
        }

        byte[] lead = new byte[probeLen];
        diskStream.Seek(0, SeekOrigin.Begin);
        int read = ReadExactlyUpTo(diskStream, lead);
        ReadOnlySpan<byte> leadSpan = lead.AsSpan(0, read);

        // Check GPT signature at LBA 1
        if (read >= SectorSize * 2 && leadSpan.Slice(SectorSize, 8).SequenceEqual(GptSignature))
        {
            bool primaryValid = TryParseGptHeader(leadSpan.Slice(SectorSize, SectorSize), out ulong primaryArrayLba, out int entryCount, out int entrySize, out uint expectedArrayCrc, out Guid diskGuid);
            var partitions = new List<GptPartitionRecord>();

            if (primaryValid && entryCount > 0 && entryCount <= 4096 && entrySize >= 128 && entrySize <= 1024)
            {
                long arrayByteOffset = (long)(primaryArrayLba * SectorSize);
                int arrayByteLen = entryCount * entrySize;
                if (arrayByteOffset >= 0 && arrayByteOffset + arrayByteLen <= diskSizeBytes)
                {
                    byte[] arrayBuf = new byte[arrayByteLen];
                    diskStream.Seek(arrayByteOffset, SeekOrigin.Begin);
                    if (ReadExactlyUpTo(diskStream, arrayBuf) == arrayByteLen && ComputeCrc32(arrayBuf) == expectedArrayCrc)
                    {
                        for (int i = 0; i < entryCount; i++)
                        {
                            ReadOnlySpan<byte> entry = arrayBuf.AsSpan(i * entrySize, PartitionEntrySize);
                            var typeGuid = new Guid(entry[..16]);
                            if (typeGuid == Guid.Empty)
                            {
                                continue;
                            }

                            var uniqueGuid = new Guid(entry.Slice(16, 16));
                            ulong firstLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(32, 8));
                            ulong lastLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(40, 8));
                            ulong attrs = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(48, 8));
                            string name = ReadUtf16LeName(entry.Slice(56, 72));
                            partitions.Add(new GptPartitionRecord(i + 1, typeGuid, uniqueGuid, firstLba, lastLba, attrs, name));
                        }
                    }
                    else
                    {
                        primaryValid = false;
                    }
                }
                else
                {
                    primaryValid = false;
                }
            }

            bool backupValid = false;
            if (diskSizeBytes >= SectorSize * 34L)
            {
                byte[] tailSector = new byte[SectorSize];
                diskStream.Seek(diskSizeBytes - SectorSize, SeekOrigin.Begin);
                if (ReadExactlyUpTo(diskStream, tailSector) == SectorSize)
                {
                    backupValid = TryParseGptHeader(tailSector, out _, out _, out _, out _, out Guid backupDiskGuid) &&
                                  (!primaryValid || backupDiskGuid == diskGuid);
                }
            }

            return new GptInspectionResult(DiskPartitionTableKind.Gpt, primaryValid ? diskGuid : null, partitions, primaryValid, backupValid);
        }

        // Check MBR boot signature (0x55 0xAA) at byte 510..511
        if (read >= SectorSize && leadSpan[510] == 0x55 && leadSpan[511] == 0xAA)
        {
            return new GptInspectionResult(DiskPartitionTableKind.Mbr, null, [], false, false);
        }

        // Check if leading sectors are completely blank (all zeros)
        if (IsAllZero(leadSpan))
        {
            return new GptInspectionResult(DiskPartitionTableKind.Blank, null, [], false, false);
        }

        return new GptInspectionResult(DiskPartitionTableKind.RawData, null, [], false, false);
    }

    /// <summary>Returns <see langword="true"/> if every byte in <paramref name="span"/> is zero.</summary>
    public static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ data[i]) & 0xFF];
        }

        return ~crc;
    }

    private static byte[] BuildProtectiveMbr(ulong totalSectors)
    {
        byte[] mbr = new byte[SectorSize];
        // Partition entry 1 at offset 446: Protective GPT (type 0xEE)
        Span<byte> p1 = mbr.AsSpan(446, 16);
        p1[0] = 0x00; // non-bootable
        p1[1] = 0x00; // CHS start
        p1[2] = 0x02;
        p1[3] = 0x00;
        p1[4] = 0xEE; // GPT Protective
        p1[5] = 0xFF; // CHS end
        p1[6] = 0xFF;
        p1[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(p1.Slice(8, 4), 1u); // Starting LBA = 1
        uint clampedSize = totalSectors - 1UL > uint.MaxValue ? uint.MaxValue : (uint)(totalSectors - 1UL);
        BinaryPrimitives.WriteUInt32LittleEndian(p1.Slice(12, 4), clampedSize);
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        return mbr;
    }

    private static byte[] BuildGptHeader(
        ulong currentLba,
        ulong backupLba,
        ulong firstUsableLba,
        ulong lastUsableLba,
        Guid diskGuid,
        ulong partitionEntriesLba,
        uint partitionArrayCrc)
    {
        byte[] sector = new byte[SectorSize];
        Span<byte> header = sector.AsSpan(0, 92);
        GptSignature.CopyTo(header[..8]);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), 0x00010000u); // Revision 1.0
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), 92u);        // HeaderSize
        // Bytes 16..20: HeaderCRC32 (computed below)
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(24, 8), currentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(32, 8), backupLba);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(40, 8), firstUsableLba);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(48, 8), lastUsableLba);
        diskGuid.TryWriteBytes(header.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(72, 8), partitionEntriesLba);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80, 4), PartitionEntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(84, 4), PartitionEntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(88, 4), partitionArrayCrc);

        uint headerCrc = ComputeCrc32(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), headerCrc);
        return sector;
    }

    private static bool TryParseGptHeader(
        ReadOnlySpan<byte> sector,
        out ulong partitionEntriesLba,
        out int entryCount,
        out int entrySize,
        out uint partitionArrayCrc,
        out Guid diskGuid)
    {
        partitionEntriesLba = 0;
        entryCount = 0;
        entrySize = 0;
        partitionArrayCrc = 0;
        diskGuid = Guid.Empty;

        if (sector.Length < 92 || !sector[..8].SequenceEqual(GptSignature))
        {
            return false;
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(12, 4));
        if (headerSize < 92 || headerSize > (uint)sector.Length)
        {
            return false;
        }

        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(16, 4));
        Span<byte> copy = stackalloc byte[(int)headerSize];
        sector[..(int)headerSize].CopyTo(copy);
        copy.Slice(16, 4).Clear();
        if (ComputeCrc32(copy) != storedCrc)
        {
            return false;
        }

        diskGuid = new Guid(sector.Slice(56, 16));
        partitionEntriesLba = BinaryPrimitives.ReadUInt64LittleEndian(sector.Slice(72, 8));
        entryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(80, 4));
        entrySize = (int)BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(84, 4));
        partitionArrayCrc = BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(88, 4));
        return true;
    }

    private static void WritePartitionEntry(Span<byte> entry, GptPartitionRecord record)
    {
        entry.Clear();
        record.TypeGuid.TryWriteBytes(entry[..16]);
        record.UniqueGuid.TryWriteBytes(entry.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32, 8), record.FirstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(40, 8), record.LastLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48, 8), record.Attributes);

        if (!string.IsNullOrEmpty(record.Name))
        {
            int maxChars = Math.Min(record.Name.Length, 35); // 72 bytes UTF-16LE with NUL terminator
            Encoding.Unicode.GetBytes(record.Name.AsSpan(0, maxChars), entry.Slice(56, 72));
        }
    }

    private static string ReadUtf16LeName(ReadOnlySpan<byte> bytes)
    {
        int byteLen = bytes.Length;
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            if (bytes[i] == 0 && bytes[i + 1] == 0)
            {
                byteLen = i;
                break;
            }
        }

        return byteLen == 0 ? string.Empty : Encoding.Unicode.GetString(bytes[..byteLen]);
    }

    private static int ReadExactlyUpTo(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    private static ulong AlignUp(ulong value, ulong alignment) => ((value + alignment - 1UL) / alignment) * alignment;

    private static ulong AlignDown(ulong value, ulong alignment) => (value / alignment) * alignment;

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }
}
