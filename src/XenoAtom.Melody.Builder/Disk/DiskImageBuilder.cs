// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Builder.Disk;

/// <summary>
/// Target CPU architecture for UEFI boot artifacts.
/// </summary>
public enum TargetArchitecture
{
    /// <summary>64-bit x86 (UEFI <c>BOOTX64.EFI</c>).</summary>
    X64,

    /// <summary>64-bit ARM / AArch64 (UEFI <c>BOOTAA64.EFI</c>).</summary>
    Arm64,
}

/// <summary>
/// Configuration for creating a bootable GPT/FAT32 UEFI raw disk image.
/// </summary>
public sealed class DiskImageBuildOptions
{
    /// <summary>
    /// Standard GPT EFI System Partition type GUID (<c>C12A7328-F81F-11D2-BA4B-00A0C93EC93B</c>).
    /// </summary>
    public static readonly Guid EfiSystemPartitionGuid = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    /// <summary>
    /// Standard GPT Linux Filesystem Data partition type GUID (<c>0FC63DAF-8483-4772-8E79-3D69D8477DE4</c>).
    /// </summary>
    public static readonly Guid LinuxFilesystemDataGuid = new("0FC63DAF-8483-4772-8E79-3D69D8477DE4");

    /// <summary>
    /// Discoverable Partitions Specification Linux root (x86-64) type GUID (<c>4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709</c>).
    /// </summary>
    public static readonly Guid LinuxRootX64Guid = new("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");

    /// <summary>
    /// Discoverable Partitions Specification Linux root (ARM64) type GUID (<c>B921B045-1DF0-41C3-AF44-4C6F280D3FAE</c>).
    /// </summary>
    public static readonly Guid LinuxRootArm64Guid = new("B921B045-1DF0-41C3-AF44-4C6F280D3FAE");

    /// <summary>
    /// Minimum ESP size (36 MiB) required to guarantee FAT32 formatting rather than FAT16.
    /// </summary>
    public const long MinimumEspSizeBytes = 36L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the target CPU architecture (controls <c>BOOTX64.EFI</c> vs <c>BOOTAA64.EFI</c>).
    /// </summary>
    public TargetArchitecture Architecture { get; set; } = TargetArchitecture.X64;

    /// <summary>
    /// Gets or sets the EFI System Partition size in bytes. Defaults to 256 MiB, which has room for the kernel and the initramfs of
    /// both copies of the system. Must be at least <see cref="MinimumEspSizeBytes"/> to ensure FAT32.
    /// </summary>
    public long EspSizeBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Gets or sets whether the disk is a stick, whose first partition Windows shows to a person: it has the type <see cref="GptDiskFormatter.BasicDataTypeGuid"/>.
    /// </summary>
    public bool IsStick { get; set; }

    /// <summary>
    /// Gets or sets whether only the user can read the file of the disk, because it has a private key. On Windows, the folder decides.
    /// </summary>
    public bool IsPrivate { get; set; }

    /// <summary>
    /// Gets or sets the FAT32 volume label for the ESP (up to 11 ASCII characters). Defaults to <c>MELODYEFI</c>.
    /// </summary>
    public string EspVolumeLabel { get; set; } = "MELODYEFI";

    /// <summary>
    /// Gets or sets the EFI bootloader binary bytes placed at <c>/EFI/BOOT/BOOTX64.EFI</c> (or <c>BOOTAA64.EFI</c>).
    /// </summary>
    public required byte[] EfiLoaderBytes { get; init; }

    /// <summary>
    /// Gets or sets optional Linux kernel image bytes placed in the folder of copy A, <c>/melody/a</c>.
    /// </summary>
    public byte[]? KernelBytes { get; set; }

    /// <summary>
    /// Gets or sets optional initramfs image bytes placed in the folder of copy A, <c>/melody/a</c>.
    /// </summary>
    public byte[]? InitramfsBytes { get; set; }

    /// <summary>
    /// Gets or sets the description of the image, written as <c>image.json</c> of copy A. An OS image needs it. Its kernel command line
    /// is also written into the settings of copy A for the loader (<c>/melody/a/boot.cfg</c>), which gets a default one without it.
    /// </summary>
    public SystemImageInfo? ImageInfo { get; set; }

