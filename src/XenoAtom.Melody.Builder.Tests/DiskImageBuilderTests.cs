// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Text;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class DiskImageBuilderTests
{
    [TestMethod]
    public void BuildToStream_CreatesValidGptFat32Esp_WithBootX64EfiAndOptionalDataPartition()
    {
        var efiBytes = Encoding.ASCII.GetBytes("MZ_FAKE_BOOTX64_EFI_PAYLOAD");
        var kernelBytes = Encoding.ASCII.GetBytes("FAKE_VMLINUZ_KERNEL");
        var initrdBytes = Encoding.ASCII.GetBytes("FAKE_INITRAMFS_CPIO_GZ");
        var dataPartitionPayload = new byte[2 * 1024 * 1024]; // 2 MiB synthetic ext4/data partition image
        for (var i = 0; i < dataPartitionPayload.Length; i++)
        {
            dataPartitionPayload[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        // Write recognizable ext4 superblock magic 0xEF53 at byte offset 1024 + 56 = 1080
        dataPartitionPayload[1080] = 0x53;
        dataPartitionPayload[1081] = 0xEF;

        using var diskStream = new MemoryStream();
        using var dataStream = new MemoryStream(dataPartitionPayload, writable: false);

        var result = DiskImageBuilder.BuildToStream(diskStream, new DiskImageBuildOptions
        {
            Architecture = TargetArchitecture.X64,
            EspSizeBytes = 40L * 1024 * 1024, // 40 MiB -> guaranteed FAT32
            EspVolumeLabel = "MELODYEFI",
            EfiLoaderBytes = efiBytes,
            KernelBytes = kernelBytes,
            InitramfsBytes = initrdBytes,
            DataPartitionImageStream = dataStream,
            DataPartitionName = "MelodyData",
        });

        Assert.AreEqual("/EFI/BOOT/BOOTX64.EFI", result.EfiBootBinaryPath);
        Assert.AreEqual(2048, result.EspFirstSector); // 1 MiB aligned
        Assert.IsTrue(result.HasDataPartition);
        Assert.IsNotNull(result.DataPartitionFirstSector);

        // Read back with DiscUtils to verify GPT, ESP GUID, FAT32, and file contents!
        diskStream.Position = 0;
        using var rawDisk = new DiscUtils.Raw.Disk(diskStream, Ownership.None);
        var gpt = new GuidPartitionTable(rawDisk);
        Assert.AreEqual(2, gpt.Partitions.Count);

        var espPart = (GuidPartitionInfo)gpt.Partitions[0];
        Assert.AreEqual(DiskImageBuildOptions.EfiSystemPartitionGuid, espPart.GuidType);
        Assert.AreEqual(2048, espPart.FirstSector);

        var dataPart = (GuidPartitionInfo)gpt.Partitions[1];
        Assert.AreEqual(DiskImageBuildOptions.LinuxFilesystemDataGuid, dataPart.GuidType);

        using (var espStream = espPart.Open())
        using (var fat = new FatFileSystem(espStream, Ownership.None))
        {
            Assert.AreEqual(FatType.Fat32, fat.FatVariant);
            Assert.IsTrue(fat.FileExists(@"EFI\BOOT\BOOTX64.EFI"));
            Assert.IsTrue(fat.FileExists(@"melody\a\boot.cfg"));
            Assert.IsTrue(fat.FileExists(@"melody\a\vmlinuz"));
            Assert.IsTrue(fat.FileExists(@"melody\a\initramfs.cpio.zst"));

            using var readEfi = fat.OpenFile(@"EFI\BOOT\BOOTX64.EFI", FileMode.Open, FileAccess.Read);
            using var ms = new MemoryStream();
            readEfi.CopyTo(ms);
            CollectionAssert.AreEqual(efiBytes, ms.ToArray());

            using var readCfg = fat.OpenFile(@"melody\a\boot.cfg", FileMode.Open, FileAccess.Read);
            using var cfgReader = new StreamReader(readCfg, Encoding.UTF8);
            var cfgText = cfgReader.ReadToEnd();
            Assert.IsTrue(cfgText.Contains("console=ttyS0 rdinit=/init", StringComparison.Ordinal));
        }

        // Verify Partition 2 raw bytes match the input data partition image exactly
        using (var part2Stream = dataPart.Open())
        {
            var actualData = new byte[dataPartitionPayload.Length];
            part2Stream.ReadExactly(actualData, 0, actualData.Length);
            CollectionAssert.AreEqual(dataPartitionPayload, actualData);
        }
    }

    [TestMethod]
    public void BuildToStream_Arm64_WritesBootAa64EfiAndTtyAma0Config()
    {
        var efiBytes = Encoding.ASCII.GetBytes("MZ_FAKE_BOOTAA64_EFI");
        using var diskStream = new MemoryStream();

        var result = DiskImageBuilder.BuildToStream(diskStream, new DiskImageBuildOptions
        {
            Architecture = TargetArchitecture.Arm64,
            EspSizeBytes = 40L * 1024 * 1024,
            EfiLoaderBytes = efiBytes,
        });

        Assert.AreEqual("/EFI/BOOT/BOOTAA64.EFI", result.EfiBootBinaryPath);
        Assert.IsFalse(result.HasDataPartition);

        diskStream.Position = 0;
        using var rawDisk = new DiscUtils.Raw.Disk(diskStream, Ownership.None);
        var gpt = new GuidPartitionTable(rawDisk);
        Assert.AreEqual(1, gpt.Partitions.Count);

        using var espStream = gpt.Partitions[0].Open();
        using var fat = new FatFileSystem(espStream, Ownership.None);
        Assert.IsTrue(fat.FileExists(@"EFI\BOOT\BOOTAA64.EFI"));

        using var cfgStream = fat.OpenFile(@"melody\a\boot.cfg", FileMode.Open, FileAccess.Read);
        using var reader = new StreamReader(cfgStream, Encoding.UTF8);
        var cfg = reader.ReadToEnd();
        Assert.IsTrue(cfg.Contains("console=ttyAMA0 rdinit=/init quiet panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ANewDiskHasCopyAAndRoomForCopyB()
    {
        byte[] os = [.. Enumerable.Range(0, 5000).Select(static i => (byte)i)];
        using var disk = new MemoryStream();
        var options = CreateStandaloneOptions(os);
        DiskImageBuilder.BuildToStream(disk, options);

        var inspection = GptDiskFormatter.Inspect(disk, disk.Length);
        Assert.IsTrue(inspection.HasStandaloneMelodyOsLayout);
        Assert.IsTrue(inspection.HasMelodyLayout);
        CollectionAssert.AreEqual(new[] { "MelodyEFI", "MelodyOS-A", "MelodyOS-B", "MelodyData" }, inspection.Partitions.Select(static p => p.Name).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, inspection.Partitions.Select(static p => p.PartitionNumber).ToArray());
        var a = inspection.GetOsPartition('A')!;
        var b = inspection.GetOsPartition('B')!;
        Assert.AreEqual(4UL << 20, a.SizeBytes);
        Assert.AreEqual(a.SizeBytes, b.SizeBytes);
        CollectionAssert.AreEqual(os, Read(disk, a, os.Length));
        Assert.IsTrue(GptDiskFormatter.IsAllZero(Read(disk, b, (int)b.SizeBytes)));

        disk.Position = 0;
        using var raw = new DiscUtils.Raw.Disk(disk, Ownership.None);
        using var esp = raw.Partitions[0].Open();
        using var fat = new FatFileSystem(esp, Ownership.None);
        var defaultFile = ReadFile(fat, @"melody\default");
        Assert.HasCount(512, defaultFile);
        Assert.AreEqual((byte)'A', defaultFile[0]);
        Assert.AreEqual("kernel=/melody/a/vmlinuz\ninitrd=/melody/a/initramfs.cpio.zst\ncmdline=quiet melody.os=auto\n", Encoding.ASCII.GetString(ReadFile(fat, @"melody\a\boot.cfg")));
        Assert.AreEqual(options.ImageInfo, SystemImageInfo.Parse(ReadFile(fat, @"melody\a\image.json")));
        CollectionAssert.AreEqual(options.KernelBytes, ReadFile(fat, @"melody\a\vmlinuz"));
        CollectionAssert.AreEqual(options.InitramfsBytes, ReadFile(fat, @"melody\a\initramfs.cpio.zst"));
        Assert.IsEmpty(fat.GetFileSystemEntries(@"melody\b"), "Copy B does not exist yet, but its directory does.");
    }

    [TestMethod]
    public void TheSystemPartitionsGrowWithTheImageAndTheDataPartitionIsOptional()
    {
        using var disk = new MemoryStream();
        var options = CreateStandaloneOptions(new byte[(5 << 20) + 1]);
        options.BlankDataPartitionSizeBytes = 0;
        DiskImageBuilder.BuildToStream(disk, options);

        var inspection = GptDiskFormatter.Inspect(disk, disk.Length);
        Assert.IsTrue(inspection.HasStandaloneMelodyOsLayout);
        Assert.IsFalse(inspection.HasMelodyLayout);
        Assert.AreEqual(6UL << 20, inspection.GetOsPartition('A')!.SizeBytes);
        Assert.AreEqual(6UL << 20, inspection.GetOsPartition('B')!.SizeBytes);
    }

    [TestMethod]
    public void AnOsImageNeedsItsOwnDescription()
    {
        using var disk = new MemoryStream();
        var options = CreateStandaloneOptions(new byte[4096]);
        var info = options.ImageInfo!;
        options.ImageInfo = null;
        Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(disk, options));
        options.ImageInfo = info with { Os = info.Os with { Length = 4095 } };
        Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(disk, options));
        Assert.AreEqual(0L, disk.Length);
    }

    internal static DiskImageBuildOptions CreateStandaloneOptions(byte[] os)
    {
        byte[] kernel = [2, 3];
        byte[] initramfs = [4, 5, 6];
        return new DiskImageBuildOptions
        {
            EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes,
            EfiLoaderBytes = [1],
            KernelBytes = kernel,
            InitramfsBytes = initramfs,
            KernelCommandLine = "quiet melody.os=auto",
            OsPartitionImageStream = new MemoryStream(os),
            OsPartitionSizeBytes = 4 << 20,
            BlankDataPartitionSizeBytes = 64 << 20,
            ImageInfo = new SystemImageInfo(1, "0.1.0-g1", "dev-1", "x64", SystemImageFile.FromBytes(os), SystemImageFile.FromBytes(kernel), SystemImageFile.FromBytes(initramfs)),
        };
    }

    private static byte[] Read(Stream disk, GptPartitionRecord partition, int length)
    {
        var content = new byte[length];
        disk.Position = (long)partition.FirstLba * GptDiskFormatter.SectorSize;
        disk.ReadExactly(content);
        return content;
    }

    private static byte[] ReadFile(FatFileSystem fat, string path)
    {
        using var file = fat.OpenFile(path, FileMode.Open, FileAccess.Read);
        using var content = new MemoryStream();
        file.CopyTo(content);
        return content.ToArray();
    }

    [TestMethod]
    public void BuildToStream_RejectsUndersizedEspThatWouldNotFormatAsFat32()
    {
        using var diskStream = new MemoryStream();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => DiskImageBuilder.BuildToStream(diskStream, new DiskImageBuildOptions
        {
            EspSizeBytes = 8L * 1024 * 1024,
            EfiLoaderBytes = [1, 2, 3],
        }));
    }
}
