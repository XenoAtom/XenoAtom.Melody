// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Detected partition-table or signature state of a block device or raw disk image.
/// </summary>
public enum DiskPartitionTableKind
{
    /// <summary>Leading sectors are all zero (uninitialized blank disk).</summary>
    Blank = 0,

    /// <summary>GUID Partition Table (GPT) detected: a header at LBA 1 or at the end of the disk, or a protective MBR. It can be damaged.</summary>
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
    public string EspPartitionName { get; set; } = SystemDiskLayout.EspPartitionName;

    /// <summary>Gets or sets the GPT partition name for Partition 2 (ext4 data). Defaults to <c>MelodyData</c>.</summary>
    public string DataPartitionName { get; set; } = SystemDiskLayout.DataPartitionName;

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
    /// Gets the partition with the read-only image of one copy of the system.
    /// </summary>
    /// <param name="copy">The letter of the copy, <c>A</c> or <c>B</c>.</param>
    /// <returns>The partition, or <see langword="null"/> when the disk has none for this copy.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public GptPartitionRecord? GetOsPartition(char copy)
    {
        var name = SystemDiskLayout.GetOsPartitionName(copy);
        return Kind == DiskPartitionTableKind.Gpt && PrimaryHeaderValid
            ? Partitions.FirstOrDefault(p =>
                string.Equals(p.Name, name, StringComparison.Ordinal) &&
                (p.TypeGuid == GptDiskFormatter.LinuxRootX64TypeGuid || p.TypeGuid == GptDiskFormatter.LinuxRootArm64TypeGuid))
            : null;
    }

    /// <summary>
    /// Gets the <c>MelodyData</c> persistent ext4 partition if present on this GPT disk.
    /// </summary>
    public GptPartitionRecord? MelodyDataPartition =>
        Kind == DiskPartitionTableKind.Gpt && PrimaryHeaderValid
            ? Partitions.FirstOrDefault(static p =>
                p.TypeGuid == GptDiskFormatter.LinuxFilesystemDataTypeGuid &&
                string.Equals(p.Name, SystemDiskLayout.DataPartitionName, StringComparison.Ordinal))
            : null;

    // On a stick, it is an ordinary partition for Windows.
    private bool HasMelodyEsp =>
        Kind == DiskPartitionTableKind.Gpt && PrimaryHeaderValid &&
        Partitions.Count >= 2 && Partitions[0] is { PartitionNumber: 1, Name: SystemDiskLayout.EspPartitionName } esp &&
        (esp.TypeGuid == GptDiskFormatter.EfiSystemPartitionTypeGuid || esp.TypeGuid == GptDiskFormatter.BasicDataTypeGuid);

    /// <summary>
    /// Whether Melody starts from this disk: it has the ESP, both copies of the system, and optionally <c>MelodyData</c>.
    /// </summary>
    public bool HasStandaloneMelodyOsLayout =>
        HasMelodyEsp && GetOsPartition('A') is { PartitionNumber: 2 } && GetOsPartition('B') is { PartitionNumber: 3 } &&
        (Partitions.Count == 3 || (Partitions.Count == 4 && MelodyDataPartition is { PartitionNumber: 4 }));

    /// <summary>
    /// Whether this disk has <c>MelodyData</c>: alone, for a system that QEMU starts directly, or beside the copies of the system.
    /// </summary>
    public bool HasMelodyLayout =>
        HasMelodyEsp &&
        (Partitions.Count == 2 && MelodyDataPartition is { PartitionNumber: 2 } ||
         Partitions.Count == 4 && HasStandaloneMelodyOsLayout);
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

    /// <summary>
    /// GPT type GUID of the partitions that Windows shows to a person (<c>EBD0A0A2-B9E5-4433-87C0-68B6B72699C7</c>). The first partition of a stick has it, because Windows hides an EFI system
    /// partition. The firmware starts a stick from each partition with FAT.
    /// </summary>
    public static readonly Guid BasicDataTypeGuid = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");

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

        if (diskSizeBytes <= 0 || diskSizeBytes % SectorSize != 0)
            throw new ArgumentOutOfRangeException(nameof(diskSizeBytes), "GPT requires a positive whole number of 512-byte sectors.");

        ulong totalSectors = (ulong)(diskSizeBytes / SectorSize);
        ulong lastLba = totalSectors > 0 ? totalSectors - 1UL : 0UL;
        if (totalSectors < AlignmentSectors * 4UL)
        {
            throw new ArgumentOutOfRangeException(nameof(diskSizeBytes), diskSizeBytes, "Disk is too small for a 1 MiB-aligned GPT layout.");
        }

