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
public sealed class StorageInstallerTests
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

            string table = BlockDeviceDiscovery.FormatDiskTable(disks);
            StringAssert.Contains(table, "vda");
            StringAssert.Contains(table, "512 MiB");
            StringAssert.Contains(table, "Blank");
        }
        finally
        {
            Directory.Delete(sysRoot, recursive: true);
            Directory.Delete(devRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task MelodyInstaller_RefusesNonBlankDiskWithoutOverwrite()
    {
        string tempDir = Directory.CreateTempSubdirectory("melody-inst-refuse-").FullName;
        try
        {
            string diskPath = Path.Combine(tempDir, "vda");
            using (var fs = File.Create(diskPath))
            {
                fs.SetLength(256L * 1024 * 1024);
                byte[] mbr = new byte[512];
                mbr[446 + 4] = 0x83;
                mbr[510] = 0x55;
                mbr[511] = 0xAA;
                fs.Write(mbr);
            }

            string fakeMke2fs = Path.Combine(tempDir, "mke2fs");
            File.WriteAllText(fakeMke2fs, string.Empty);

            var runner = new FakeInstallerCommandRunner();
            var platform = new FakeInstallerStoragePlatform(256L * 1024 * 1024);
            var installer = new MelodyInstaller(runner, platform);

            MelodyInstallResult res = await installer.InstallAsync(new MelodyInstallOptions
            {
                TargetDiskPath = diskPath,
                AllowOverwriteExisting = false,
                MountPoint = Path.Combine(tempDir, "mnt"),
                Mke2fsPath = fakeMke2fs,
            });

            Assert.IsFalse(res.Succeeded);
            StringAssert.Contains(res.Message, "Refusing to overwrite non-blank disk");
            Assert.AreEqual(0, runner.Invocations.Count, "No formatter should run when safety gate refuses.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task MelodyInstaller_DetachesFreshMountWhenSeedingFails()
    {
        string dir = Directory.CreateTempSubdirectory("melody-seed-failure-").FullName;
        try
        {
            const long diskSize = 256L << 20;
            string disk = Path.Combine(dir, "vda");
            using (var file = File.Create(disk)) file.SetLength(diskSize);
            string tool = Path.Combine(dir, "mkfs");
            File.WriteAllText(tool, "");
            string stage = Directory.CreateDirectory(Path.Combine(dir, "stage")).FullName;
            File.WriteAllText(Path.Combine(stage, "bin"), "conflicts with the bin directory");
            var platform = new FakeInstallerStoragePlatform(diskSize);
            var installer = new MelodyInstaller(new FakeInstallerCommandRunner(), platform);

            await Assert.ThrowsAsync<Exception>(() => installer.InstallAsync(new MelodyInstallOptions
            {
                TargetDiskPath = disk,
                MountPoint = Path.Combine(dir, "melody"),
                StageSourceDirectory = stage,
                Mke2fsPath = tool,
                MkfsFatPath = tool,
            }));
            Assert.IsTrue(platform.Detached);
            Assert.IsFalse(platform.Mounted);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [TestMethod]
    public async Task MelodyInstaller_BlankDisk_WritesGptInvokesFormattersDirectlyAndPopulatesMount()
    {
        string tempDir = Directory.CreateTempSubdirectory("melody-inst-ok-").FullName;
        try
        {
            const long diskSize = 256L * 1024 * 1024;
            string diskPath = Path.Combine(tempDir, "vda");
            using (var fs = File.Create(diskPath))
            {
                fs.SetLength(diskSize);
            }

            string fakeMke2fs = Path.Combine(tempDir, "mke2fs");
            string fakeMkfsFat = Path.Combine(tempDir, "mkfs.fat");
            File.WriteAllText(fakeMke2fs, string.Empty);
            File.WriteAllText(fakeMkfsFat, string.Empty);

            string stageDir = Path.Combine(tempDir, "stage");
            Directory.CreateDirectory(Path.Combine(stageDir, "bin", "gen-v1"));
            File.WriteAllText(Path.Combine(stageDir, "bin", "gen-v1", "XenoAtom.Melody.System.dll"), "demo-dll");
            Directory.CreateDirectory(Path.Combine(stageDir, "apps", "melody.demo"));
            File.WriteAllText(Path.Combine(stageDir, "apps", "melody.demo", "XenoAtom.Melody.DemoApp.dll"), "demo-app");
            File.WriteAllText(Path.Combine(stageDir, "apps", "melody.demo", "melody-app.json"), "{}");

            Directory.CreateDirectory(Path.Combine(stageDir, "log"));
            File.WriteAllText(Path.Combine(stageDir, "log", "system.db"), "live database");
            File.WriteAllText(Path.Combine(stageDir, "log", "system.db-wal"), "live WAL");
            Directory.CreateDirectory(Path.Combine(stageDir, "apps", "log"));

            string mountDir = Path.Combine(tempDir, "melody");
            var runner = new FakeInstallerCommandRunner();
            var platform = new FakeInstallerStoragePlatform(diskSize);
            var installer = new MelodyInstaller(runner, platform);

            MelodyInstallResult res = await installer.InstallAsync(new MelodyInstallOptions
            {
                TargetDiskPath = diskPath,
                AllowOverwriteExisting = false,
                MountPoint = mountDir,
                StageSourceDirectory = stageDir,
                Mke2fsPath = fakeMke2fs,
                MkfsFatPath = fakeMkfsFat,
            });

            Assert.IsTrue(res.Succeeded, res.Message);
            Assert.IsTrue(platform.ReReadCalled);
            Assert.IsTrue(platform.Mounted);
            Assert.IsTrue(platform.Synced);
            Assert.AreEqual(2, runner.Invocations.Count);

            // Direct invocation (zero /bin/sh)
            Assert.AreEqual(fakeMkfsFat, runner.Invocations[0].Executable);
            CollectionAssert.Contains(runner.Invocations[0].Arguments.ToList(), "-F");
            CollectionAssert.Contains(runner.Invocations[0].Arguments.ToList(), "32");
            CollectionAssert.Contains(runner.Invocations[0].Arguments.ToList(), diskPath + "1");

            Assert.AreEqual(fakeMke2fs, runner.Invocations[1].Executable);
            CollectionAssert.Contains(runner.Invocations[1].Arguments.ToList(), "-t");
            CollectionAssert.Contains(runner.Invocations[1].Arguments.ToList(), "ext4");
            CollectionAssert.Contains(runner.Invocations[1].Arguments.ToList(), "MelodyData");
            CollectionAssert.Contains(runner.Invocations[1].Arguments.ToList(), diskPath + "2");

            // Staged payload (/melody/bin + /melody/apps + /melody/shared) + install manifest written to mount
            Assert.IsTrue(File.Exists(Path.Combine(mountDir, "bin", "gen-v1", "XenoAtom.Melody.System.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(mountDir, "apps", "melody.demo", "XenoAtom.Melody.DemoApp.dll")));
            Assert.IsTrue(File.Exists(Path.Combine(mountDir, "apps", "melody.demo", "melody-app.json")));
            Assert.IsFalse(Directory.Exists(Path.Combine(mountDir, "log")));
            Assert.IsTrue(Directory.Exists(Path.Combine(mountDir, "apps", "log")));
            Assert.IsTrue(Directory.Exists(Path.Combine(mountDir, "shared")));
            string manifestPath = Path.Combine(mountDir, "config", "install-manifest.json");
            Assert.IsTrue(File.Exists(manifestPath));
            string manifest = File.ReadAllText(manifestPath);
            StringAssert.Contains(manifest, "\"dataFileSystem\": \"ext4\"");
            StringAssert.Contains(manifest, res.Layout!.DiskGuid.ToString("D"));

            // Resulting disk passes GPT inspection as Melody layout
            using var verifyStream = File.OpenRead(diskPath);
            GptInspectionResult inspect = GptDiskFormatter.Inspect(verifyStream, diskSize);
            Assert.AreEqual(DiskPartitionTableKind.Gpt, inspect.Kind);
            Assert.IsTrue(inspect.HasMelodyLayout);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void MelodyInstaller_SyncPersistentSharedFrameworks_PreservesExistingImmutableVersions()
    {
        string tempDir = Directory.CreateTempSubdirectory("melody-sync-fw-").FullName;
        try
        {
            string persistentShared = Path.Combine(tempDir, "persistent");
            string runtime1 = Path.Combine(tempDir, "runtime1");
            string runtime2 = Path.Combine(tempDir, "runtime2");

            string r1Fw = Path.Combine(runtime1, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gaaaaaaaa");
            Directory.CreateDirectory(r1Fw);
            File.WriteAllText(Path.Combine(r1Fw, "XenoAtom.Melody.dll"), "v1");

            MelodyInstaller.SyncPersistentSharedFrameworks(persistentShared, runtime1);
            Assert.AreEqual("v1", File.ReadAllText(Path.Combine(persistentShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gaaaaaaaa", "XenoAtom.Melody.dll")));

            string r2Fw = Path.Combine(runtime2, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gbbbbbbbb");
            Directory.CreateDirectory(r2Fw);
            File.WriteAllText(Path.Combine(r2Fw, "XenoAtom.Melody.dll"), "v2");

            MelodyInstaller.SyncPersistentSharedFrameworks(persistentShared, runtime2);
            // Both versions exist persistently AND runtime2 can reach v1 for rollback!
            Assert.AreEqual("v1", File.ReadAllText(Path.Combine(persistentShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gaaaaaaaa", "XenoAtom.Melody.dll")));
            Assert.AreEqual("v2", File.ReadAllText(Path.Combine(persistentShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gbbbbbbbb", "XenoAtom.Melody.dll")));
            Assert.AreEqual("v1", File.ReadAllText(Path.Combine(runtime2, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gaaaaaaaa", "XenoAtom.Melody.dll")));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task MelodyInstaller_FormatExistingDataPartition_FormatsBlankAndRefusesNonBlank()
    {
        string tempDir = Directory.CreateTempSubdirectory("melody-inst-part3-").FullName;
        try
        {
            string diskPath = Path.Combine(tempDir, "vda");
            string part4Path = Path.Combine(tempDir, "vda4");
            string fakeMke2fs = Path.Combine(tempDir, "mke2fs");
            string stageDir = Path.Combine(tempDir, "stage");
            string mountDir = Path.Combine(tempDir, "mnt");
            File.WriteAllText(fakeMke2fs, string.Empty);
            Directory.CreateDirectory(Path.Combine(stageDir, "bin", "gen-uefi"));
            File.WriteAllText(Path.Combine(stageDir, "bin", "gen-uefi", "boot-record.json"), "{}");

            // Exercise the real host GPT writer against the Stage 1 reader, not just a file named vda4.
            var disk = DiskImageBuilder.BuildToFile(diskPath, CreateStandaloneDiskOptions());
            GptInspectionResult inspection;
            using (var stream = File.OpenRead(diskPath))
            {
                inspection = GptDiskFormatter.Inspect(stream, stream.Length);
            }
            Assert.IsTrue(inspection.HasStandaloneMelodyOsLayout);
            Assert.IsTrue(inspection.BackupHeaderValid);
            Assert.AreEqual(4, inspection.MelodyDataPartition?.PartitionNumber);
            using (var partition = File.Create(part4Path))
            {
                partition.SetLength(GptLayoutOptions.MinimumDataSizeBytes);
            }
            Assert.IsTrue(MelodyInstaller.IsPartitionBlank(part4Path));
            Assert.IsFalse(MelodyInstaller.HasExt4Superblock(part4Path));

            var runner = new FakeInstallerCommandRunner();
            var platform = new FakeInstallerStoragePlatform(disk.TotalSizeBytes);
            var installer = new MelodyInstaller(runner, platform);

            var forced = await installer.InstallAsync(new MelodyInstallOptions
            {
                TargetDiskPath = diskPath, MountPoint = mountDir, StageSourceDirectory = stageDir,
                AllowOverwriteExisting = true, Mke2fsPath = fakeMke2fs,
            });
            Assert.IsFalse(forced.Succeeded, "Even a forced whole-disk recovery install must not destroy the copies of the system.");

            File.WriteAllBytes(diskPath + "2", new byte[16384]);
            var wrongPartition = await installer.FormatExistingDataPartitionAsync(
                diskPath, diskPath + "2", mountDir, stageDir, allowOverwrite: true, mke2fsPath: fakeMke2fs);
            Assert.IsFalse(wrongPartition.Succeeded);
            Assert.AreEqual(0, runner.Invocations.Count);

            MelodyInstallResult ok = await installer.FormatExistingDataPartitionAsync(
                diskPath,
                part4Path,
                mountDir,
                stageDir,
                allowOverwrite: false,
                mke2fsPath: fakeMke2fs);

            Assert.IsTrue(ok.Succeeded, ok.Message);
            Assert.AreEqual(1, runner.Invocations.Count);
            Assert.AreEqual(fakeMke2fs, runner.Invocations[0].Executable);
            Assert.IsTrue(platform.Mounted);
            Assert.IsTrue(platform.Synced);
            Assert.IsFalse(platform.ReReadCalled, "Must not modify GPT when formatting an existing MelodyData partition.");
            Assert.IsTrue(File.Exists(Path.Combine(mountDir, "bin", "gen-uefi", "boot-record.json")));

            string manifest = File.ReadAllText(Path.Combine(mountDir, "config", "install-manifest.json"));
            StringAssert.Contains(manifest, inspection.DiskGuid!.Value.ToString("D"));
            StringAssert.Contains(manifest, inspection.MelodyDataPartition!.UniqueGuid.ToString("D"));
            StringAssert.Contains(manifest, "vda4");

            // A valid prefix is not enough for a destructive operation: require the declared size.
            File.WriteAllBytes(part4Path, new byte[16384]);
            Assert.IsFalse((await installer.FormatExistingDataPartitionAsync(
                diskPath, part4Path, mountDir, stageDir, mke2fsPath: fakeMke2fs)).Succeeded);
            Assert.AreEqual(1, runner.Invocations.Count);

            // Write ext4 superblock magic (0xEF53 at offset 1024 + 0x38 = 1080) and confirm safety gate refuses overwrite
            byte[] ext4Buf = new byte[4096];
            ext4Buf[1024 + 0x38] = 0x53;
            ext4Buf[1024 + 0x39] = 0xEF;
            File.WriteAllBytes(part4Path, ext4Buf);
            Assert.IsTrue(MelodyInstaller.HasExt4Superblock(part4Path));
            Assert.IsFalse(MelodyInstaller.IsPartitionBlank(part4Path));

            MelodyInstallResult refused = await installer.FormatExistingDataPartitionAsync(
                diskPath,
                part4Path,
                mountDir,
                stageDir,
                allowOverwrite: false,
                mke2fsPath: fakeMke2fs);
            Assert.IsFalse(refused.Succeeded);
            StringAssert.Contains(refused.Message, "Refusing to format non-blank partition");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task Installer_RefusesUndersizedDirectDiskBeforeWritingGpt()
    {
        string path = Path.GetTempFileName();
        try
        {
            var runner = new FakeInstallerCommandRunner();
            var installer = new MelodyInstaller(runner, new FakeInstallerStoragePlatform(128L << 20));
            var result = await installer.InstallAsync(new MelodyInstallOptions
            {
                TargetDiskPath = path, Mke2fsPath = path, AllowOverwriteExisting = true, StageSourceDirectory = null,
            });
            Assert.IsFalse(result.Succeeded);
            StringAssert.Contains(result.Message, "130 MiB");
            Assert.AreEqual(0L, new FileInfo(path).Length);
            Assert.AreEqual(0, runner.Invocations.Count);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void BlankPartitionProbe_RejectsShortReadsAndDataBeyondPrefix()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[7]);
            Assert.IsFalse(MelodyInstaller.IsPartitionBlank(path));
            using (var stream = File.OpenWrite(path))
            {
                stream.Position = 2 * 1024 * 1024;
                stream.WriteByte(42);
            }
            Assert.IsFalse(MelodyInstaller.IsPartitionBlank(path));
        }
        finally { File.Delete(path); }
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
            ImageInfo = new SystemImageInfo(1, "0.1.0", "dev-1", "x64", SystemImageFile.FromBytes(os), SystemImageFile.FromBytes([2]), SystemImageFile.FromBytes([3])),
        };
    }

    private sealed class FakeInstallerCommandRunner : IInstallerCommandRunner
    {
        public List<(string Executable, IReadOnlyList<string> Arguments)> Invocations { get; } = new();
        public int ExitCode { get; set; }

        public Task<(int ExitCode, string Output)> RunAsync(string executablePath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Invocations.Add((executablePath, arguments));
            return Task.FromResult((ExitCode, ExitCode == 0 ? "ok" : "error"));
        }
    }

    private sealed class FakeInstallerStoragePlatform : IInstallerStoragePlatform
    {
        private readonly long _diskSize;

        public FakeInstallerStoragePlatform(long diskSize) => _diskSize = diskSize;

        public bool ReReadCalled { get; private set; }
        public bool Mounted { get; private set; }
        public bool Synced { get; private set; }

        public long GetDiskSizeBytes(string diskPath) => _diskSize;

        public void ReReadPartitions(string diskPath) => ReReadCalled = true;

        public Task<bool> WaitForPartitionNodesAsync(IReadOnlyList<string> partitionPaths, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public bool MountExt4(string devicePath, string mountPoint, out string? error)
        {
            Directory.CreateDirectory(mountPoint);
            Mounted = true;
            error = null;
            return true;
        }

        public bool Detached { get; private set; }

        public void DetachMount(string mountPoint)
        {
            Detached = true;
            Mounted = false;
        }

        public void SyncMount(string mountPoint) => Synced = true;
    }
}
