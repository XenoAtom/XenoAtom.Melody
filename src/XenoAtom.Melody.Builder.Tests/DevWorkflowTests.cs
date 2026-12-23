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
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Services;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Cpio;
using XenoAtom.UnixTools.Erofs;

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
    public void NativeAotCrossBuilder_ValidateNativeProgramElfRejectsStaticBinaryWithoutInterpreter()
    {
        var staticElf = AuditRegressionTests.Elf();
        Assert.ThrowsExactly<InvalidDataException>(() =>
            NativeAotCrossBuilder.ValidateNativeProgramElf(staticElf, TargetArchitecture.X64));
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
        var options = new MelodyDevOptions { LockPath = "", CacheDirectory = "", OutputDirectory = deepOut };
        var linuxVmDir = MelodyDevOrchestrator.ResolveVmStateDirectory(options, HostPlatform.Linux);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(Path.Combine(linuxVmDir, "serial.sock")) <= 96);

        var winVmDir = MelodyDevOrchestrator.ResolveVmStateDirectory(options, HostPlatform.Windows);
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

    [TestMethod]
    public void MelodySharedFrameworkPacker_PacksLayeredSharedFrameworkAndTrimsSystemAndDemoApp()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var sysDir = Path.Combine(root, "system");
            var appDir = Path.Combine(root, "demoapp");
            Directory.CreateDirectory(sysDir);
            Directory.CreateDirectory(appDir);

            // Synthetic System publish directory
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.System.dll"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.System"), [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.System.pdb"), [9]);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.System.xml"), [9]);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Linux.dll"), [4, 5]);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.dll"), [6, 7]);
            File.WriteAllText(Path.Combine(sysDir, "XenoAtom.Melody.System.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"},"configProperties":{"System.GC.Server":true}}}""");
            File.WriteAllText(Path.Combine(sysDir, "XenoAtom.Melody.System.deps.json"),
                """
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0/linux-musl-x64", "signature": "" },
                  "targets": {
                    ".NETCoreApp,Version=v11.0/linux-musl-x64": {
                      "XenoAtom.Melody.System/1.0.0": { "dependencies": { "XenoAtom.Melody": "1.0.0" }, "runtime": { "XenoAtom.Melody.System.dll": {} } },
                      "XenoAtom.Linux/1.0.0": { "runtime": { "XenoAtom.Linux.dll": { "assemblyVersion": "1.2.0.0", "fileVersion": "1.2.3.0" } } },
                      "XenoAtom.Melody/1.0.0": { "runtime": { "XenoAtom.Melody.dll": { "assemblyVersion": "0.1.0.0", "fileVersion": "0.1.0.0" } } }
                    }
                  },
                  "libraries": {
                    "XenoAtom.Melody.System/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "XenoAtom.Linux/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "XenoAtom.Melody/1.0.0": { "type": "project", "serviceable": false, "sha512": "" }
                  }
                }
                """);

            // Synthetic DemoApp publish directory (with an app-private third-party library + non-doc XML config that must be retained!)
            File.WriteAllBytes(Path.Combine(appDir, "XenoAtom.Melody.DemoApp.dll"), [10, 11]);
            File.WriteAllBytes(Path.Combine(appDir, "XenoAtom.Melody.DemoApp"), [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            File.WriteAllBytes(Path.Combine(appDir, "XenoAtom.Linux.dll"), [4, 5]);
            File.WriteAllBytes(Path.Combine(appDir, "XenoAtom.Melody.dll"), [6, 7]);
            File.WriteAllBytes(Path.Combine(appDir, "MyAppPrivateLib.dll"), [42]);
            File.WriteAllBytes(Path.Combine(appDir, "MyAppPrivateLib.xml"), [99]); // paired XML doc -> stripped
            File.WriteAllText(Path.Combine(appDir, "settings.xml"), "<settings/>"); // app data XML -> preserved!
            File.WriteAllText(Path.Combine(appDir, "XenoAtom.Melody.DemoApp.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
            File.WriteAllText(Path.Combine(appDir, "XenoAtom.Melody.DemoApp.deps.json"),
                """
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0/linux-musl-x64", "signature": "" },
                  "targets": {
                    ".NETCoreApp,Version=v11.0/linux-musl-x64": {
                      "XenoAtom.Melody.DemoApp/1.0.0": { "dependencies": { "XenoAtom.Melody": "1.0.0", "MyAppPrivateLib": "2.0.0" }, "runtime": { "XenoAtom.Melody.DemoApp.dll": {} } },
                      "XenoAtom.Linux/1.0.0": { "runtime": { "XenoAtom.Linux.dll": {} } },
                      "XenoAtom.Melody/1.0.0": { "runtime": { "XenoAtom.Melody.dll": {} } },
                      "MyAppPrivateLib/2.0.0": { "runtime": { "lib/net11.0/MyAppPrivateLib.dll": { "localPath": "MyAppPrivateLib.dll" } } }
                    }
                  },
                  "libraries": {
                    "XenoAtom.Melody.DemoApp/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "XenoAtom.Linux/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "XenoAtom.Melody/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "MyAppPrivateLib/2.0.0": { "type": "package", "serviceable": true, "sha512": "" }
                  }
                }
                """);

            var initramfs = new InitramfsBuilder();
            initramfs.FileSystem.CreateDirectory("/usr/dotnet/shared/Microsoft.NETCore.App/11.0.1", createIntermediateDirectories: true);

            var fw = XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackSharedFramework(initramfs, sysDir, "linux-musl-x64");
            Assert.AreEqual("XenoAtom.Melody.App", fw.FrameworkName);
            StringAssert.StartsWith(fw.FrameworkVersion, "0.1.0-g");
            Assert.AreEqual("11.0.1", fw.ParentRuntimeVersion);
            CollectionAssert.AreEquivalent(new[] { "XenoAtom.Linux.dll", "XenoAtom.Melody.dll" }, fw.SharedAssemblies.ToArray());
            Assert.IsTrue(initramfs.FileSystem.TryGetEntry($"/usr/dotnet/shared/XenoAtom.Melody.App/{fw.FrameworkVersion}/XenoAtom.Melody.App.runtimeconfig.json", out var fwRc));
            Assert.IsTrue(initramfs.FileSystem.TryGetEntry($"/usr/dotnet/shared/XenoAtom.Melody.App/{fw.FrameworkVersion}/XenoAtom.Melody.App.deps.json", out var fwDeps));
            StringAssert.Contains(System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)fwRc).Content.Data!), "11.0.1");
            StringAssert.Contains(System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)fwDeps).Content.Data!), "1.2.3.0");

            var services = ImageServices.Create(new ImageDeclaration { Targets = [new ImageTarget("desktop", []) { IsDefault = true }] }, []);
            var (genId, sysPack) = XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackGeneration(initramfs, "dev", sysDir, services, fw);
            StringAssert.StartsWith(genId, "dev-");
            string genManifestPath = $"/melody/bin/gen-{genId}/generation-manifest.json";
            Assert.IsTrue(initramfs.FileSystem.TryGetEntry(genManifestPath, out var genManifestFile));
            string genManifestJson = System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)genManifestFile).Content.Data!);
            StringAssert.Contains(genManifestJson, fw.FrameworkVersion);
            StringAssert.Contains(genManifestJson, "XenoAtom.Melody.System.dll");

            var sysRcText = System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)initramfs.FileSystem.GetEntry($"/melody/bin/gen-{genId}/XenoAtom.Melody.System.runtimeconfig.json")).Content.Data!);
            StringAssert.Contains(sysRcText, "\"rollForward\": \"Disable\"");

            CollectionAssert.AreEquivalent(
                new[]
                {
                    $"/melody/bin/gen-{genId}/XenoAtom.Melody.System.deps.json",
                    $"/melody/bin/gen-{genId}/XenoAtom.Melody.System.dll",
                    $"/melody/bin/gen-{genId}/XenoAtom.Melody.System.runtimeconfig.json",
                    $"/melody/bin/gen-{genId}/boot-plan.json",
                    $"/melody/bin/gen-{genId}/policy.json",
                },
                sysPack.PackedFiles.ToArray());

            var appPack = XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackFrameworkDependentModule(
                initramfs,
                appDir,
                "/melody/apps/melody.demo",
                "XenoAtom.Melody.DemoApp.dll",
                fw,
                new XenoAtom.Melody.Builder.Runtime.MelodyAppPackageSpec("melody.demo", "0.1.0", "XenoAtom.Melody.DemoApp.dll", "Demo"),
                rollForward: "LatestPatch");

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "/melody/apps/melody.demo/MyAppPrivateLib.dll",
                    "/melody/apps/melody.demo/XenoAtom.Melody.DemoApp.deps.json",
                    "/melody/apps/melody.demo/XenoAtom.Melody.DemoApp.dll",
                    "/melody/apps/melody.demo/XenoAtom.Melody.DemoApp.runtimeconfig.json",
                    "/melody/apps/melody.demo/melody-app.json",
                    "/melody/apps/melody.demo/settings.xml",
                },
                appPack.PackedFiles.ToArray());

            // Verify DemoApp runtimeconfig targets XenoAtom.Melody.App and deps retains MyAppPrivateLib while dropping shared OS DLLs.
            var appRcText = System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)initramfs.FileSystem.GetEntry("/melody/apps/melody.demo/XenoAtom.Melody.DemoApp.runtimeconfig.json")).Content.Data!);
            StringAssert.Contains(appRcText, "\"XenoAtom.Melody.App\"");
            StringAssert.Contains(appRcText, "\"rollForward\": \"LatestPatch\"");
            var appDepsText = System.Text.Encoding.UTF8.GetString((byte[])((UnixFile)initramfs.FileSystem.GetEntry("/melody/apps/melody.demo/XenoAtom.Melody.DemoApp.deps.json")).Content.Data!);
            StringAssert.Contains(appDepsText, "MyAppPrivateLib.dll");
            Assert.IsFalse(appDepsText.Contains("XenoAtom.Melody.dll", StringComparison.Ordinal));
            Assert.IsFalse(appDepsText.Contains("XenoAtom.Linux.dll", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    public void MelodySharedFrameworkPacker_EnforcesCompatibilityCompletenessSemVerAndRuntimeTargets()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var sysDir = Path.Combine(root, "sys");
            var appDir = Path.Combine(root, "app");
            Directory.CreateDirectory(sysDir);
            Directory.CreateDirectory(appDir);

            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.System.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(sysDir, "XenoAtom.Melody.dll"), [10, 20, 30]);
            File.WriteAllText(Path.Combine(sysDir, "XenoAtom.Melody.System.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
            File.WriteAllText(Path.Combine(sysDir, "XenoAtom.Melody.System.deps.json"), """{"targets":{},"libraries":{}}""");

            // Numeric SemVer sorting: 11.0.10 must beat 11.0.9!
            var initramfs = new InitramfsBuilder();
            initramfs.FileSystem.CreateDirectory("/usr/dotnet/shared/Microsoft.NETCore.App/11.0.9", createIntermediateDirectories: true);
            initramfs.FileSystem.CreateDirectory("/usr/dotnet/shared/Microsoft.NETCore.App/11.0.10", createIntermediateDirectories: true);
            initramfs.FileSystem.CreateDirectory("/usr/dotnet/shared/Microsoft.NETCore.App/11.0.10-preview.1", createIntermediateDirectories: true);
            Assert.AreEqual("11.0.10", XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.DetectInstalledNetCoreAppVersion(initramfs.FileSystem));

            var fw = XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackSharedFramework(initramfs, sysDir, "linux-musl-x64");

            // M2: Conflicting SHA-256 on same-named shared DLL must throw InvalidDataException and not mutate initramfs!
            File.WriteAllBytes(Path.Combine(appDir, "MyApp.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(appDir, "XenoAtom.Melody.dll"), [99, 99, 99]); // differs from [10,20,30]!
            File.WriteAllText(Path.Combine(appDir, "MyApp.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
            File.WriteAllText(Path.Combine(appDir, "MyApp.deps.json"), """{"targets":{},"libraries":{}}""");

            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackFrameworkDependentModule(
                    initramfs, appDir, "/melody/apps/conflict", "MyApp.dll", fw));
            Assert.IsFalse(initramfs.FileSystem.TryGetEntry("/melody/apps/conflict/MyApp.dll", out _));

            // M3: Entry colliding with shared framework, manifest EntryAssembly mismatch, or missing .deps.json must throw!
            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackFrameworkDependentModule(
                    initramfs, appDir, "/melody/apps/collide", "XenoAtom.Melody.dll", fw));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackFrameworkDependentModule(
                    initramfs, appDir, "/melody/apps/mismatch", "MyApp.dll", fw,
                    new XenoAtom.Melody.Builder.Runtime.MelodyAppPackageSpec("mismatch", "1.0.0", "Other.dll")));

            File.Delete(Path.Combine(appDir, "MyApp.deps.json"));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.PackFrameworkDependentModule(
                    initramfs, appDir, "/melody/apps/incomplete", "MyApp.dll", fw));

            // M5: Self-contained runtimeconfig and non-NETCoreApp additional framework must throw!
            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.RewriteModuleRuntimeConfig(
                    """{"runtimeOptions":{"tfm":"net11.0"}}"""u8.ToArray(), "XenoAtom.Melody.App", fw.FrameworkVersion));
            Assert.ThrowsExactly<InvalidDataException>(() =>
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.RewriteModuleRuntimeConfig(
                    """{"runtimeOptions":{"tfm":"net11.0","frameworks":[{"name":"Microsoft.NETCore.App","version":"11.0.0"},{"name":"Microsoft.AspNetCore.App","version":"11.0.0"}]}}"""u8.ToArray(),
                    "XenoAtom.Melody.App", fw.FrameworkVersion));

            // M4: runtimeTargets must NOT be dropped even when top-level runtime DLL is stripped!
            byte[] depsWithRuntimeTargets = """
                {
                  "targets": {
                    ".NETCoreApp,Version=v11.0": {
                      "MyApp/1.0.0": { "dependencies": { "HybridPkg": "1.0.0" }, "runtime": { "MyApp.dll": {} } },
                      "HybridPkg/1.0.0": {
                        "runtime": { "XenoAtom.Melody.dll": {} },
                        "runtimeTargets": { "runtimes/linux-musl-x64/native/libhybrid.so": { "rid": "linux-musl-x64", "assetType": "native" } }
                      }
                    }
                  },
                  "libraries": {
                    "MyApp/1.0.0": { "type": "project" },
                    "HybridPkg/1.0.0": { "type": "package" }
                  }
                }
                """u8.ToArray();
            string rewrittenDeps = Encoding.UTF8.GetString(
                XenoAtom.Melody.Builder.Runtime.MelodySharedFrameworkPacker.RewriteModuleDepsJson(
                    depsWithRuntimeTargets,
                    new HashSet<string>(["XenoAtom.Melody.dll"], StringComparer.OrdinalIgnoreCase)));
            StringAssert.Contains(rewrittenDeps, "HybridPkg/1.0.0");
            StringAssert.Contains(rewrittenDeps, "libhybrid.so");
            StringAssert.Contains(rewrittenDeps, "\"HybridPkg\": \"1.0.0\"");
        });
    }

    [TestMethod]
    public void ErofsImageBuilder_WritesDeterministicValidSuperblockInodesDirentsSymlinksAndHardlinks()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateDirectory("/usr/lib", createIntermediateDirectories: true);
        fs.CreateDirectory("/usr/many", createIntermediateDirectories: true);

        byte[] largePayload = new byte[9000];
        for (int i = 0; i < largePayload.Length; i++) largePayload[i] = (byte)(i * 31);

        var fileA = fs.CreateFile("/usr/lib/libtest.so", new UnixFileContent(largePayload), createIntermediateDirectories: true);
        fileA.Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        fs.CreateFile("/usr/lib/empty.txt", new UnixFileContent([]), createIntermediateDirectories: true);
        fs.CreateSymbolicLink("/usr/lib/libtest.so.1", "libtest.so", createIntermediateDirectories: true);
        fs.CreateHardLink("/usr/lib/libtest-hard.so", fileA);

        // Create 220 files in /usr/many to exercise multi-block directory splitting (> 4096 bytes).
        for (int i = 0; i < 220; i++)
        {
            fs.CreateFile($"/usr/many/entry-{i:D3}.bin", new UnixFileContent([(byte)i]), createIntermediateDirectories: true);
        }

        using var ms1 = new MemoryStream();
        using var ms2 = new MemoryStream();
        var options = new ErofsBuildOptions
        {
            VolumeName = "melody-os",
            NormalizedTimestamp = InitramfsBuildOptions.DefaultTimestamp,
            NormalizeOwnershipToRoot = true,
            InlineData = true,
            Checksum = true,
        };
        var res1 = ErofsImageBuilder.WriteTo(fs, ms1, options);
        var res2 = ErofsImageBuilder.WriteTo(fs, ms2, options);

        byte[] img1 = ms1.ToArray();
        byte[] img2 = ms2.ToArray();
        Assert.IsTrue(img1.AsSpan().SequenceEqual(img2), "EROFS image generation must be byte-for-byte deterministic.");
        Assert.AreEqual(res1.TotalBytes, img1.Length);
        Assert.AreEqual(0, img1.Length % ErofsImageBuilder.BlockSize);
        Assert.AreEqual(222, res1.FileCount); // libtest.so (deduped hardlink) + empty.txt + 220 entries
        Assert.AreEqual(1, res1.SymlinkCount);
        Assert.AreEqual(4, res1.DirectoryCount); // /, /usr, /usr/lib, /usr/many

        // Validate EROFS superblock at offset 1024
        ReadOnlySpan<byte> sb = img1.AsSpan(ErofsImageBuilder.SuperblockOffset, 128);
        Assert.AreEqual(ErofsImageBuilder.SuperblockMagic, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb[0..4]));
        Assert.AreEqual((byte)12, sb[12]); // blkszbits = 12 (4096)
        Assert.AreEqual((ushort)0, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(sb[14..16])); // root_nid = 0
        Assert.AreEqual((ulong)res1.InodeCount, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(sb[16..24]));
        Assert.AreEqual(res1.TotalBlocks, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb[36..40]));
        Assert.AreEqual(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sb[40..44])); // meta_blkaddr = 1
        Assert.AreEqual("melody-os", Encoding.UTF8.GetString(sb[64..73]));

        // Round-trip read back through XenoAtom.UnixTools.Erofs.ErofsReader
        ms1.Position = 0;
        var roundTripFs = new UnixInMemoryFileSystem();
        using (var erofsReader = new ErofsReader(ms1, leaveOpen: true))
        {
            roundTripFs.ReadFrom(erofsReader);
        }

        Assert.IsTrue(roundTripFs.TryGetEntry("/usr/lib/libtest.so", out var rtFileEntry));
        Assert.IsTrue(roundTripFs.TryGetEntry("/usr/lib/libtest-hard.so", out var rtHardEntry));
        Assert.AreSame(rtFileEntry.Inode, rtHardEntry.Inode);
        Assert.IsTrue(roundTripFs.TryGetEntry("/usr/lib/libtest.so.1", out var rtSymEntry));
        Assert.AreEqual("libtest.so", ((UnixSymbolicLink)rtSymEntry).Target);
        using var rtPayload = new MemoryStream();
        ((UnixFile)rtFileEntry).Content.CopyTo(rtPayload);
        CollectionAssert.AreEqual(largePayload, rtPayload.ToArray());

        // Also verify Zstandard-compressed EROFS round-trip via XenoAtom.UnixTools.Erofs
        using var zstStream = new MemoryStream();
        var zstOptions = new ErofsBuildOptions
        {
            VolumeName = "melody-os",
            NormalizedTimestamp = InitramfsBuildOptions.DefaultTimestamp,
            NormalizeOwnershipToRoot = true,
            InlineData = true,
            Compression = ErofsCompressionKind.Zstandard,
            Checksum = true,
        };
        ErofsImageBuilder.WriteTo(fs, zstStream, zstOptions);
        zstStream.Position = 0;
        var zstRoundTripFs = new UnixInMemoryFileSystem();
        using (var zstReader = new ErofsReader(zstStream, leaveOpen: true))
        {
            zstRoundTripFs.ReadFrom(zstReader);
        }

        Assert.IsTrue(zstRoundTripFs.TryGetEntry("/usr/lib/libtest.so", out var zstFileEntry));
        using var zstPayload = new MemoryStream();
        ((UnixFile)zstFileEntry).Content.CopyTo(zstPayload);
        CollectionAssert.AreEqual(largePayload, zstPayload.ToArray());
    }

    [TestMethod]
    public void InitramfsBuilder_ZstdCompressionRoundTripsDeterministically()
    {
        var builder = new InitramfsBuilder();
        builder.AddOrReplaceFile("/hello.txt", "melody-zstd"u8.ToArray(), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        using var ms1 = new MemoryStream();
        using var ms2 = new MemoryStream();
        builder.WriteTo(ms1, new InitramfsBuildOptions { Compression = InitramfsCompression.Zstd });
        builder.WriteTo(ms2, new InitramfsBuildOptions { Compression = InitramfsCompression.Zstd });
        Assert.IsTrue(ms1.ToArray().AsSpan().SequenceEqual(ms2.ToArray()), "Zstd initramfs must be deterministic.");

        ms1.Position = 0;
        using var decomp = new ZstandardStream(ms1, CompressionMode.Decompress);
        using var reader = new CpioReader(decomp);
        bool foundHello = false;
        while (reader.TryGetNextEntry(out var entry))
        {
            if (entry.Name == "hello.txt")
            {
                foundHello = true;
                using var content = new MemoryStream();
                entry.DataStream!.CopyTo(content);
                Assert.AreEqual("melody-zstd", Encoding.UTF8.GetString(content.ToArray()));
            }
            else
            {
                entry.DataStream?.CopyTo(Stream.Null);
            }
        }

        Assert.IsTrue(foundHello);
    }

    [TestMethod]
    public void DevOrchestrator_FilterPackagesAndQemuProfile_OptimizeFastBoot()
    {
        var packages = new List<XenoAtom.Melody.Builder.Substrate.LockedApkPackage>
        {
            new() { Name = "musl" },
            new() { Name = "mesa-vulkan-swrast" },
            new() { Name = "mesa-vulkan-virtio" },
            new() { Name = "mesa-dri-gallium" },
            new() { Name = "mesa-vulkan-intel" },
            new() { Name = "mesa-vulkan-ati" },
            new() { Name = "mesa-vulkan-nouveau" },
        };

        var swNames = MelodyDevOrchestrator.FilterPackagesForImageProfile(packages, includeHardwareGpuSupport: false, QemuGpuMode.Software)
            .Select(static p => p.Name).ToArray();
        CollectionAssert.AreEquivalent(new[] { "musl", "mesa-vulkan-swrast", "mesa-vulkan-virtio" }, swNames);

        var venusNames = MelodyDevOrchestrator.FilterPackagesForImageProfile(packages, includeHardwareGpuSupport: false, QemuGpuMode.Venus)
            .Select(static p => p.Name).ToArray();
        CollectionAssert.AreEquivalent(new[] { "musl", "mesa-vulkan-swrast", "mesa-vulkan-virtio", "mesa-dri-gallium" }, venusNames);

        var hwNames = MelodyDevOrchestrator.FilterPackagesForImageProfile(packages, includeHardwareGpuSupport: true, QemuGpuMode.Software)
            .Select(static p => p.Name).ToArray();
        Assert.AreEqual(packages.Count, hwNames.Length);

        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = System.Runtime.InteropServices.Architecture.X64,
            HostAccelerationAvailable = false,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-fastboot-vm"),
            KernelPath = "/tmp/vmlinuz",
            InitramfsPath = "/tmp/initramfs.cpio.zst",
            OsImagePath = "/tmp/melody-os.erofs",
            DisableSata = true,
            QuietKernel = true,
        });

        Assert.IsTrue(plan.Arguments.Contains("q35,accel=tcg,sata=off"));
        Assert.IsTrue(plan.Arguments.Contains("virtio-blk-pci,drive=os0,serial=melody-os"));
        Assert.IsTrue(plan.Arguments.Any(a => a.Contains("loglevel=3", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void DevOrchestrator_PartitionModuleFeatures_KeepsOnlyTheStartInTheInitramfs()
    {
        var (defaultBoot, defaultOs) = MelodyDevOrchestrator.PartitionModuleFeatures(InitramfsFeatureCatalog.DefaultFeatures, includeHardwareGpuSupport: false);
        CollectionAssert.AreEqual(new[] { "base", "watchdog", "virtio", "nvme", "ata", "scsi", "usb", "console", "erofs", "ext4", "vfat" }, defaultBoot.ToArray());
        Assert.IsNotNull(defaultOs);
        CollectionAssert.AreEqual(InitramfsFeatureCatalog.DefaultFeatures.ToArray(), defaultOs.ToArray());

        // The initramfs mounts the image, so it always has erofs.
        var (sameBoot, sameOs) = MelodyDevOrchestrator.PartitionModuleFeatures([" base", "USB", "usb", ""], includeHardwareGpuSupport: false);
        CollectionAssert.AreEqual(new[] { "base", "USB", "erofs" }, sameBoot.ToArray());
        Assert.IsNull(sameOs);

        var (hwBoot, hwOs) = MelodyDevOrchestrator.PartitionModuleFeatures(
            ["base", "usb", "drm"],
            includeHardwareGpuSupport: true);
        Assert.IsFalse(hwBoot.Contains("drm-hw", StringComparer.OrdinalIgnoreCase), "drm-hw must not be packed into early-boot initramfs before /lib/firmware is mounted.");
        Assert.IsTrue(hwBoot.Contains("erofs", StringComparer.OrdinalIgnoreCase));
        Assert.IsNotNull(hwOs);
        Assert.IsTrue(hwOs.Contains("drm-hw", StringComparer.OrdinalIgnoreCase));
        Assert.IsTrue(hwOs.Contains("usb", StringComparer.OrdinalIgnoreCase));

        // Explicit drm-hw in --features is also deferred to melody-os.erofs.
        var (explicitBoot, explicitOs) = MelodyDevOrchestrator.PartitionModuleFeatures(
            ["base", "drm", "drm-hw"],
            includeHardwareGpuSupport: false);
        Assert.IsFalse(explicitBoot.Contains("drm-hw", StringComparer.OrdinalIgnoreCase));
        Assert.IsNotNull(explicitOs);
        Assert.IsTrue(explicitOs.Contains("drm-hw", StringComparer.OrdinalIgnoreCase));

        // OS-image module packing must not write /etc/melody/boot-modules.list when writeBootModulesList is false.
        var osFs = new UnixInMemoryFileSystem();
        var osBuilder = new InitramfsBuilder(osFs, initializeSkeleton: false);
        var pkgSet = new XenoAtom.Melody.Builder.Kernel.KernelModulePackageSet
        {
            KernelRelease = "7.3.10-0-lts",
            Modules = [new("amdgpu", "kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko.gz", [0x1F, 0x8B])],
            ModulesDepContent = "kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko.gz:\n",
            ModulesAliasContent = "alias pci:v00001002d*sv*sd*bc03sc00i00* amdgpu\n",
            ModulesSoftDepContent = string.Empty,
            ModulesBuiltinContent = string.Empty,
            ModulesOrderContent = "kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko.gz\n",
        };
        osBuilder.AddKernelModulePackage(pkgSet, writeBootModulesList: false);
        Assert.IsTrue(osFs.TryGetEntry("/lib/modules/7.3.10-0-lts/kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko.gz", out _));
        Assert.IsFalse(osFs.TryGetEntry("/etc/melody/boot-modules.list", out _));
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