    /// <summary>
    /// Gets or sets optional extra files to write into the FAT32 ESP, keyed by Unix-style absolute path (e.g. <c>/loader/loader.conf</c>).
    /// </summary>
    public Dictionary<string, byte[]> ExtraEspFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets optional read-only OS image stream (e.g. <c>melody-os.erofs</c>) placed into GPT Partition 2 (<c>MelodyOS-A</c>).
    /// </summary>
    public Stream? OsPartitionImageStream { get; set; }

    /// <summary>
    /// Gets or sets optional path to a read-only OS image file (e.g. <c>melody-os.erofs</c>) placed into GPT Partition 2 (<c>MelodyOS-A</c>).
    /// </summary>
    public string? OsPartitionImagePath { get; set; }

    /// <summary>
    /// Gets or sets the size of <c>MelodyOS-A</c> and of <c>MelodyOS-B</c>. Defaults to 1 GiB. A larger OS image makes both larger.
    /// </summary>
    public long OsPartitionSizeBytes { get; set; } = 1L << 30;

    /// <summary>
    /// Gets or sets an optional preformatted ext4/data partition image stream to place into the <c>MelodyData</c> GPT partition.
    /// </summary>
    public Stream? DataPartitionImageStream { get; set; }

    /// <summary>
    /// Gets or sets an optional path to a preformatted ext4/data partition image file to place into the <c>MelodyData</c> GPT partition.
    /// </summary>
    public string? DataPartitionImagePath { get; set; }

    /// <summary>
    /// Gets or sets an optional size in bytes for a blank zeroed <c>MelodyData</c> partition, which the service <c>melody.storage</c> formats at
    /// the first boot (minimum 64 MiB; mutually exclusive with <see cref="DataPartitionImageStream"/> and <see cref="DataPartitionImagePath"/>).
    /// </summary>
    public long BlankDataPartitionSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the GPT partition name for the persistent data partition. Defaults to <c>MelodyData</c>.
    /// </summary>
    public string DataPartitionName { get; set; } = SystemDiskLayout.DataPartitionName;
}

/// <summary>
/// Metadata describing a newly constructed GPT disk image.
/// </summary>
/// <param name="TotalSizeBytes">Total raw disk image size in bytes.</param>
/// <param name="EspFirstSector">First LBA sector of the EFI System Partition.</param>
/// <param name="EspLastSector">Last LBA sector (inclusive) of the EFI System Partition.</param>
/// <param name="EfiBootBinaryPath">ESP path of the fallback UEFI loader binary.</param>
/// <param name="HasDataPartition">Whether the <c>MelodyData</c> partition was created.</param>
/// <param name="DataPartitionFirstSector">First LBA sector of the data partition, if present.</param>
/// <param name="DataPartitionLastSector">Last LBA sector (inclusive) of the data partition, if present.</param>
/// <param name="HasOsPartition">Whether the OS partitions of both copies were created.</param>
/// <param name="OsPartitionFirstSector">First LBA sector of <c>MelodyOS-A</c>, if present.</param>
/// <param name="OsPartitionLastSector">Last LBA sector (inclusive) of <c>MelodyOS-A</c>, if present.</param>
public sealed record DiskImageBuildResult(
    long TotalSizeBytes,
    long EspFirstSector,
    long EspLastSector,
    string EfiBootBinaryPath,
    bool HasDataPartition,
    long? DataPartitionFirstSector,
    long? DataPartitionLastSector,
    bool HasOsPartition = false,
    long? OsPartitionFirstSector = null,
    long? OsPartitionLastSector = null);

/// <summary>
/// Pure C# UEFI GPT + FAT32 raw disk image builder powered by <c>LTRData.DiscUtils.Core</c> and <c>LTRData.DiscUtils.Fat</c>.
/// Creates a 1 MiB-aligned FAT32 ESP, followed by the optional partitions for two copies of the OS image and for the data. The new
/// disk contains copy A. The partition of copy B is empty until the first update.
/// </summary>
public static class DiskImageBuilder
{
    private const int SectorSize = 512;
    private const ushort ReservedSectors = 32;
    private const byte NumFats = 2;
    private const char NewCopy = 'A';
    private const string DefaultPath = "/" + SystemDiskLayout.DefaultFile;
    private static readonly string CopyFolder = "/" + SystemDiskLayout.GetCopyFolder(NewCopy) + "/";
    private static readonly string ConfigPath = CopyFolder + SystemDiskLayout.BootConfigFileName;
    private static readonly string ImageInfoPath = CopyFolder + SystemDiskLayout.ImageInfoFileName;
    private static readonly string KernelPath = CopyFolder + SystemDiskLayout.KernelFileName;
    private static readonly string InitramfsPath = CopyFolder + SystemDiskLayout.InitramfsFileName;
    private const long AlignmentSectors = 2048; // 1 MiB alignment
    private const long TrailingGptBackupSectors = 2048; // 1 MiB tail margin (covers secondary GPT header & table)

