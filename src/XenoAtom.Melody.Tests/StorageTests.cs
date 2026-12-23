// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class StorageTests
{
    [TestMethod]
    public void GptDiskFormatter_BlankDisk_FormatsAndInspectsMelodyLayout()
    {
        const long diskSize = 256L * 1024 * 1024; // 256 MiB
        string tempFile = Path.Combine(Path.GetTempPath(), $"melody-gpt-test-{Guid.NewGuid():N}.img");
        try
        {
            using (var stream = new FileStream(tempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                stream.SetLength(diskSize);

                GptInspectionResult before = GptDiskFormatter.Inspect(stream, diskSize);
                Assert.AreEqual(DiskPartitionTableKind.Blank, before.Kind);
                Assert.IsFalse(before.HasMelodyLayout);

                var layout = GptDiskFormatter.Format(stream, diskSize, new GptLayoutOptions
                {
                    EspSizeBytes = 64L * 1024 * 1024,
                });

                Assert.AreEqual(diskSize, layout.DiskSizeBytes);
                Assert.AreEqual(2048UL, layout.EspPartition.FirstLba); // 1 MiB aligned
                Assert.AreEqual(GptDiskFormatter.EfiSystemPartitionTypeGuid, layout.EspPartition.TypeGuid);
                Assert.AreEqual(GptDiskFormatter.LinuxFilesystemDataTypeGuid, layout.DataPartition.TypeGuid);
                Assert.AreEqual("MelodyEFI", layout.EspPartition.Name);
                Assert.AreEqual("MelodyData", layout.DataPartition.Name);
                Assert.IsTrue(layout.DataPartition.FirstLba % 2048UL == 0, "Data partition must be 1 MiB aligned.");
                Assert.IsGreaterThan(layout.EspPartition.LastLba, layout.DataPartition.FirstLba);

                // Verify Protective MBR signature and type 0xEE
                byte[] mbr = new byte[512];
                stream.Seek(0, SeekOrigin.Begin);
                stream.ReadExactly(mbr);
                Assert.AreEqual((byte)0xEE, mbr[446 + 4]);
                Assert.AreEqual((byte)0x55, mbr[510]);
                Assert.AreEqual((byte)0xAA, mbr[511]);

                // Verify Primary GPT header signature ("EFI PART") and Backup GPT header
                byte[] primaryHdr = new byte[512];
                stream.Seek(512, SeekOrigin.Begin);
                stream.ReadExactly(primaryHdr);
                Assert.AreEqual("EFI PART", Encoding.ASCII.GetString(primaryHdr, 0, 8));
                Assert.AreEqual(1UL, BinaryPrimitives.ReadUInt64LittleEndian(primaryHdr.AsSpan(24, 8)));

                byte[] backupHdr = new byte[512];
                stream.Seek(diskSize - 512, SeekOrigin.Begin);
                stream.ReadExactly(backupHdr);
                Assert.AreEqual("EFI PART", Encoding.ASCII.GetString(backupHdr, 0, 8));
                Assert.AreEqual((ulong)(diskSize / 512) - 1UL, BinaryPrimitives.ReadUInt64LittleEndian(backupHdr.AsSpan(24, 8)));

                // Round-trip Inspect verifies CRC32s and Melody layout
                GptInspectionResult after = GptDiskFormatter.Inspect(stream, diskSize);
                Assert.AreEqual(DiskPartitionTableKind.Gpt, after.Kind);
                Assert.IsTrue(after.HasMelodyLayout);
                Assert.AreEqual(layout.DiskGuid, after.DiskGuid);
                Assert.AreEqual(2, after.Partitions.Count);
                Assert.AreEqual("MelodyEFI", after.Partitions[0].Name);
                Assert.AreEqual("MelodyData", after.Partitions[1].Name);
            }
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [TestMethod]
    public void GptDiskFormatter_DetectsForeignMbrAndRawData()
    {
        const long diskSize = 128L * 1024 * 1024;
        string tempFile = Path.Combine(Path.GetTempPath(), $"melody-mbr-test-{Guid.NewGuid():N}.img");
        try
        {
            using var stream = new FileStream(tempFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            stream.SetLength(diskSize);

            // Non-protective MBR (type 0x83 Linux)
            byte[] mbr = new byte[512];
            mbr[446 + 4] = 0x83;
            mbr[510] = 0x55;
            mbr[511] = 0xAA;
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(mbr);

            GptInspectionResult mbrRes = GptDiskFormatter.Inspect(stream, diskSize);
            Assert.AreEqual(DiskPartitionTableKind.Mbr, mbrRes.Kind);
            Assert.IsFalse(mbrRes.HasMelodyLayout);

            // Arbitrary non-zero data without MBR/GPT
            Array.Clear(mbr);
            mbr[128] = 0x42;
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(mbr);

            GptInspectionResult rawRes = GptDiskFormatter.Inspect(stream, diskSize);
            Assert.AreEqual(DiskPartitionTableKind.RawData, rawRes.Kind);
            Assert.IsFalse(rawRes.HasMelodyLayout);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [TestMethod]
    public void GptDiskFormatter_RejectsTooSmallDisk()
    {
        using var ms = new MemoryStream(new byte[16 * 1024 * 1024]); // 16 MiB < 104 MiB minimum
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => GptDiskFormatter.Format(ms, ms.Length));
    }

    [TestMethod]
    public void BlockDeviceDiscovery_GetPartitionDevicePath_HandlesStandardAndDigitSuffixedNames()
    {
        Assert.AreEqual("/dev/vda1", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/vda", 1));
        Assert.AreEqual("/dev/vda2", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/vda", 2));
        Assert.AreEqual("/dev/sda2", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/sda", 2));
        Assert.AreEqual("/dev/nvme0n1p1", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/nvme0n1", 1));
        Assert.AreEqual("/dev/nvme0n1p2", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/nvme0n1", 2));
        Assert.AreEqual("/dev/mmcblk0p2", BlockDeviceDiscovery.GetPartitionDevicePath("/dev/mmcblk0", 2));
    }

    [TestMethod]
    public void BlockDeviceDiscovery_EnumerateDisks_FiltersVirtualDevicesAndReadsMetadata()
    {
        string sysRoot = Directory.CreateTempSubdirectory("melody-sysblock-").FullName;
        string devRoot = Directory.CreateTempSubdirectory("melody-dev-").FullName;
        try
        {
            // Ignored virtual block devices
            Directory.CreateDirectory(Path.Combine(sysRoot, "loop0"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "ram0"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "zram0"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "dm-0"));

            // Real virtio disk (512 MiB)
            string vdaSys = Path.Combine(sysRoot, "vda");
            Directory.CreateDirectory(Path.Combine(vdaSys, "device"));
            Directory.CreateDirectory(Path.Combine(vdaSys, "queue"));
            File.WriteAllText(Path.Combine(vdaSys, "size"), (512L * 1024 * 1024 / 512).ToString());
            File.WriteAllText(Path.Combine(vdaSys, "ro"), "0\n");
            File.WriteAllText(Path.Combine(vdaSys, "removable"), "0\n");
            File.WriteAllText(Path.Combine(vdaSys, "queue", "logical_block_size"), "512\n");
            File.WriteAllText(Path.Combine(vdaSys, "device", "model"), "VirtIO Block\n");
            File.WriteAllText(Path.Combine(vdaSys, "serial"), "melody-os\n");

            string vdaDev = Path.Combine(devRoot, "vda");
            using (var fs = File.Create(vdaDev))
            {
                fs.SetLength(2L * 1024 * 1024);
            }

            IReadOnlyList<BlockDeviceInfo> disks = BlockDeviceDiscovery.EnumerateDisks(sysRoot, devRoot);
            Assert.AreEqual(1, disks.Count);
            Assert.AreEqual("vda", disks[0].Name);
            Assert.AreEqual(Path.GetFullPath(vdaDev), Path.GetFullPath(disks[0].DevicePath));
            Assert.AreEqual(512L * 1024 * 1024, disks[0].SizeBytes);
            Assert.AreEqual("VirtIO Block", disks[0].Model);
            Assert.AreEqual("melody-os", disks[0].Serial);
            Assert.AreEqual(DiskPartitionTableKind.Blank, disks[0].Inspection.Kind);
            Assert.IsFalse(disks[0].IsReadOnly);
        }
        finally
        {
            Directory.Delete(sysRoot, recursive: true);
            Directory.Delete(devRoot, recursive: true);
        }
    }

    // Only the kernel knows what is behind a device file, so PID 1 mounts nothing that it does not confirm.
    [TestMethod]
    [DataRow(2048, 4096, true)]
    [DataRow(2049, 4096, false)]
    [DataRow(2048, 4095, false)]
    [DataRow(null, 4096, false)]
    public void Partition_IsTheOneOfTheTable(int? start, int size, bool expected)
    {
        string root = Directory.CreateTempSubdirectory("melody-partition-").FullName;
        try
        {
            string device = Path.Combine(root, "vda2"), kernel = Directory.CreateDirectory(Path.Combine(root, "sys", "vda2")).FullName;
            if (start is not null) File.WriteAllText(Path.Combine(kernel, "start"), $"{start}\n");
            File.WriteAllText(Path.Combine(kernel, "size"), $"{size}\n");
            var partition = new GptPartitionRecord(2, GptDiskFormatter.LinuxFilesystemDataTypeGuid, Guid.NewGuid(), 2048, 2048 + 4096 - 1, 0, "MelodyData");
            Assert.IsFalse(BlockDeviceDiscovery.IsPartitionOf(device, partition, Path.Combine(root, "sys")), "There is no device file.");
            File.WriteAllText(device, "");
            Assert.AreEqual(expected, BlockDeviceDiscovery.IsPartitionOf(device, partition, Path.Combine(root, "sys")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void FileSystem_IsKnownOrTheReadFails()
    {
        string path = Path.GetTempFileName();
        try
        {
            var data = new byte[4096];
            File.WriteAllBytes(path, data);
            Assert.IsFalse(BlockDeviceDiscovery.HasExt4Superblock(path));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1024 + 0x38), 0xEF53);
            File.WriteAllBytes(path, data);
            Assert.IsTrue(BlockDeviceDiscovery.HasExt4Superblock(path));

            // A disk that cannot be read is not a blank one.
            File.WriteAllBytes(path, data[..1024]);
            Assert.ThrowsExactly<EndOfStreamException>(() => BlockDeviceDiscovery.HasExt4Superblock(path));
        }
        finally { File.Delete(path); }
        Assert.ThrowsExactly<FileNotFoundException>(() => BlockDeviceDiscovery.HasExt4Superblock(path));
    }

    [TestMethod]
    public void GptDiskFormatter_RejectsDamagedBackupArrayAndShortPrimaryReads()
    {
        using var disk = new MemoryStream();
        disk.SetLength(136L << 20);
        GptDiskFormatter.Format(disk, disk.Length);
        disk.Position = disk.Length - 1024;
        disk.WriteByte(0xff);
        var inspection = GptDiskFormatter.Inspect(disk, disk.Length);
        Assert.IsTrue(inspection.PrimaryHeaderValid);
        Assert.IsFalse(inspection.BackupHeaderValid);
        using var shortDisk = new MemoryStream(new byte[1024]);
        Assert.AreNotEqual(DiskPartitionTableKind.Blank, GptDiskFormatter.Inspect(shortDisk, disk.Length).Kind);
    }

    [TestMethod]
    public void GptDiskFormatter_RejectsAmbiguousPartitionIdentitiesBeforeWriting()
    {
        using var disk = new MemoryStream();
        var id = Guid.NewGuid();
        foreach (var options in new GptLayoutOptions[]
        {
            new() { DiskGuid = Guid.Empty },
            new() { EspPartitionGuid = id, DataPartitionGuid = id },
            new() { DataPartitionName = "MelodyEFI" },
            new() { DataPartitionName = new string('x', 36) },
        })
            Assert.ThrowsExactly<ArgumentException>(() => GptDiskFormatter.Format(disk, 160L << 20, options));
        Assert.AreEqual(0L, disk.Length);
    }

    [TestMethod]
    public void GptDiskFormatter_Inspect_AcceptsFlashedImageOnLargerPhysicalUsbDriveAndRejectsTruncated()
    {
        // Build a real standalone UEFI GPT image, then simulate flashing it onto a larger
        // USB key (with stale leftover GPT bytes at the end of the physical stick).
        using var image = new MemoryStream();
        var built = DiskImageBuilder.BuildToStream(image, CreateStandaloneDiskOptions());

        // 1) Oversized medium (+64 MiB trailing capacity with stale "EFI PART" garbage at end of stick)
        long largerUsbSize = built.TotalSizeBytes + (64L << 20);
        image.SetLength(largerUsbSize);
        image.Position = largerUsbSize - 512;
        image.Write("EFI PARTstale-old-usb-backup"u8);

        var oversized = GptDiskFormatter.Inspect(image, largerUsbSize);
        Assert.AreEqual(DiskPartitionTableKind.Gpt, oversized.Kind);
        Assert.IsTrue(oversized.PrimaryHeaderValid, "Primary GPT should be valid when flashed to a larger USB stick.");
        Assert.IsTrue(oversized.BackupHeaderValid, "Image backup GPT at Primary.AlternateLBA should still validate.");
        Assert.IsTrue(oversized.HasStandaloneMelodyOsLayout);
        Assert.IsTrue(oversized.HasMelodyLayout);
        Assert.AreEqual(4, oversized.MelodyDataPartition?.PartitionNumber);

        // 2) Truncated medium (smaller than Primary.AlternateLBA) must still be rejected
        long truncatedSize = built.TotalSizeBytes - (2L << 20);
        var truncated = GptDiskFormatter.Inspect(image, truncatedSize);
        Assert.AreEqual(DiskPartitionTableKind.Gpt, truncated.Kind);
        Assert.IsFalse(truncated.PrimaryHeaderValid, "Truncated GPT image must be rejected.");
        Assert.IsFalse(truncated.HasMelodyLayout);
    }

    [TestMethod]
    public void GptDiskFormatter_Inspect_FindsADamagedTableByItsProtectiveMbr()
    {
        // The copy of the table is in the middle of the larger disk, so nothing else is left of it.
        using var image = new MemoryStream();
        DiskImageBuilder.BuildToStream(image, CreateStandaloneDiskOptions());
        image.SetLength(image.Length + (64L << 20));
        image.Position = 512;
        image.WriteByte(0);

        GptInspectionResult inspection = GptDiskFormatter.Inspect(image, image.Length);
        Assert.AreEqual(DiskPartitionTableKind.Gpt, inspection.Kind);
        Assert.IsFalse(inspection.PrimaryHeaderValid || inspection.BackupHeaderValid);
        Assert.IsNull(inspection.DiskGuid);
    }

    [TestMethod]
    public void BootConfig_ParsesInstallTargetAndForceFlags()
    {
        BootConfig cfg = BootConfig.Parse("console=ttyS0 melody.install=/dev/vda melody.install_force=1");
        Assert.AreEqual("/dev/vda", cfg.InstallTarget);
        Assert.IsTrue(cfg.InstallForce);

        BootConfig autoCfg = BootConfig.Parse("melody.install=auto");
        Assert.AreEqual("auto", autoCfg.InstallTarget);
        Assert.IsFalse(autoCfg.InstallForce);
    }

    private static DiskImageBuildOptions CreateStandaloneDiskOptions()
    {
        var os = new byte[4096];
        return new DiskImageBuildOptions
        {
            EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes,
            EfiLoaderBytes = [1],
            KernelBytes = [2],
            InitramfsBytes = [3],
            OsPartitionImageStream = new MemoryStream(os),
            OsPartitionSizeBytes = 1 << 20,
            BlankDataPartitionSizeBytes = GptLayoutOptions.MinimumDataSizeBytes,
            ImageInfo = new SystemImageInfo(1, "0.1.0", "dev-1", "x64", "quiet", SystemImageFile.FromBytes(os), SystemImageFile.FromBytes([2]), SystemImageFile.FromBytes([3])),
        };
    }
}