        ulong lastUsableLba = lastLba - PartitionArraySectors - 1UL;
        ulong espFirstLba = AlignmentSectors; // 1 MiB
        ulong espSectors = AlignUp(((ulong)options.EspSizeBytes + SectorSize - 1) / SectorSize, AlignmentSectors);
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

        if (diskGuid == Guid.Empty || espGuid == Guid.Empty || dataGuid == Guid.Empty ||
            espGuid == dataGuid || diskGuid == espGuid || diskGuid == dataGuid)
            throw new ArgumentException("GPT disk and partition GUIDs must be nonempty and distinct.", nameof(options));

        static bool InvalidName(string name) => string.IsNullOrWhiteSpace(name) || name.Length > 35 ||
            name.Trim() != name || name.Any(c => char.IsControl(c) || char.IsSurrogate(c));
        if (InvalidName(options.EspPartitionName) || InvalidName(options.DataPartitionName) ||
            options.EspPartitionName.Equals(options.DataPartitionName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("GPT partition names must be distinct and contain 1-35 UCS-2 characters.", nameof(options));

        var espRecord = new GptPartitionRecord(1, EfiSystemPartitionTypeGuid, espGuid, espFirstLba, espLastLba, 0UL, options.EspPartitionName);
        var dataRecord = new GptPartitionRecord(2, LinuxFilesystemDataTypeGuid, dataGuid, dataFirstLba, dataLastLba, 0UL, options.DataPartitionName);

        WriteTable(diskStream, diskSizeBytes, diskGuid, [espRecord, dataRecord], areNew: true);
        return new GptPartitionLayout(diskSizeBytes, diskGuid, espRecord, dataRecord);
    }

    /// <summary>
    /// Places the four partitions of a disk that Melody starts from: the ESP, both copies of the system, and <c>MelodyData</c> with the rest of the disk.
    /// </summary>
    /// <param name="diskSizeBytes">The size of the disk in bytes.</param>
    /// <param name="espSizeBytes">The size of the ESP in bytes.</param>
    /// <param name="osSizeBytes">The size of each copy in bytes.</param>
    /// <param name="architecture">The architecture of the machine, which the type of the copies names.</param>
    /// <returns>The partitions, each with a new GUID, or <see langword="null"/> when nothing is left for <c>MelodyData</c>.</returns>
    internal static GptPartitionRecord[]? CreateSystemPartitions(long diskSizeBytes, long espSizeBytes, long osSizeBytes, Architecture architecture)
    {
        const ulong ReadOnly = 1UL << 60; // Of the Discoverable Partitions Specification.
        Guid osType = architecture == Architecture.Arm64 ? LinuxRootArm64TypeGuid : LinuxRootX64TypeGuid;
        ulong next = AlignmentSectors, end = AlignDown((ulong)(diskSizeBytes / SectorSize) - PartitionArraySectors - 1UL, AlignmentSectors);
        GptPartitionRecord esp = Place(1, EfiSystemPartitionTypeGuid, espSizeBytes, 0, SystemDiskLayout.EspPartitionName);
        GptPartitionRecord first = Place(2, osType, osSizeBytes, ReadOnly, SystemDiskLayout.GetOsPartitionName('A')), second = Place(3, osType, osSizeBytes, ReadOnly, SystemDiskLayout.GetOsPartitionName('B'));
        return next >= end ? null : [esp, first, second, new GptPartitionRecord(4, LinuxFilesystemDataTypeGuid, Guid.NewGuid(), next, end - 1UL, 0, SystemDiskLayout.DataPartitionName)];

        GptPartitionRecord Place(int number, Guid type, long bytes, ulong attributes, string name)
        {
            ulong start = next;
            next += AlignUp(((ulong)bytes + SectorSize - 1) / SectorSize, AlignmentSectors);
            return new GptPartitionRecord(number, type, Guid.NewGuid(), start, next - 1UL, attributes, name);
        }
    }

    /// <summary>Writes both copies of a table. The caller has checked that the partitions fit on the disk.</summary>
    /// <param name="diskStream">The disk.</param>
    /// <param name="diskSizeBytes">Its size in bytes.</param>
    /// <param name="diskGuid">The GUID of the disk.</param>
    /// <param name="partitions">The partitions.</param>
    /// <param name="areNew">Whether the start of each partition is wiped. Without it, only the table changes.</param>
    internal static void WriteTable(Stream diskStream, long diskSizeBytes, Guid diskGuid, ReadOnlySpan<GptPartitionRecord> partitions, bool areNew)
    {
        ulong totalSectors = (ulong)(diskSizeBytes / SectorSize), lastLba = totalSectors - 1UL;
        ulong firstUsableLba = 2UL + PartitionArraySectors, lastUsableLba = lastLba - PartitionArraySectors - 1UL;

        // 1. Build 16 KiB partition entry array (128 * 128 bytes)
        byte[] entryArray = new byte[PartitionEntryCount * PartitionEntrySize];
        foreach (GptPartitionRecord partition in partitions) WritePartitionEntry(entryArray.AsSpan((partition.PartitionNumber - 1) * PartitionEntrySize, PartitionEntrySize), partition);
        uint entryArrayCrc = ComputeCrc32(entryArray);

        // 2. Build Protective MBR (LBA 0)
        byte[] mbr = ProtectiveMbr.Create(totalSectors);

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

        // 5. Wipe the first 8 KiB of new partitions so no stale filesystem superblocks linger.
        if (areNew)
        {
            byte[] zeroChunk = new byte[8192];
            foreach (GptPartitionRecord partition in partitions)
            {
                diskStream.Seek((long)(partition.FirstLba * SectorSize), SeekOrigin.Begin);
                diskStream.Write(zeroChunk);
            }
        }

        // 6. Write Backup partition array + Backup GPT header at end of disk
        diskStream.Seek((long)(backupEntriesLba * SectorSize), SeekOrigin.Begin);
        diskStream.Write(entryArray);
        diskStream.Write(backupHeader);
        diskStream.Flush();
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

        if (diskSizeBytes < 2 * SectorSize || diskSizeBytes % SectorSize != 0)
        {
            return new GptInspectionResult(DiskPartitionTableKind.RawData, null, [], false, false);
        }

        int probeLen = (int)Math.Min(diskSizeBytes, 34L * SectorSize);
        byte[] lead = new byte[probeLen];
        diskStream.Seek(0, SeekOrigin.Begin);
        int read = ReadExactlyUpTo(diskStream, lead);
        if (read != probeLen)
        {
            return new GptInspectionResult(DiskPartitionTableKind.RawData, null, [], false, false);
        }

        ReadOnlySpan<byte> leadSpan = lead.AsSpan(0, read);

        // A surviving backup must not make a damaged primary look like an empty disk.
        ulong lastLba = (ulong)(diskSizeBytes / SectorSize - 1);
        Span<byte> endBackup = stackalloc byte[SectorSize];
        diskStream.Seek(diskSizeBytes - SectorSize, SeekOrigin.Begin);
        bool hasEndBackup = ReadExactlyUpTo(diskStream, endBackup) == SectorSize && endBackup[..8].SequenceEqual(GptSignature);
        var primary = leadSpan.Slice(SectorSize, SectorSize);
        if (primary[..8].SequenceEqual(GptSignature) || hasEndBackup)
        {
            // When a raw GPT image is flashed onto a larger physical USB drive, Primary.AlternateLBA
            // points to the image's backup header (< lastLba) rather than the end of the medium.
            bool primaryValid = TryReadGptArray(diskStream, primary, 1, lastLba, exactAlternateLba: null, out byte[] entries);
            bool backupValid;
            if (primaryValid)
            {
                ulong primaryAltLba = BinaryPrimitives.ReadUInt64LittleEndian(primary[32..]);
                Span<byte> altBackup = stackalloc byte[SectorSize];
                bool hasAltBackup;
                if (primaryAltLba == lastLba)
                {
                    endBackup.CopyTo(altBackup);
                    hasAltBackup = hasEndBackup;
                }
                else
                {
                    diskStream.Seek((long)primaryAltLba * SectorSize, SeekOrigin.Begin);
                    hasAltBackup = ReadExactlyUpTo(diskStream, altBackup) == SectorSize &&
                                   altBackup[..8].SequenceEqual(GptSignature);
                }

                backupValid = hasAltBackup &&
                    TryReadGptArray(diskStream, altBackup, primaryAltLba, lastLba, exactAlternateLba: 1, out byte[] backupEntries) &&
                    primary[40..72].SequenceEqual(altBackup[40..72]) &&
                    primary[80..92].SequenceEqual(altBackup[80..92]) &&
                    entries.AsSpan().SequenceEqual(backupEntries);
            }
            else
            {
                backupValid = hasEndBackup &&
                    TryReadGptArray(diskStream, endBackup, lastLba, lastLba, exactAlternateLba: 1, out _);
            }
            var partitions = new List<GptPartitionRecord>();
            if (primaryValid)
            {
                ulong firstUsable = BinaryPrimitives.ReadUInt64LittleEndian(primary[40..]);
                ulong lastUsable = BinaryPrimitives.ReadUInt64LittleEndian(primary[48..]);
                int entrySize = BinaryPrimitives.ReadInt32LittleEndian(primary[84..]);
                var ids = new HashSet<Guid>();
                for (int offset = 0; offset < entries.Length; offset += entrySize)
                {
                    ReadOnlySpan<byte> entry = entries.AsSpan(offset, PartitionEntrySize);
                    var type = new Guid(entry[..16]);
                    if (type == Guid.Empty) continue;

                    var id = new Guid(entry[16..32]);
                    ulong first = BinaryPrimitives.ReadUInt64LittleEndian(entry[32..]);
                    ulong last = BinaryPrimitives.ReadUInt64LittleEndian(entry[40..]);
                    if (id == Guid.Empty || !ids.Add(id) || first < firstUsable || last > lastUsable || first > last ||
                        partitions.Any(p => first <= p.LastLba && last >= p.FirstLba))
                    {
                        primaryValid = false;
                        partitions.Clear();
                        break;
                    }

                    partitions.Add(new GptPartitionRecord(offset / entrySize + 1, type, id, first, last,
                        BinaryPrimitives.ReadUInt64LittleEndian(entry[48..]), ReadUtf16LeName(entry[56..128])));
                }
            }

            return new GptInspectionResult(DiskPartitionTableKind.Gpt,
                primaryValid ? new Guid(primary[56..72]) : null, partitions, primaryValid, backupValid);
        }

        // Check MBR boot signature (0x55 0xAA) at byte 510..511
        if (read >= SectorSize && leadSpan[510] == 0x55 && leadSpan[511] == 0xAA)
        {
            // A protective MBR says that a GPT was here. Both of its headers are damaged, or the copy is not at the end of the disk.
            bool isProtective = leadSpan[446 + 4] == 0xEE || leadSpan[462 + 4] == 0xEE || leadSpan[478 + 4] == 0xEE || leadSpan[494 + 4] == 0xEE;
            return new GptInspectionResult(isProtective ? DiskPartitionTableKind.Gpt : DiskPartitionTableKind.Mbr, null, [], false, false);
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

    private static bool TryReadGptArray(
        Stream stream,
        ReadOnlySpan<byte> header,
        ulong currentLba,
        ulong maxLba,
        ulong? exactAlternateLba,
        out byte[] entries)
    {
        entries = [];
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        if (!header[..8].SequenceEqual(GptSignature) || size is < 92 or > SectorSize ||
            BinaryPrimitives.ReadUInt64LittleEndian(header[24..]) != currentLba ||
            new Guid(header[56..72]) == Guid.Empty)
        {
            return false;
        }

        ulong headerAlternateLba = BinaryPrimitives.ReadUInt64LittleEndian(header[32..]);
        if (exactAlternateLba is ulong expectedAlt)
        {
            if (headerAlternateLba != expectedAlt)
            {
                return false;
            }
        }
        else if (headerAlternateLba <= currentLba || headerAlternateLba > maxLba)
        {
            return false;
        }

        Span<byte> copy = stackalloc byte[(int)size];
        header[..copy.Length].CopyTo(copy);
        copy[16..20].Clear();
        if (ComputeCrc32(copy) != BinaryPrimitives.ReadUInt32LittleEndian(header[16..])) return false;

        int count = BinaryPrimitives.ReadInt32LittleEndian(header[80..]);
        int stride = BinaryPrimitives.ReadInt32LittleEndian(header[84..]);
        if (count is <= 0 or > 4096 || stride is not (128 or 256 or 512 or 1024)) return false;

        ulong arrayLba = BinaryPrimitives.ReadUInt64LittleEndian(header[72..]);
        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(header[40..]);
        ulong last = BinaryPrimitives.ReadUInt64LittleEndian(header[48..]);
        ulong arraySectors = (ulong)((count * stride + SectorSize - 1) / SectorSize);
        ulong end = Math.Max(currentLba, headerAlternateLba);
        // Validate sector ranges before converting an on-disk LBA into a byte offset.
        if (end > maxLba || first < 2 + arraySectors || first > last || last >= end || end - last <= arraySectors ||
            (currentLba == 1
                ? arrayLba < 2 || arrayLba > first - arraySectors
                : arrayLba <= last || arrayLba > end - arraySectors))
        {
            return false;
        }

        entries = new byte[count * stride];
        stream.Seek((long)arrayLba * SectorSize, SeekOrigin.Begin);
        return ReadExactlyUpTo(stream, entries) == entries.Length &&
               ComputeCrc32(entries) == BinaryPrimitives.ReadUInt32LittleEndian(header[88..]);
    }

    private static void WritePartitionEntry(Span<byte> entry, GptPartitionRecord record)
    {
        entry.Clear();
        record.TypeGuid.TryWriteBytes(entry[..16]);
        record.UniqueGuid.TryWriteBytes(entry.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32, 8), record.FirstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(40, 8), record.LastLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48, 8), record.Attributes);

        Encoding.Unicode.GetBytes(record.Name, entry.Slice(56, 72));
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