    /// <summary>
    /// Returns the UEFI fallback bootloader path for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target CPU architecture.</param>
    /// <returns><c>/EFI/BOOT/BOOTX64.EFI</c> or <c>/EFI/BOOT/BOOTAA64.EFI</c>.</returns>
    public static string GetFallbackEfiBinaryPath(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "/EFI/BOOT/BOOTX64.EFI",
        TargetArchitecture.Arm64 => "/EFI/BOOT/BOOTAA64.EFI",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Builds a bootable GPT raw disk image and writes it atomically to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="outputPath">Destination <c>.img</c> file path.</param>
    /// <param name="options">Disk build configuration.</param>
    /// <returns>Summary metadata describing the generated disk layout.</returns>
    public static DiskImageBuildResult BuildToFile(string outputPath, DiskImageBuildOptions options) =>
        BuildToFile(outputPath, options, overwrite: true);

    internal static DiskImageBuildResult BuildToFile(string outputPath, DiskImageBuildOptions options, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(options);

        var fullPath = Path.GetFullPath(outputPath);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string? input in new[] { options.DataPartitionImagePath, options.OsPartitionImagePath,
                     (options.DataPartitionImageStream as FileStream)?.Name, (options.OsPartitionImageStream as FileStream)?.Name })
        {
            if (!string.IsNullOrWhiteSpace(input) && string.Equals(fullPath, Path.GetFullPath(input), comparison))
                throw new ArgumentException("The output disk cannot replace one of its input images.", nameof(outputPath));
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = fullPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            DiskImageBuildResult result;
            var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (options.IsPrivate && !OperatingSystem.IsWindows()) file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var rawStream = new FileStream(tempPath, file))
            {
                result = BuildToStream(rawStream, options);
                rawStream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite);
            return result;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup.
            }

