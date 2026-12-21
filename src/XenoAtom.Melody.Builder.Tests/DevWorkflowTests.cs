// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class DevWorkflowTests
{
    [TestMethod]
    public void NativeAotCrossBuilder_WrapperSourceTargetsDynamicMuslForX64AndArm64()
    {
        var x64 = NativeAotCrossBuilder.GenerateWrapperCSource(
            @"C:\tools\zig.exe",
            @"C:\sysroot\libc.musl-x86_64.so.1",
            @"C:\sysroot\libgcc_s.so.1",
            TargetArchitecture.X64);
        StringAssert.Contains(x64, "x86_64-linux-musl");
        StringAssert.Contains(x64, "-Wl,-dynamic-linker,/lib/ld-musl-x86_64.so.1");
        StringAssert.Contains(x64, "-nodefaultlibs");
        StringAssert.Contains(x64, "-Wl,--icf=all");
        StringAssert.Contains(x64, "quote_win_arg");
        StringAssert.Contains(x64, "execv(zig_path");

        var arm64 = NativeAotCrossBuilder.GenerateWrapperCSource(
            "/opt/zig/zig",
            "/tmp/sysroot/libc.musl-aarch64.so.1",
            "/tmp/sysroot/libgcc_s.so.1",
            TargetArchitecture.Arm64);
        StringAssert.Contains(arm64, "aarch64-linux-musl");
        StringAssert.Contains(arm64, "-Wl,-dynamic-linker,/lib/ld-musl-aarch64.so.1");
    }

    [TestMethod]
    public void NativeAotCrossBuilder_ExtractMuslSysrootFollowsSymlinks()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var muslApk = Path.Combine(root, "musl-1.2.6-r7.apk");
            var libgccApk = Path.Combine(root, "libgcc-15.2.0-r9.apk");
            WriteTarGz(muslApk,
                FileEntry("lib/ld-musl-x86_64.so.1", "MUSL-ELF"u8.ToArray()),
                SymlinkEntry("usr/lib/libc.musl-x86_64.so.1", "/lib/ld-musl-x86_64.so.1"));
            WriteTarGz(libgccApk,
                FileEntry("usr/lib/libgcc_s.so.1", "LIBGCC-ELF"u8.ToArray()));

            var toolsDir = Path.Combine(root, "tools");
            var (libcPath, libgccPath) = NativeAotCrossBuilder.ExtractMuslSysroot(
                muslApk, libgccApk, TargetArchitecture.X64, toolsDir);

            Assert.AreEqual("MUSL-ELF", File.ReadAllText(libcPath));
            Assert.AreEqual("LIBGCC-ELF", File.ReadAllText(libgccPath));
        });
    }

    [TestMethod]
    public void NativeAotCrossBuilder_ValidateBootstrapElfRejectsStaticBinaryWithoutInterpreter()
    {
        var staticElf = AuditRegressionTests.Elf();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            NativeAotCrossBuilder.ValidateBootstrapElf(staticElf, TargetArchitecture.X64));
    }

    [TestMethod]
    public void DevOrchestrator_PackDotNetRuntimeFiltersOutSdkAndPacksRuntimeOnly()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var tarball = Path.Combine(root, "dotnet-sdk.tar.gz");
            WriteTarGz(tarball,
                FileEntry("./dotnet", "DOTNET-HOST"u8.ToArray(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                FileEntry("./host/fxr/11.0.1/libhostfxr.so", "FXR"u8.ToArray()),
                FileEntry("./shared/Microsoft.NETCore.App/11.0.1/libcoreclr.so", "CLR"u8.ToArray()),
                FileEntry("./sdk/11.0.101/Roslyn/csc.dll", "SDK-EXCLUDED"u8.ToArray()),
                FileEntry("./packs/Microsoft.NETCore.App.Ref/ref.dll", "PACK-EXCLUDED"u8.ToArray()));

            var builder = new InitramfsBuilder();
            var count = MelodyDevOrchestrator.PackDotNetRuntimeFromSdkTarball(tarball, builder);

            Assert.AreEqual(3, count);
            Assert.IsTrue(builder.FileSystem.TryGetEntry("/usr/dotnet/dotnet", out _));
            Assert.IsTrue(builder.FileSystem.TryGetEntry("/usr/dotnet/host/fxr/11.0.1/libhostfxr.so", out _));
            Assert.IsTrue(builder.FileSystem.TryGetEntry("/usr/dotnet/shared/Microsoft.NETCore.App/11.0.1/libcoreclr.so", out _));
            Assert.IsFalse(builder.FileSystem.TryGetEntry("/usr/dotnet/sdk/11.0.101/Roslyn/csc.dll", out _));
            Assert.IsFalse(builder.FileSystem.TryGetEntry("/usr/dotnet/packs/Microsoft.NETCore.App.Ref/ref.dll", out _));
        });
    }

    [TestMethod]
    public void DevOrchestrator_ResolveVmStateDirectoryShortensLongUnixSocketPaths()
    {
        var deepOut = Path.Combine(Path.GetTempPath(), new string('a', 40), new string('b', 40), "out");
        var linuxVmDir = MelodyDevOrchestrator.ResolveVmStateDirectory(deepOut, HostPlatform.Linux);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(Path.Combine(linuxVmDir, "serial.sock")) <= 96);

        var winVmDir = MelodyDevOrchestrator.ResolveVmStateDirectory(deepOut, HostPlatform.Windows);
        Assert.AreEqual(Path.Combine(Path.GetFullPath(deepOut), "vm"), winVmDir);
    }

    [TestMethod]
    public void QemuProvisioner_SelectsCorrectLinuxDistroInstallCommands()
    {
        var ubuntuCmds = QemuProvisioner.GetLinuxInstallCommands(
            TargetArchitecture.X64,
            name => name switch { "apt-get" => "/usr/bin/apt-get", "sudo" => "/usr/bin/sudo", _ => null },
            isRoot: false);
        Assert.IsNotNull(ubuntuCmds);
        Assert.AreEqual(2, ubuntuCmds.Count);
        Assert.AreEqual("/usr/bin/sudo", ubuntuCmds[0].Executable);
        CollectionAssert.Contains(ubuntuCmds[1].Arguments, "qemu-system-x86");

        var alpineRootCmds = QemuProvisioner.GetLinuxInstallCommands(
            TargetArchitecture.Arm64,
            name => name == "apk" ? "/sbin/apk" : null,
            isRoot: true);
        Assert.IsNotNull(alpineRootCmds);
        Assert.AreEqual(1, alpineRootCmds.Count);
        Assert.AreEqual("/sbin/apk", alpineRootCmds[0].Executable);
        CollectionAssert.Contains(alpineRootCmds[0].Arguments, "qemu-system-aarch64");

        var noSudoCmds = QemuProvisioner.GetLinuxInstallCommands(
            TargetArchitecture.X64,
            name => name == "apt-get" ? "/usr/bin/apt-get" : null,
            isRoot: false);
        Assert.IsNull(noSudoCmds);

        StringAssert.Contains(QemuProvisioner.BuildInstallGuidance("qemu-system-x86_64", TargetArchitecture.X64, HostPlatform.Linux), "apt-get");
        StringAssert.Contains(QemuProvisioner.BuildInstallGuidance("qemu-system-x86_64", TargetArchitecture.X64, HostPlatform.Windows), "winget");
        StringAssert.Contains(QemuProvisioner.BuildInstallGuidance("qemu-system-aarch64", TargetArchitecture.Arm64, HostPlatform.MacOS), "brew");
    }

    [TestMethod]
    public void QemuProfileBuilder_EmitsDisplayResolutionWhenConfigured()
    {
        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = System.Runtime.InteropServices.Architecture.X64,
            HostAccelerationAvailable = false,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm"),
            Headless = false,
            DisplayWidth = 1280,
            DisplayHeight = 720,
        });

        Assert.AreEqual("tcg", plan.ResolvedAccelerator);
        Assert.IsTrue(plan.Arguments.Contains("virtio-gpu-pci,xres=1280,yres=720"));
        Assert.IsFalse(plan.Arguments.Contains("-display"));
    }

    [TestMethod]
    public async Task Cli_DevCommandParsesHelpAndFailsCleanlyOnMissingNoBuildArtifacts()
    {
        Assert.AreEqual(0, await Program.Main(["dev", "--help"]));

        AuditRegressionTests.WithDirectory(root =>
        {
            var outDir = Path.Combine(root, "missing-out");
            var exitCode = Program.Main(["dev", "--no-build", "--no-run", "--out", outDir]).GetAwaiter().GetResult();
            Assert.AreEqual(1, exitCode);
        });
    }

    private static PaxTarEntry FileEntry(string path, byte[] bytes, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)
        => new(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(bytes), Mode = mode };

    private static PaxTarEntry SymlinkEntry(string path, string target)
        => new(TarEntryType.SymbolicLink, path) { LinkName = target };

    private static void WriteTarGz(string path, params TarEntry[] entries)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);
        foreach (var entry in entries)
        {
            tar.WriteEntry(entry);
        }
    }
}
