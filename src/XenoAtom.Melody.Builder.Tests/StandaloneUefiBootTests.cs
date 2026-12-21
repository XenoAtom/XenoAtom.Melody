// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Erofs;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class StandaloneUefiBootTests
{
    [TestMethod]
    public void NativeUefiBootBuilder_BuildCompileArguments_TargetsX64AndArm64Uefi()
    {
        var x64Args = NativeUefiBootBuilder.BuildCompileArguments(["melody_boot.c"], "BOOTX64.EFI", TargetArchitecture.X64);
        Assert.AreEqual("cc", x64Args[0]);
        CollectionAssert.Contains(x64Args as System.Collections.ICollection, "x86_64-uefi");
        CollectionAssert.Contains(x64Args as System.Collections.ICollection, "-ffreestanding");
        CollectionAssert.Contains(x64Args as System.Collections.ICollection, "-nostdlib");
        CollectionAssert.Contains(x64Args as System.Collections.ICollection, "-fshort-wchar");

        var arm64Args = NativeUefiBootBuilder.BuildCompileArguments(["melody_boot.c"], "BOOTAA64.EFI", TargetArchitecture.Arm64);
        CollectionAssert.Contains(arm64Args as System.Collections.ICollection, "aarch64-uefi");
    }

    [TestMethod]
    public void NativeUefiBootBuilder_AuditUefiBinary_RejectsInvalidBytes()
    {
        var audit = NativeUefiBootBuilder.AuditUefiBinary("NOT_A_PE_BINARY"u8.ToArray(), TargetArchitecture.X64);
        Assert.IsFalse(audit.IsValid);
        Assert.IsTrue(audit.Violations.Count > 0);
    }

    [TestMethod]
    public async Task NativeUefiBootBuilder_CrossCompilesAndAuditsX64AndArm64_WhenZigAvailable()
    {
        var repoRoot = FindRepoRoot();
        var sourceDir = Path.Combine(repoRoot, "src", "native", "melody_boot");
        var cacheToolsDir = Path.Combine(repoRoot, ".melody-cache", "tools");
        var zig = NativeShimBuilder.FindZigExecutable(cacheToolsDirectory: cacheToolsDir);
        if (zig is null)
        {
            Assert.Inconclusive("Zig toolchain is not cached or on PATH in this environment.");
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "melody-uefi-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var x64Out = Path.Combine(tempDir, "BOOTX64.EFI");
            var x64Result = await NativeUefiBootBuilder.BuildAsync(new NativeUefiBootBuildOptions
            {
                SourceDirectory = sourceDir,
                OutputFilePath = x64Out,
                TargetArchitecture = TargetArchitecture.X64,
                ZigExecutablePath = zig,
                VerifyPeAudit = true,
            });
            Assert.IsNotNull(x64Result.PeAudit);
            Assert.IsTrue(x64Result.PeAudit.IsValid);
            Assert.AreEqual(Machine.Amd64, x64Result.PeAudit.Machine);
            Assert.AreEqual(Subsystem.EfiApplication, x64Result.PeAudit.Subsystem);
            Assert.AreEqual(0, x64Result.PeAudit.ImportCount);

            // Wrong-architecture audit must fail
            var wrongArchAudit = NativeUefiBootBuilder.AuditUefiBinary(await File.ReadAllBytesAsync(x64Out), TargetArchitecture.Arm64);
            Assert.IsFalse(wrongArchAudit.IsValid);

            var arm64Out = Path.Combine(tempDir, "BOOTAA64.EFI");
            var arm64Result = await NativeUefiBootBuilder.BuildAsync(new NativeUefiBootBuildOptions
            {
                SourceDirectory = sourceDir,
                OutputFilePath = arm64Out,
                TargetArchitecture = TargetArchitecture.Arm64,
                ZigExecutablePath = zig,
                VerifyPeAudit = true,
            });
            Assert.IsNotNull(arm64Result.PeAudit);
            Assert.IsTrue(arm64Result.PeAudit.IsValid);
            Assert.AreEqual(Machine.Arm64, arm64Result.PeAudit.Machine);
            Assert.AreEqual(Subsystem.EfiApplication, arm64Result.PeAudit.Subsystem);
            Assert.AreEqual(0, arm64Result.PeAudit.ImportCount);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void DiskImageBuilder_CreatesThreePartitionStandaloneLayout_EspErofsAndBlankData()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/usr/hello.txt", new UnixFileContent("melody-os"u8.ToArray()), createIntermediateDirectories: true);
        using var erofsStream = new MemoryStream();
        ErofsImageBuilder.WriteTo(fs, erofsStream, new ErofsBuildOptions
        {
            VolumeName = "melody-os",
            NormalizedTimestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            NormalizeOwnershipToRoot = true,
        });
        erofsStream.Position = 0;

        using var diskStream = new MemoryStream();
        var result = DiskImageBuilder.BuildToStream(diskStream, new DiskImageBuildOptions
        {
            Architecture = TargetArchitecture.X64,
            EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes,
            EfiLoaderBytes = "MZ_FAKE_EFI"u8.ToArray(),
            KernelBytes = "FAKE_KERNEL"u8.ToArray(),
            InitramfsBytes = "FAKE_ZSTD_INITRD"u8.ToArray(),
            InitramfsEspPath = "/melody/initramfs.cpio.zst",
            KernelCommandLine = "console=ttyS0 rdinit=/init melody.os=auto melody.install=auto",
            OsPartitionImageStream = erofsStream,
            BlankDataPartitionSizeBytes = 2L * 1024L * 1024L,
        });

        Assert.IsTrue(result.HasOsPartition);
        Assert.IsTrue(result.OsPartitionFirstSector.HasValue);
        Assert.IsTrue(result.HasDataPartition);
        Assert.IsTrue(result.DataPartitionFirstSector.HasValue);
        Assert.IsGreaterThan(result.EspLastSector, result.OsPartitionFirstSector.Value);
        Assert.IsGreaterThan(result.OsPartitionLastSector!.Value, result.DataPartitionFirstSector.Value);

        // Verify UEFI 2.10 §5.2.3 Protective MBR at LBA 0 (OSType=0xEE, StartingLBA=1) so OVMF PartitionDxe accepts GPT.
        diskStream.Position = 0;
        byte[] lba0 = new byte[512];
        diskStream.ReadExactly(lba0);
        Assert.AreEqual((byte)0xEE, lba0[446 + 4]);
        Assert.AreEqual(1u, BinaryPrimitives.ReadUInt32LittleEndian(lba0.AsSpan(446 + 8, 4)));
        Assert.AreEqual((byte)0x55, lba0[510]);
        Assert.AreEqual((byte)0xAA, lba0[511]);

        // Inspect via DiscUtils GPT + FAT32
        diskStream.Position = 0;
        using var disk = new DiscUtils.Raw.Disk(diskStream, Ownership.None);
        var gpt = new GuidPartitionTable(disk);
        Assert.AreEqual(3, gpt.Partitions.Count);

        using var espStream = disk.Partitions[0].Open();
        using var fat = new FatFileSystem(espStream, Ownership.None);
        Assert.IsTrue(fat.FileExists(@"EFI\BOOT\BOOTX64.EFI"));
        Assert.IsTrue(fat.FileExists(@"EFI\BOOT\melody-boot.cfg"));
        Assert.IsTrue(fat.FileExists(@"melody\vmlinuz"));
        Assert.IsTrue(fat.FileExists(@"melody\initramfs.cpio.zst"));
        using (var cfgReader = new StreamReader(fat.OpenFile(@"EFI\BOOT\melody-boot.cfg", FileMode.Open, FileAccess.Read)))
        {
            var cfg = cfgReader.ReadToEnd();
            StringAssert.Contains(cfg, "kernel=/melody/vmlinuz");
            StringAssert.Contains(cfg, "initrd=/melody/initramfs.cpio.zst");
            StringAssert.Contains(cfg, "melody.os=auto melody.install=auto");
        }

        // Verify Partition 2 starts with valid EROFS magic at offset 1024
        long osOffset = result.OsPartitionFirstSector.Value * 512L;
        diskStream.Position = osOffset + ErofsImageBuilder.SuperblockOffset;
        Span<byte> magicBuf = stackalloc byte[4];
        diskStream.ReadExactly(magicBuf);
        Assert.AreEqual(ErofsImageBuilder.SuperblockMagic, BinaryPrimitives.ReadUInt32LittleEndian(magicBuf));

        // Verify Partition 3 is zeroed blank space
        long dataOffset = result.DataPartitionFirstSector.Value * 512L;
        diskStream.Position = dataOffset;
        byte[] lead = new byte[4096];
        diskStream.ReadExactly(lead);
        Assert.IsTrue(Array.TrueForAll(lead, static b => b == 0));
    }

    [TestMethod]
    public void QemuFirmwareLocator_FindsBundledEdk2PairsAndResetsBlankNvram()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "melody-fw-test-" + Guid.NewGuid().ToString("N")[..8]);
        var shareDir = Path.Combine(tempRoot, "share");
        var vmDir = Path.Combine(tempRoot, "vm");
        Directory.CreateDirectory(shareDir);
        try
        {
            var fakeQemu = Path.Combine(tempRoot, "qemu-system-x86_64.exe");
            File.WriteAllBytes(fakeQemu, []);
            File.WriteAllBytes(Path.Combine(shareDir, "edk2-x86_64-code.fd"), "CODE64"u8.ToArray());
            File.WriteAllBytes(Path.Combine(shareDir, "edk2-i386-vars.fd"), "BLANK_VARS"u8.ToArray());
            File.WriteAllBytes(Path.Combine(shareDir, "edk2-aarch64-code.fd"), "CODEAA64"u8.ToArray());
            File.WriteAllBytes(Path.Combine(shareDir, "edk2-aarch64-vars.fd"), "BLANK_AA64_VARS"u8.ToArray());

            var x64Fw = QemuFirmwareLocator.FindFirmware(TargetArchitecture.X64, HostPlatform.Windows, fakeQemu);
            Assert.IsNotNull(x64Fw);
            StringAssert.EndsWith(x64Fw.CodePath, "edk2-x86_64-code.fd");
            Assert.IsNotNull(x64Fw.VarsTemplatePath);
            StringAssert.EndsWith(x64Fw.VarsTemplatePath, "edk2-i386-vars.fd");

            var varsPath = QemuFirmwareLocator.PreparePerVmVars(x64Fw, vmDir, resetBlankNvram: true);
            Assert.IsNotNull(varsPath);
            Assert.AreEqual("BLANK_VARS", File.ReadAllText(varsPath));

            // Mutate NVRAM copy and ensure resetBlankNvram=true restores a clean template
            File.WriteAllText(varsPath, "DIRTY_VARS");
            QemuFirmwareLocator.PreparePerVmVars(x64Fw, vmDir, resetBlankNvram: true);
            Assert.AreEqual("BLANK_VARS", File.ReadAllText(varsPath));

            var armFw = QemuFirmwareLocator.FindFirmware(TargetArchitecture.Arm64, HostPlatform.Windows, fakeQemu);
            Assert.IsNotNull(armFw);
            StringAssert.EndsWith(armFw.CodePath, "edk2-aarch64-code.fd");
            StringAssert.EndsWith(armFw.VarsTemplatePath!, "edk2-aarch64-vars.fd");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "substrate.lock.json")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing substrate.lock.json.");
    }
}