            throw;
        }
    }

    /// <summary>
    /// Builds a bootable GPT raw disk image into a seekable read-write <see cref="Stream"/>.
    /// </summary>
    /// <param name="rawStream">Seekable, readable, and writable destination stream.</param>
    /// <param name="options">Disk build configuration.</param>
    /// <returns>Summary metadata describing the generated disk layout.</returns>
    public static DiskImageBuildResult BuildToStream(Stream rawStream, DiskImageBuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(rawStream);
        ArgumentNullException.ThrowIfNull(options);

        if (!rawStream.CanRead || !rawStream.CanWrite || !rawStream.CanSeek)
        {
            throw new ArgumentException("Disk output stream must support reading, writing, and seeking.", nameof(rawStream));
        }

        if (options.EfiLoaderBytes is null || options.EfiLoaderBytes.Length == 0)
        {
            throw new ArgumentException("EfiLoaderBytes must not be empty.", nameof(options));
        }

        if (options.EspSizeBytes < DiskImageBuildOptions.MinimumEspSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"EspSizeBytes must be at least {DiskImageBuildOptions.MinimumEspSizeBytes} bytes (36 MiB) to ensure FAT32 formatting.");
        }
        if (options.EspSizeBytes > (long)uint.MaxValue * SectorSize - AlignmentSectors * SectorSize)
            throw new ArgumentOutOfRangeException(nameof(options), "ESP exceeds FAT32 sector addressing.");
        var efiPath = GetFallbackEfiBinaryPath(options.Architecture);
        ValidateDataPartitionName(options.DataPartitionName, nameof(options.DataPartitionName));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.OsPartitionSizeBytes, nameof(options.OsPartitionSizeBytes));

        bool hasOs = options.OsPartitionImageStream is not null || !string.IsNullOrWhiteSpace(options.OsPartitionImagePath);
        if (hasOs && (options.KernelBytes is null || options.InitramfsBytes is null) ||
            options.KernelBytes is { Length: 0 or > 128 * 1024 * 1024 } ||
            options.InitramfsBytes is { Length: 0 or > 256 * 1024 * 1024 })
            throw new ArgumentException("Standalone boot requires a non-empty kernel (max 128 MiB) and initramfs (max 256 MiB).", nameof(options));
        if (hasOs && options.ImageInfo is null)
            throw new ArgumentException("An OS image requires its description.", nameof(options));

        var configBytes = SystemDiskLayout.CreateBootConfig(NewCopy, options.ImageInfo?.CommandLine ?? GetDefaultCommandLine(options.Architecture));
        var defaultBytes = SystemDiskLayout.CreateDefaultFile(NewCopy);
        var imageInfoBytes = options.ImageInfo?.ToJson();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { efiPath, DefaultPath, ConfigPath, ImageInfoPath, KernelPath, InitramfsPath };
        foreach (var (path, content) in options.ExtraEspFiles)
        {
            ValidateEspPath(path);
            if (content is null || !paths.Add(path)) throw new ArgumentException($"Missing or duplicate ESP file '{path}'.", nameof(options));
        }

        long espSectorCount = AlignUp(options.EspSizeBytes, AlignmentSectors * SectorSize) / SectorSize;
        var (sectorsPerCluster, fatSizeSectors, totalClusters) = GetFat32Layout(espSectorCount);
        long clusterBytes = sectorsPerCluster * SectorSize;
        long Clusters(byte[]? file) => AlignUp(file?.LongLength ?? 0, clusterBytes) / clusterBytes;
        // The folders are the root, EFI, EFI/BOOT, melody, and melody/a with its long file names.
        long required = 6 + Clusters(options.EfiLoaderBytes) + Clusters(options.KernelBytes) + Clusters(options.InitramfsBytes)
                        + Clusters(configBytes) + Clusters(defaultBytes) + Clusters(imageInfoBytes) + options.ExtraEspFiles.Values.Sum(Clusters);
        if (required > totalClusters)
            throw new ArgumentException("Boot files exceed usable FAT32 ESP capacity. Increase EspSizeBytes.", nameof(options));

        if (options.OsPartitionImageStream is not null && !string.IsNullOrWhiteSpace(options.OsPartitionImagePath))
        {
            throw new ArgumentException("Specify either OsPartitionImageStream or OsPartitionImagePath, not both.", nameof(options));
        }

        if (options.DataPartitionImageStream is not null && !string.IsNullOrWhiteSpace(options.DataPartitionImagePath))
        {
            throw new ArgumentException("Specify either DataPartitionImageStream or DataPartitionImagePath, not both.", nameof(options));
        }

        if (options.BlankDataPartitionSizeBytes != 0 && options.BlankDataPartitionSizeBytes < 64L * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Blank MelodyData requires at least 64 MiB.");
        }

        if (options.BlankDataPartitionSizeBytes > 0 &&
            (options.DataPartitionImageStream is not null || !string.IsNullOrWhiteSpace(options.DataPartitionImagePath)))
        {
            throw new ArgumentException("BlankDataPartitionSizeBytes cannot be combined with DataPartitionImageStream or DataPartitionImagePath.", nameof(options));
        }

        Stream? openedOsStream = null;
        Stream? openedDataStream = null;
        try
        {
            var osStream = options.OsPartitionImageStream;
            if (osStream is null && !string.IsNullOrWhiteSpace(options.OsPartitionImagePath))
            {
                openedOsStream = File.OpenRead(options.OsPartitionImagePath);
                osStream = openedOsStream;
            }

            var dataStream = options.DataPartitionImageStream;
            if (dataStream is null && !string.IsNullOrWhiteSpace(options.DataPartitionImagePath))
            {
                openedDataStream = File.OpenRead(options.DataPartitionImagePath);
                dataStream = openedDataStream;
            }

            long espStartSector = AlignmentSectors; // 1 MiB
            long espEndSector = espStartSector + espSectorCount - 1;
            long nextFreeSector = AlignUp(espEndSector + 1, AlignmentSectors);

            long? osStartSector = null;
            long? osEndSector = null;
            long osSectorCount = 0;
            if (osStream is not null)
            {
                if (ReferenceEquals(osStream, rawStream) || !osStream.CanRead || !osStream.CanSeek)
                    throw new ArgumentException("OS partition image must be a separate readable, seekable stream.", nameof(options));
                if (osStream.Length <= 0)
                    throw new ArgumentException("OS partition image stream must not be empty.", nameof(options));

                if (options.ImageInfo is { } image && (image.Os.Length != osStream.Length || image.Kernel.Length != options.KernelBytes!.Length ||
                                                       image.Initramfs.Length != options.InitramfsBytes!.Length))
                    throw new ArgumentException("The description belongs to another image.", nameof(options));

                osStartSector = nextFreeSector;
                osSectorCount = AlignUp(Math.Max(osStream.Length, options.OsPartitionSizeBytes), AlignmentSectors * SectorSize) / SectorSize;
                osEndSector = checked(osStartSector.Value + osSectorCount - 1);
                nextFreeSector = checked(osStartSector.Value + 2 * osSectorCount); // Behind the partition of copy B
            }

            long? dataStartSector = null;
            long? dataEndSector = null;
            if (dataStream is not null)
            {
                if (ReferenceEquals(dataStream, rawStream) || !dataStream.CanRead || !dataStream.CanSeek)
                    throw new ArgumentException("Data image must be a separate readable, seekable stream.", nameof(options));
                if (dataStream.Length <= 0)
                {
                    throw new ArgumentException("Data partition image stream must not be empty.", nameof(options));
                }

                dataStartSector = nextFreeSector;
                var dataSectorCount = AlignUp(dataStream.Length, AlignmentSectors * SectorSize) / SectorSize;
                dataEndSector = checked(dataStartSector.Value + dataSectorCount - 1);
            }
            else if (options.BlankDataPartitionSizeBytes > 0)
            {
                dataStartSector = nextFreeSector;
                var dataSectorCount = AlignUp(options.BlankDataPartitionSizeBytes, AlignmentSectors * SectorSize) / SectorSize;
                dataEndSector = checked(dataStartSector.Value + dataSectorCount - 1);
            }

            long lastPartitionEnd = dataEndSector ?? nextFreeSector - 1;
            long totalSectors = checked(lastPartitionEnd + 1 + TrailingGptBackupSectors);

            var totalBytes = checked(totalSectors * SectorSize);
            // Rebuilding into a reused stream must not retain old free-space data.
            rawStream.SetLength(0);
            rawStream.SetLength(totalBytes);
            rawStream.Position = 0;

            using (var disk = new DiscUtils.Raw.Disk(rawStream, Ownership.None))
            {
                var gpt = GuidPartitionTable.Initialize(disk);
                var espPartitionIndex = gpt.Create(
                    espStartSector,
                    espEndSector,
                    options.IsStick ? GptDiskFormatter.BasicDataTypeGuid : DiskImageBuildOptions.EfiSystemPartitionGuid,
                    0,
                    SystemDiskLayout.EspPartitionName);

                if (osStartSector.HasValue && osEndSector.HasValue)
                {
                    var osTypeGuid = options.Architecture == TargetArchitecture.Arm64
                        ? DiskImageBuildOptions.LinuxRootArm64Guid
                        : DiskImageBuildOptions.LinuxRootX64Guid;
                    foreach (var copy in "AB")
                    {
                        long offset = copy == NewCopy ? 0 : osSectorCount;
                        gpt.Create(
                            osStartSector.Value + offset,
                            osEndSector.Value + offset,
                            osTypeGuid,
                            1L << 60, // Discoverable Partitions: read-only root
                            SystemDiskLayout.GetOsPartitionName(copy));
                    }
                }

                if (dataStartSector.HasValue && dataEndSector.HasValue)
                {
                    gpt.Create(
                        dataStartSector.Value,
                        dataEndSector.Value,
                        DiskImageBuildOptions.LinuxFilesystemDataGuid,
                        0,
                        options.DataPartitionName);
                }

                var label = SanitizeFatLabel(options.EspVolumeLabel);
                using (var espPartitionStream = disk.Partitions[espPartitionIndex].Open())
                {
                    FormatFat32Partition(espPartitionStream, espStartSector, espSectorCount, label, sectorsPerCluster, fatSizeSectors);
                    espPartitionStream.Position = 0;

                    using var fat = new FatFileSystem(espPartitionStream, Ownership.None);
                    if (fat.FatVariant != FatType.Fat32)
                    {
                        throw new InvalidOperationException(
                            $"Expected FAT32 EFI System Partition, but detected '{fat.FatVariant}'.");
                    }

                    WriteFatFile(fat, efiPath, options.EfiLoaderBytes);

                    if (options.KernelBytes is { Length: > 0 })
                    {
                        WriteFatFile(fat, KernelPath, options.KernelBytes);
                    }

                    if (options.InitramfsBytes is { Length: > 0 })
                    {
                        WriteFatFile(fat, InitramfsPath, options.InitramfsBytes);
                    }

                    if (imageInfoBytes is not null) WriteFatFile(fat, ImageInfoPath, imageInfoBytes);
                    WriteFatFile(fat, ConfigPath, configBytes);
                    WriteFatFile(fat, DefaultPath, defaultBytes);

                    // An update only writes files in it. A directory that a power cut damages could not be deleted.
                    fat.CreateDirectory(SystemDiskLayout.GetCopyFolder(SystemDiskLayout.GetOtherCopy(NewCopy)).Replace('/', '\\'));

                    foreach (var (path, content) in options.ExtraEspFiles)
                    {
                        WriteFatFile(fat, path, content);
                    }
                }
            }

            // UEFI 2.10 §5.2.3 Protective MBR: DiscUtils writes legacy StartingLBA=63, which
            // EDK2/OVMF PartitionDxe rejects. Overwrite LBA 0 with a spec-compliant Protective MBR
            // (OSType=0xEE, StartingLBA=1, SizeInLBA=min(totalSectors - 1, uint.MaxValue)).
            rawStream.Position = 0;
            rawStream.Write(ProtectiveMbr.Create((ulong)totalSectors));

            if (osStream is not null && osStartSector.HasValue && osEndSector.HasValue)
            {
                CopyPartitionStream(rawStream, osStream, osStartSector.Value, osEndSector.Value, "OS");
            }

            if (dataStream is not null && dataStartSector.HasValue && dataEndSector.HasValue)
            {
                CopyPartitionStream(rawStream, dataStream, dataStartSector.Value, dataEndSector.Value, "Data");
            }

            rawStream.Flush();

            return new DiskImageBuildResult(
                TotalSizeBytes: totalBytes,
                EspFirstSector: espStartSector,
                EspLastSector: espEndSector,
                EfiBootBinaryPath: GetFallbackEfiBinaryPath(options.Architecture),
                HasDataPartition: dataStartSector.HasValue,
                DataPartitionFirstSector: dataStartSector,
                DataPartitionLastSector: dataEndSector,
                HasOsPartition: osStartSector.HasValue,
                OsPartitionFirstSector: osStartSector,
                OsPartitionLastSector: osEndSector);
        }
        finally
        {
            openedDataStream?.Dispose();
            openedOsStream?.Dispose();
        }
    }

    internal static void ValidateStandaloneDisk(string path, TargetArchitecture architecture, bool requireData)
    {
        using var stream = File.OpenRead(path);
        var inspection = GptDiskFormatter.Inspect(stream, stream.Length);
        var rootType = architecture == TargetArchitecture.Arm64
            ? DiskImageBuildOptions.LinuxRootArm64Guid : DiskImageBuildOptions.LinuxRootX64Guid;
        if (!inspection.HasStandaloneMelodyOsLayout || inspection.GetOsPartition('A')!.TypeGuid != rootType)
            throw new InvalidDataException($"'{path}' is not a standalone Melody disk with two copies of the system for {architecture}. Check --arch and --disk.");

        if (requireData && !inspection.HasMelodyLayout)
            throw new InvalidDataException("This UEFI disk has no MelodyData partition. --persistent cannot add one with --no-build.");

        using var disk = new DiscUtils.Raw.Disk(stream, Ownership.None);
        using var volume = disk.Partitions[0].Open();
        using var fat = new FatFileSystem(volume, Ownership.None);
        if (!fat.FileExists(GetFallbackEfiBinaryPath(architecture).TrimStart('/').Replace('/', '\\')))
            throw new InvalidDataException($"Missing {architecture} bootloader on '{path}'.");
    }

    private static void ValidateDataPartitionName(string name, string parameter)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 35 || name.Trim() != name ||
            name.Any(c => char.IsControl(c) || char.IsSurrogate(c)) ||
            name.Equals(SystemDiskLayout.EspPartitionName, StringComparison.OrdinalIgnoreCase) || name.StartsWith("MelodyOS", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid GPT partition name (1-35 UCS-2 characters; MelodyEFI and MelodyOS are reserved).", parameter);
    }

    private static void CopyPartitionStream(Stream rawStream, Stream source, long startSector, long endSector, string label)
    {
        var partitionOffsetBytes = startSector * SectorSize;
        var partitionMaxBytes = (endSector - startSector + 1) * SectorSize;
        if (source.Length > partitionMaxBytes)
        {
            throw new InvalidOperationException($"{label} partition image exceeds allocated GPT partition size.");
        }

        if (source.CanSeek)
        {
            source.Position = 0;
        }

        rawStream.Position = partitionOffsetBytes;
        var remaining = source.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (remaining > 0)
            {
                var read = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (read == 0) throw new InvalidDataException($"{label} partition image ended before its declared length.");
                rawStream.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (source.ReadByte() != -1) throw new InvalidDataException($"{label} partition image exceeded its declared length.");
    }

    private static string GetDefaultCommandLine(TargetArchitecture arch) => arch switch
    {
        TargetArchitecture.X64 => $"console=ttyS0 rdinit=/init quiet {KernelCommandLine.Shared}",
        TargetArchitecture.Arm64 => $"console=ttyAMA0 rdinit=/init quiet {KernelCommandLine.Shared}",
        _ => $"rdinit=/init {KernelCommandLine.Shared}",
    };

    private static void WriteFatFile(FatFileSystem fat, string unixPath, byte[] bytes)
    {
        var normalized = unixPath.Trim().Replace('/', '\\').TrimStart('\\');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException($"Invalid ESP file path: '{unixPath}'.", nameof(unixPath));
        }

        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var currentDir = string.Empty;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            currentDir = currentDir.Length == 0 ? parts[i] : currentDir + "\\" + parts[i];
            if (!fat.DirectoryExists(currentDir))
            {
                fat.CreateDirectory(currentDir);
            }
        }

        using var fileStream = fat.OpenFile(normalized, FileMode.CreateNew, FileAccess.Write);
        fileStream.Write(bytes, 0, bytes.Length);
        fileStream.Flush();
    }

    private static void ValidateEspPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.Length >= 256 ||
            path.Any(c => c is < ' ' or > '~') ||
            path.Split('/').Skip(1).Any(p => p.Length == 0 || p is "." or ".." ||
                p.IndexOfAny(['\\', ':', '\0', '\r', '\n', '*', '?', '"', '<', '>', '|']) >= 0 ||
                p.EndsWith('.') || p.EndsWith(' ')))
            throw new ArgumentException($"Invalid absolute ESP file path '{path}'.", nameof(path));
    }

    private static (byte SectorsPerCluster, uint FatSizeSectors, long TotalClusters) GetFat32Layout(long sectorCount)
    {
        byte sectorsPerCluster = sectorCount switch
        {
            <= 532_480 => 1,      // Up to 260 MiB -> 512 B clusters (guarantees >= 65525 clusters down to ~36 MiB)
            <= 16_777_216 => 8,   // Up to 8 GiB -> 4 KiB clusters
            <= 33_554_432 => 16,  // Up to 16 GiB -> 8 KiB clusters
            _ => 32,
        };

        // Microsoft FAT32 specification formula for FAT size in sectors
        long tmp1 = sectorCount - ReservedSectors;
        long tmp2 = (256L * sectorsPerCluster + NumFats) / 2;
        uint fatSizeSectors = (uint)((tmp1 + tmp2 - 1) / tmp2);

        long dataSectors = sectorCount - ReservedSectors - (long)NumFats * fatSizeSectors;
        long totalClusters = dataSectors / sectorsPerCluster;
        if (totalClusters < 65_525)
        {
            throw new InvalidOperationException(
                $"Partition has only {totalClusters} clusters; FAT32 requires at least 65,525 clusters.");
        }

        return (sectorsPerCluster, fatSizeSectors, totalClusters);
    }

    private static void FormatFat32Partition(Stream partitionStream, long firstSector, long sectorCount, string label,
        byte sectorsPerCluster, uint fatSizeSectors)
    {
        const uint rootCluster = 2;
        Span<byte> bootSector = stackalloc byte[SectorSize];
        bootSector.Clear();

        bootSector[0] = 0xEB;
        bootSector[1] = 0x58;
        bootSector[2] = 0x90;
        "MSDOS5.0"u8.CopyTo(bootSector.Slice(3, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(11, 2), SectorSize);
        bootSector[13] = sectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(14, 2), ReservedSectors);
        bootSector[16] = NumFats;
        bootSector[21] = 0xF8; // Fixed disk
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(24, 2), 63);  // Sectors per track
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(26, 2), 255); // Heads
        BinaryPrimitives.WriteUInt32LittleEndian(bootSector.Slice(28, 4), (uint)firstSector);
        BinaryPrimitives.WriteUInt32LittleEndian(bootSector.Slice(32, 4), (uint)sectorCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bootSector.Slice(36, 4), fatSizeSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(bootSector.Slice(44, 4), rootCluster);
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(48, 2), 1); // FSInfo sector
        BinaryPrimitives.WriteUInt16LittleEndian(bootSector.Slice(50, 2), 6); // Backup boot sector
        bootSector[64] = 0x80; // BIOS drive number
        bootSector[66] = 0x29; // Extended boot signature
        BinaryPrimitives.WriteUInt32LittleEndian(bootSector.Slice(67, 4), 0x4D454C44u); // Deterministic volume ID ("MELD")

        var paddedLabel = label.PadRight(11, ' ');
        Encoding.ASCII.GetBytes(paddedLabel.AsSpan(0, 11), bootSector.Slice(71, 11));
        "FAT32   "u8.CopyTo(bootSector.Slice(82, 8));
        bootSector[510] = 0x55;
        bootSector[511] = 0xAA;

        Span<byte> fsInfo = stackalloc byte[SectorSize];
        fsInfo.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.Slice(0, 4), 0x41615252u);   // FSI_LeadSig
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.Slice(484, 4), 0x61417272u); // FSI_StrucSig
        // DiscUtils does not maintain FSInfo as files are added. Use the specified
        // unknown values rather than leaving stale counts/allocation hints.
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.Slice(488, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.Slice(492, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(fsInfo.Slice(508, 4), 0xAA550000u); // FSI_TrailSig

        // Write primary BPB (sector 0) & FSInfo (sector 1)
        partitionStream.Position = 0;
        partitionStream.Write(bootSector);
        partitionStream.Write(fsInfo);

        // Write backup BPB (sector 6) & backup FSInfo (sector 7)
        partitionStream.Position = 6 * SectorSize;
        partitionStream.Write(bootSector);
        partitionStream.Write(fsInfo);

        // Initialize FAT1 and FAT2 first sector + zero remaining FAT sectors and root cluster
        Span<byte> fatFirstSector = stackalloc byte[SectorSize];
        fatFirstSector.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(fatFirstSector.Slice(0, 4), 0x0FFFFFF8u); // Media byte
        BinaryPrimitives.WriteUInt32LittleEndian(fatFirstSector.Slice(4, 4), 0x0FFFFFFFu); // Clean shutdown / EOC
        BinaryPrimitives.WriteUInt32LittleEndian(fatFirstSector.Slice(8, 4), 0x0FFFFFFFu); // Root directory cluster 2 EOC

        var zeroChunk = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            zeroChunk.AsSpan(0, 65536).Clear();

            for (var fatIndex = 0; fatIndex < NumFats; fatIndex++)
            {
                long fatStartByte = (ReservedSectors + (long)fatIndex * fatSizeSectors) * SectorSize;
                partitionStream.Position = fatStartByte;
                partitionStream.Write(fatFirstSector);

                long remaining = (long)(fatSizeSectors - 1) * SectorSize;
                while (remaining > 0)
                {
                    var toWrite = (int)Math.Min(remaining, 65536);
                    partitionStream.Write(zeroChunk, 0, toWrite);
                    remaining -= toWrite;
                }
            }

            // Zero the root directory cluster (cluster 2)
            long rootDirByteOffset = (ReservedSectors + (long)NumFats * fatSizeSectors) * SectorSize;
            partitionStream.Position = rootDirByteOffset;
            partitionStream.Write(zeroChunk, 0, sectorsPerCluster * SectorSize);
            // FAT volume labels belong in the root directory as well as the BPB.
            Span<byte> labelEntry = stackalloc byte[32];
            labelEntry.Clear();
            Encoding.ASCII.GetBytes(paddedLabel.AsSpan(0, 11), labelEntry[..11]);
            labelEntry[11] = 0x08;
            partitionStream.Position = rootDirByteOffset;
            partitionStream.Write(labelEntry);
            partitionStream.Flush();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeroChunk);
        }
    }

    private static string SanitizeFatLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "MELODYEFI";
        }

        var sb = new StringBuilder(11);
        foreach (var c in label.ToUpperInvariant())
        {
            if (sb.Length == 11)
            {
                break;
            }

            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '-')
            {
                sb.Append(c);
            }
        }

        return sb.Length == 0 ? "MELODYEFI" : sb.ToString();
    }

    private static long AlignUp(long value, long alignment)
    {
        var rem = value % alignment;
        return rem == 0 ? value : checked(value + (alignment - rem));
    }
}
