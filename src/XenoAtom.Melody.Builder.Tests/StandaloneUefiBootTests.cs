// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;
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
        Assert.IsTrue(x64Args.Contains("-mno-red-zone"));
        Assert.IsFalse(arm64Args.Contains("-mno-red-zone"));
        Assert.IsTrue(arm64Args.Contains("-ffixed-x18"));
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
            byte[] x64Loader = await File.ReadAllBytesAsync(x64Out);
            NativeUefiBootBuilder.ValidateEfiStub(x64Loader, TargetArchitecture.X64);
            Assert.ThrowsExactly<InvalidDataException>(() => NativeUefiBootBuilder.ValidateEfiStub(x64Loader, TargetArchitecture.Arm64));
            Assert.ThrowsExactly<InvalidDataException>(() => NativeUefiBootBuilder.ValidateEfiStub([1, 2, 3], TargetArchitecture.X64));

            byte[] original = x64Loader;
            var rebuilt = await NativeUefiBootBuilder.BuildAsync(new NativeUefiBootBuildOptions
            {
                SourceDirectory = sourceDir, OutputFilePath = x64Out, ZigExecutablePath = zig,
            });
            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(rebuilt.OutputFilePath));
            Assert.AreEqual(1, Directory.GetFiles(tempDir).Length);

            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(0x3c));
            byte[] changed = (byte[])original.Clone();
            changed[peOffset + 22] |= 1; // IMAGE_FILE_RELOCS_STRIPPED
            Assert.IsFalse(NativeUefiBootBuilder.AuditUefiBinary(changed, TargetArchitecture.X64).IsValid);
            changed = (byte[])original.Clone();
            using var reader = new PEReader(new MemoryStream(original));
            int reloc = reader.PEHeaders.SectionHeaders.Single(s => s.Name == ".reloc").PointerToRawData;
            changed.AsSpan(reloc + 8, 4).Clear(); // padding only, no callback fixup
            Assert.IsFalse(NativeUefiBootBuilder.AuditUefiBinary(changed, TargetArchitecture.X64).IsValid);
            changed = (byte[])original.Clone();
            int dataRva = reader.PEHeaders.SectionHeaders.Single(s => s.Name == ".data").VirtualAddress;
            BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(peOffset + 24 + 16), dataRva);
            Assert.IsFalse(NativeUefiBootBuilder.AuditUefiBinary(changed, TargetArchitecture.X64).IsValid);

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
    public async Task NativeUefiBootBuilder_ExercisesConfigAndInitrdProtocol_WhenZigAvailable()
    {
        var root = FindRepoRoot();
        var zig = NativeShimBuilder.FindZigExecutable(cacheToolsDirectory: Path.Combine(root, ".melody-cache", "tools"));
        if (zig is null) Assert.Inconclusive("Zig toolchain is not cached or on PATH in this environment.");

        var dir = Directory.CreateTempSubdirectory("melody-boot-test-");
        try
        {
            string exe = Path.Combine(dir.FullName, OperatingSystem.IsWindows() ? "test.exe" : "test");
            var compile = new ProcessStartInfo(zig)
            {
                UseShellExecute = false, RedirectStandardError = true, WorkingDirectory = dir.FullName,
                ArgumentList = { "cc", "-fshort-wchar", "-fno-builtin", "-O2", "-o", exe,
                    Path.Combine(root, "src", "native", "melody_boot", "tests", "test_boot.c") },
            };
            using var compiler = Process.Start(compile)!;
            var diagnostics = await compiler.StandardError.ReadToEndAsync();
            await compiler.WaitForExitAsync();
            Assert.AreEqual(0, compiler.ExitCode, diagnostics);

            using var test = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = dir.FullName })!;
            await test.WaitForExitAsync();
            Assert.AreEqual(0, test.ExitCode, $"Native regression failed at test_boot.c:{test.ExitCode}.");
        }
        finally { dir.Delete(recursive: true); }
    }

    [TestMethod]
    public void DiskImageBuilder_CreatesStandaloneLayout_EspErofsAndBlankData()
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

        using var diskStream = new MemoryStream();
        var options = DiskImageBuilderTests.CreateStandaloneOptions(erofsStream.ToArray());
        options.ImageInfo = options.ImageInfo! with { CommandLine = "console=ttyS0 rdinit=/init melody.os=auto melody.install=auto" };
        var result = DiskImageBuilder.BuildToStream(diskStream, options);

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
        Assert.AreEqual((uint)(diskStream.Length / 512 - 1), BinaryPrimitives.ReadUInt32LittleEndian(lba0.AsSpan(458)));
        int cylinder = lba0[453] | ((lba0[452] & 0xc0) << 2);
        Assert.AreEqual(diskStream.Length / 512 - 1, (cylinder * 255L + lba0[451]) * 63 + (lba0[452] & 63) - 1);
        Assert.AreEqual((byte)0x55, lba0[510]);
        Assert.AreEqual((byte)0xAA, lba0[511]);

        // Inspect via DiscUtils GPT + FAT32
        diskStream.Position = 0;
        using var disk = new DiscUtils.Raw.Disk(diskStream, Ownership.None);
        var gpt = new GuidPartitionTable(disk);
        Assert.AreEqual(4, gpt.Partitions.Count);
        var osPartition = (GuidPartitionInfo)gpt.Partitions[1];
        Assert.AreEqual("MelodyOS-A", osPartition.Name);
        Assert.AreEqual(DiskImageBuildOptions.LinuxRootX64Guid, osPartition.GuidType);
        Assert.AreNotEqual(0L, osPartition.Attributes & (1L << 60));

        using var espStream = disk.Partitions[0].Open();
        using var fat = new FatFileSystem(espStream, Ownership.None);
        Assert.IsTrue(fat.FileExists(@"EFI\BOOT\BOOTX64.EFI"));
        using (var cfgReader = new StreamReader(fat.OpenFile(@"melody\a\boot.cfg", FileMode.Open, FileAccess.Read)))
        {
            StringAssert.Contains(cfgReader.ReadToEnd(), "melody.os=auto melody.install=auto");
        }

        // Verify Partition 2 starts with valid EROFS magic at offset 1024
        long osOffset = result.OsPartitionFirstSector.Value * 512L;
        diskStream.Position = osOffset + ErofsImageBuilder.SuperblockOffset;
        Span<byte> magicBuf = stackalloc byte[4];
        diskStream.ReadExactly(magicBuf);
        Assert.AreEqual(ErofsImageBuilder.SuperblockMagic, BinaryPrimitives.ReadUInt32LittleEndian(magicBuf));

        // Verify the data partition is zeroed blank space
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
            var armCode = Path.Combine(shareDir, "edk2-aarch64-code.fd");
            var armVars = Path.Combine(shareDir, "edk2-aarch64-vars.fd");
            using (var flash = File.Create(armCode)) flash.SetLength(64L << 20);
            using (var flash = File.Create(armVars)) flash.SetLength(64L << 20);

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
            Assert.AreEqual(armVars, QemuFirmwareLocator.FindFirmware(
                TargetArchitecture.Arm64, HostPlatform.MacOS, explicitCodePath: armCode)?.VarsTemplatePath);
            Assert.ThrowsExactly<ArgumentException>(() => QemuFirmwareLocator.FindFirmware(
                TargetArchitecture.Arm64, HostPlatform.Linux, explicitVarsPath: armVars));
            File.WriteAllBytes(armVars, [0]);
            Assert.ThrowsExactly<InvalidDataException>(() => QemuFirmwareLocator.FindFirmware(
                TargetArchitecture.Arm64, HostPlatform.Linux, explicitCodePath: armCode, explicitVarsPath: armVars));

            File.WriteAllText(varsPath, "KEEP");
            QemuFirmwareLocator.PreparePerVmVars(x64Fw, vmDir, resetBlankNvram: false);
            Assert.AreEqual("KEEP", File.ReadAllText(varsPath));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                QemuFirmwareLocator.PreparePerVmVars(x64Fw with { VarsTemplatePath = varsPath }, vmDir));
            File.Delete(Path.Combine(shareDir, "edk2-i386-vars.fd"));
            File.WriteAllBytes(Path.Combine(shareDir, "OVMF_CODE.fd"), [1]);
            File.WriteAllBytes(Path.Combine(shareDir, "OVMF_VARS.fd"), [2]);
            StringAssert.EndsWith(QemuFirmwareLocator.FindFirmware(
                TargetArchitecture.X64, HostPlatform.Linux, fakeQemu)!.CodePath, "OVMF_CODE.fd");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void DiskImageBuilder_RejectsInvalidConfigAndPartitionNamesBeforeModifyingOutput()
    {
        using var output = new MemoryStream();
        var options = new DiskImageBuildOptions { EfiLoaderBytes = [1] };
        SystemImageInfo info = DiskImageBuilderTests.CreateStandaloneOptions([1]).ImageInfo!;
        foreach (string value in new[] { "é", "line\0break", "line\nbreak", new string('x', 2048) })
        {
            options.ImageInfo = info with { CommandLine = value };
            Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(output, options));
        }

        options.ImageInfo = null;
        foreach (string path in new[] { "/" + new string('i', 255), "/melody/A/BOOT.CFG", "/melody/Default" })
        {
            options.ExtraEspFiles[path] = [42];
            Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(output, options));
            options.ExtraEspFiles.Clear();
        }
        options.BlankDataPartitionSizeBytes = 1L << 20;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => DiskImageBuilder.BuildToStream(output, options));
        options.BlankDataPartitionSizeBytes = 128L << 20;
        foreach (string value in new[] { "MelodyOS-A", "MelodyEFI", "x\0y", " ", new string('x', 36) })
        {
            options.DataPartitionName = value;
            Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(output, options));
        }
        options.DataPartitionName = "MelodyData";
        options.EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes;
        options.InitramfsBytes = new byte[options.EspSizeBytes - 512];
        Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(output, options));
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task DevUefi_DoesNotReplaceExistingDiskAndValidatesNoBuildOptions()
    {
        string dir = Directory.CreateTempSubdirectory("melody-dev-uefi-").FullName;
        try
        {
            string path = Path.Combine(dir, "melody-uefi.img");
            var disk = DiskImageBuilderTests.CreateStandaloneOptions([1]);
            disk.Architecture = TargetArchitecture.Arm64;
            disk.BlankDataPartitionSizeBytes = 0;
            DiskImageBuilder.BuildToFile(path, disk);
            var options = new MelodyDevOptions
            {
                LockPath = "", CacheDirectory = dir, OutputDirectory = dir, UseUefiDiskBoot = true,
            };
            Assert.ThrowsExactly<IOException>(() => MelodyDevOrchestrator.ResolveUefiDiskPath(options, forBuild: true));
            options.DiskImagePath = path;
            Assert.ThrowsExactly<IOException>(() => MelodyDevOrchestrator.ResolveUefiDiskPath(options, forBuild: true));
            Assert.ThrowsExactly<IOException>(() => DiskImageBuilder.BuildToFile(path,
                new DiskImageBuildOptions { EfiLoaderBytes = [9] }, overwrite: false));
            Assert.AreEqual(1, Directory.GetFiles(dir).Length);
            int Run(params string[] args) => Program.Main(["--arch", "aarch64", "dev", "--out", dir,
                "--uefi", "--no-run", "--no-build", .. args]).GetAwaiter().GetResult();
            Assert.AreEqual(0, Run());
            Assert.AreEqual(0, await Program.Main(["dev", "--arch", "aarch64", "--uefi", "--disk", path, "--no-run", "--no-build"]));
            Assert.AreNotEqual(0, await Program.Main(["build", "--uefi", "--help"]));
            Assert.AreEqual(1, Run("--persistent"));
            Assert.AreEqual(1, Run("--disk-size", "256"));
            Assert.AreEqual(1, Run("--firmware-vars", path));
            Assert.AreEqual(1, await Program.Main(["--arch", "x86_64", "dev", "--out", dir,
                "--uefi", "--no-run", "--no-build"]));
            Assert.AreEqual(1, await Program.Main(["dev", "--out", dir, "--no-run", "--no-build", "--firmware-code", path]));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [TestMethod]
    [DataRow(TargetArchitecture.Arm64)]
    [DataRow(TargetArchitecture.X64)]
    public void QemuProfileBuilder_StandaloneDiskHasBootPriorityAndNoKernelFlags(TargetArchitecture arch)
    {
        var args = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = arch, HostPlatform = HostPlatform.Linux, Accelerator = QemuAccelerator.Tcg,
            DiskImagePath = "disk.img", FirmwareCodePath = "code.fd", FirmwareVarsPath = "vars.fd",
            VmStateDirectory = Path.GetTempPath(),
        }).Arguments;
        Assert.AreEqual(2, args.Count(a => a.StartsWith("if=pflash,", StringComparison.Ordinal)));
        Assert.IsTrue(args.Contains("virtio-blk-pci,drive=disk0,bootindex=1"));
        Assert.IsTrue(args.Contains("-serial"));
        Assert.IsFalse(args.Any(a => a is "-kernel" or "-initrd" or "-append"));
    }

    [TestMethod]
    public async Task BareMetalUsb_CommandLineAndCliValidation()
    {
        var x64Usb = new MelodyDevOptions
        {
            LockPath = "", CacheDirectory = "", OutputDirectory = Path.GetTempPath(),
            TargetArchitecture = TargetArchitecture.X64,
            UseUefiDiskBoot = true,
            StandardMode = true,
            Persistent = true,
            IncludeUefiDataPartition = true,
            OutputDiskFileName = "melody-usb-x86_64.img",
        };
        var x64Cmd = MelodyDevOrchestrator.BuildStandaloneUefiCommandLine(x64Usb);
        Assert.AreEqual("console=ttyS0,115200 rdinit=/init panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1 loglevel=3 melody.mode=standard melody.os=auto melody.install=auto", x64Cmd);

        var arm64StatelessUsb = new MelodyDevOptions
        {
            LockPath = "", CacheDirectory = "", OutputDirectory = Path.GetTempPath(),
            TargetArchitecture = TargetArchitecture.Arm64,
            UseUefiDiskBoot = true,
            StandardMode = true,
            Persistent = false,
            IncludeUefiDataPartition = false,
            DiskImagePath = Path.Combine(Path.GetTempPath(), "custom-stateless.img"),
        };
        var arm64Cmd = MelodyDevOrchestrator.BuildStandaloneUefiCommandLine(arm64StatelessUsb);
        Assert.AreEqual("console=ttyAMA0,115200 rdinit=/init panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1 loglevel=3 melody.mode=standard melody.os=auto", arm64Cmd);
        Assert.IsFalse(MelodyDevOrchestrator.ShouldIncludeUefiDataPartition(arm64StatelessUsb));

        // An image for no disk in particular finds the data on the one that gets it with an update.
        var image = new MelodyDevOptions { LockPath = "", CacheDirectory = "", OutputDirectory = Path.GetTempPath() };
        StringAssert.EndsWith(MelodyDevOrchestrator.BuildStandaloneUefiCommandLine(image), " melody.os=auto melody.install=auto");

        Assert.AreEqual(0, await Program.Main(["usb", "--help"]));
        Assert.AreEqual(1, await Program.Main(["usb", "--stateless", "--disk-size", "256"]));
        Assert.AreEqual(1, await Program.Main(["usb", "--no-build"]));
        Assert.AreEqual(1, await Program.Main(["usb", "--pairing", "missing.json", "--test-qemu"]));
        Assert.AreEqual(1, await Program.Main(["usb", "--pairing", "missing.json", "--stateless"]));
        Assert.AreEqual(1, await Program.Main(["usb", "--pairing", "missing.json"]));
    }

    [TestMethod]
    public void Stick_HasAPartitionThatWindowsShows_WithTheSettingsAndThePairingOfTheMachine()
    {
        PairingFile pairing = PairingFile.Create("lab-pc", new string('0', 64));
        foreach (PairingFile? given in (PairingFile?[])[pairing, null])
        {
            var options = DiskImageBuilderTests.CreateStandaloneOptions(new byte[4096]);
            UsbStick.Configure(options, given);
            using var stream = new MemoryStream();
            DiskImageBuilder.BuildToStream(stream, options);

            GptInspectionResult inspection = GptDiskFormatter.Inspect(stream, stream.Length);
            Assert.AreEqual(GptDiskFormatter.BasicDataTypeGuid, inspection.Partitions[0].TypeGuid);
            Assert.IsTrue(inspection.HasStandaloneMelodyOsLayout && inspection.HasMelodyLayout);
            Assert.AreEqual(given is not null, options.IsPrivate);

            using var disk = new DiscUtils.Raw.Disk(stream, Ownership.None);
            using var partition = disk.Partitions[0].Open();
            using var fat = new FatFileSystem(partition, Ownership.None);
            using (var settings = new StreamReader(fat.OpenFile(@"melody\machine.cfg", FileMode.Open, FileAccess.Read)))
                Assert.AreEqual("cmdline=console=tty0\n", settings.ReadToEnd(), "The name is in the pairing, so that the settings of the machine can have another one.");
            Assert.AreEqual(given is not null, fat.FileExists(@"melody\pairing.json"));
            if (given is null) continue;
            using var file = fat.OpenFile(@"melody\pairing.json", FileMode.Open, FileAccess.Read);
            var content = new byte[file.Length];
            file.ReadExactly(content);
            Assert.AreEqual(pairing.GetMachineKeyHash(), PairingFile.Parse(content).GetMachineKeyHash());
        }
    }

    [TestMethod]
    public void PrivateStickImage_DoesNotInheritReadAccessFromItsFolder()
    {
        var folder = Directory.CreateTempSubdirectory("melody-private-stick-");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                DirectorySecurity security = folder.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                folder.SetAccessControl(security);
            }

            var options = DiskImageBuilderTests.CreateStandaloneOptions(new byte[4096]);
            options.IsPrivate = true;
            string path = Path.Combine(folder.FullName, "stick.img");
            DiskImageBuilder.BuildToFile(path, options);

            if (OperatingSystem.IsWindows())
            {
                using WindowsIdentity user = WindowsIdentity.GetCurrent();
                FileSecurity security = new FileInfo(path).GetAccessControl();
                Assert.IsTrue(security.AreAccessRulesProtected, "The image contains a machine key and must not inherit the folder's readers.");
                FileSystemAccessRule[] rules = [.. security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()];
                Assert.AreEqual(user.User, rules.Single().IdentityReference);
            }
            else
            {
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    internal static string FindRepoRoot()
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
