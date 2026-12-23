// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Builder.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>
/// The VM that <c>dev</c> and the boot tests start.
/// </summary>
[TestClass]
public sealed class DevLaunchTests
{
    [TestMethod]
    public void PrepareLaunch_DirectBootWithDisk_ComposesTheArgumentsOfDev() => WithImage((options, image) =>
    {
        options.DiskImagePath = Path.Combine(options.OutputDirectory, "disk.img");
        options.DiskSizeMiB = 130;

        var launch = Prepare(options, image);

        var plan = launch.Plan;
        Assert.IsTrue(launch.Headless);
        Assert.IsNull(launch.Firmware);
        Assert.AreEqual(options.QemuExecutablePath, plan.ExecutablePath);
        Assert.AreEqual(MelodyDevOrchestrator.ResolveVmStateDirectory(options, QemuProfileOptions.DetectCurrentHostPlatform()), plan.VmStateDirectory);
        Assert.AreEqual(130L << 20, new FileInfo(options.DiskImagePath).Length);
        Assert.AreEqual(
            "console=ttyS0 rdinit=/init panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1 loglevel=3 melody.mode=dev melody.name=melody-vm melody.os=auto melody.install=auto",
            ValueOf(plan, "-append"));

        // The arguments that do not depend on the host, in their order. Those of the three channels follow.
        string[] expected =
        [
            "-nodefaults",
            "-no-user-config",
            "-machine", "q35,accel=tcg,sata=off",
            "-cpu", "max",
            "-smp", "2",
            "-m", "2048M",
            "-display", "none",
            "-kernel", image.KernelPath,
            "-initrd", image.InitramfsPath,
            "-append", ValueOf(plan, "-append"),
            "-drive", $"id=os0,if=none,format=raw,readonly=on,{(OperatingSystem.IsMacOS() ? "file.locking=off," : "")}file={image.OsImagePath}",
            "-device", "virtio-blk-pci,drive=os0,serial=melody-os",
            "-drive", $"id=disk0,if=none,format=raw,file={options.DiskImagePath}",
            "-device", "virtio-blk-pci,drive=disk0",
            "-device", "virtio-gpu-pci,xres=1280,yres=720",
            "-device", "virtio-keyboard-pci",
            "-device", "virtio-tablet-pci",
            "-object", "rng-builtin,id=rng0",
            "-device", "virtio-rng-pci,rng=rng0",
            "-netdev", "user,id=net0",
            "-device", "virtio-net-pci,romfile=,netdev=net0",
        ];
        CollectionAssert.AreEqual(expected, plan.Arguments.Take(expected.Length).ToArray());
    });

    // Without the firmware, an Arm machine has no clock and no power button.
    [TestMethod]
    public void PrepareLaunch_DirectBootOfArm_StartsThroughTheFirmware() => WithImage((options, image) =>
    {
        var share = Directory.CreateDirectory(Path.Combine(options.OutputDirectory, "share")).FullName;
        foreach (var name in new[] { "edk2-aarch64-code.fd", "edk2-aarch64-vars.fd" })
        {
            using var file = File.Create(Path.Combine(share, name));
            file.SetLength(64L << 20);
        }
        options.TargetArchitecture = TargetArchitecture.Arm64;

        var launch = Prepare(options, image);

        Assert.AreEqual(new QemuUefiFirmware(Path.Combine(share, "edk2-aarch64-code.fd"), Path.Combine(share, "edk2-aarch64-vars.fd")), launch.Firmware);
        string[] flash = [.. launch.Plan.Arguments.Where(static argument => argument.StartsWith("if=pflash,", StringComparison.Ordinal))];
        Assert.HasCount(2, flash);
        StringAssert.Contains(flash[0], "readonly=on");
        StringAssert.Contains(flash[0], "edk2-aarch64-code.fd");
        StringAssert.Contains(flash[1], "uefi-vars.fd"); // The copy of this VM, not the template.
        Assert.AreEqual(image.KernelPath, ValueOf(launch.Plan, "-kernel"));
        StringAssert.Contains(ValueOf(launch.Plan, "-append"), "console=ttyAMA0");
        Assert.Contains("i6300esb", launch.Plan.Arguments); // Its watchdog.
    });

    [TestMethod]
    [DataRow(Architecture.Arm64, TargetArchitecture.Arm64)]
    [DataRow(Architecture.X64, TargetArchitecture.X64)]
    public void NativeGuestArchitecture_IsThatOfTheComputer(Architecture host, TargetArchitecture guest)
        => Assert.AreEqual(guest, QemuProfileOptions.GetNativeGuestArchitecture(host));

    [TestMethod]
    public void PrepareLaunch_ExtraKernelArgumentsAreLast() => WithImage((options, image) =>
    {
        var usual = ValueOf(Prepare(options, image).Plan, "-append");
        options.ExtraKernelArguments = " melody.recovery=1 loglevel=7 ";

        Assert.AreEqual(usual + " melody.recovery=1 loglevel=7", ValueOf(Prepare(options, image).Plan, "-append"));
        StringAssert.EndsWith(MelodyDevOrchestrator.BuildStandaloneUefiCommandLine(options), " melody.recovery=1 loglevel=7");
    });

    [TestMethod]
    public void PrepareLaunch_WithoutNetwork_HasNoCard() => WithImage((options, image) =>
    {
        options.Network = VmNetwork.None;

        var plan = Prepare(options, image).Plan;

        Assert.AreEqual("none", ValueOf(plan, "-nic"));
        Assert.DoesNotContain("-netdev", plan.Arguments);
    });

    [TestMethod]
    [DataRow("none", 0)]
    [DataRow("pc", 0)]
    [DataRow("full", 0)]
    [DataRow("lan", 1)]
    public void Network_IsOneOfThree(string network, int exitCode) => WithImage((options, _) =>
        Assert.AreEqual(exitCode, Program.Main(["dev", "--network", network, "--no-build", "--no-run", "--out", options.OutputDirectory]).GetAwaiter().GetResult()));

    [TestMethod]
    public void PrepareLaunch_VmsOfOneImageHaveTheirOwnDirectories() => WithImage((options, image) =>
    {
        options.VmStateDirectory = Path.Combine(options.OutputDirectory, "vm-1");
        var first = Prepare(options, image).Plan;
        options.VmStateDirectory = Path.Combine(options.OutputDirectory, "vm-2");
        var second = Prepare(options, image).Plan;

        Assert.AreNotEqual(first.VmStateDirectory, second.VmStateDirectory);
        Assert.AreEqual(second.VmStateDirectory, Path.GetDirectoryName(second.SerialLogPath));
        if (OperatingSystem.IsWindows()) Assert.AreEqual(Path.GetFullPath(options.VmStateDirectory), second.VmStateDirectory);
    });

    [TestMethod]
    public void Append_OfAnExistingUefiDiskIsRejected() => WithImage((options, _) =>
    {
        options.UseUefiDiskBoot = true;
        options.ExtraKernelArguments = "melody.recovery=1";

        var exception = Assert.ThrowsExactly<ArgumentException>(() => MelodyDevOrchestrator.RunAsync(options,
            static (_, _, _, _, _, _, _) => Task.FromResult<string?>(null), TextWriter.Null, TextWriter.Null, Log).GetAwaiter().GetResult());
        StringAssert.Contains(exception.Message, "--append");
    });

    [TestMethod]
    public void GenerationLabel_GivesAnotherGenerationAndIsPartOfItsManifest() => AuditRegressionTests.WithDirectory(root =>
    {
        File.WriteAllBytes(Path.Combine(root, "XenoAtom.Melody.System.dll"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(root, "XenoAtom.Melody.System.runtimeconfig.json"),
            """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}""");
        File.WriteAllText(Path.Combine(root, "XenoAtom.Melody.System.deps.json"),
            """{"runtimeTarget":{"name":"net"},"targets":{"net":{"XenoAtom.Melody.System/1.0.0":{"runtime":{"XenoAtom.Melody.System.dll":{}}}}},"libraries":{"XenoAtom.Melody.System/1.0.0":{"type":"project"}}}""");
        var framework = new MelodySharedFrameworkPackageResult("XenoAtom.Melody.App", "0.1.0-g01234567", "11.0.1", "linux-musl-x64", [], new Dictionary<string, string>());

        var services = ImageServices.Create(new ImageDeclaration { Targets = [new ImageTarget("desktop", []) { IsDefault = true }] }, []);

        var plain = MelodySharedFrameworkPacker.PackGeneration(new InitramfsBuilder(), "dev", root, services, framework).GenerationId;
        MelodyDevOrchestrator.WriteGenerationLabel(root, "a");
        var a = MelodySharedFrameworkPacker.PackGeneration(new InitramfsBuilder(), "dev", root, services, framework).GenerationId;
        MelodyDevOrchestrator.WriteGenerationLabel(root, "b");
        var (b, pack) = MelodySharedFrameworkPacker.PackGeneration(new InitramfsBuilder(), "dev", root, services, framework);

        Assert.AreEqual(3, new HashSet<string> { plain, a, b }.Count);
        Assert.IsTrue(pack.FileHashes.ContainsKey("label.txt"));
    });

    private static Logger Log => LogManager.GetLogger("DevLaunchTests");

    private static MelodyLaunch Prepare(MelodyDevOptions options, MelodyDevImage image)
        => MelodyDevOrchestrator.PrepareLaunchAsync(options, image, TextWriter.Null, TextWriter.Null, Log).GetAwaiter().GetResult()!;

    private static string ValueOf(QemuLaunchPlan plan, string argument)
        => plan.Arguments[plan.Arguments.ToList().IndexOf(argument) + 1];

    // The files only have to exist: nothing starts QEMU here.
    private static void WithImage(Action<MelodyDevOptions, MelodyDevImage> action) => AuditRegressionTests.WithDirectory(root =>
    {
        foreach (var name in new[] { "vmlinuz", "initramfs.cpio.zst", "melody-os.erofs", "qemu-system-x86_64" })
        {
            File.WriteAllText(Path.Combine(root, name), name, Encoding.ASCII);
        }

        var options = new MelodyDevOptions
        {
            LockPath = "",
            CacheDirectory = root,
            OutputDirectory = root,
            NoBuild = true,
            Headless = true,
            Accelerator = QemuAccelerator.Tcg,
            QemuExecutablePath = Path.Combine(root, "qemu-system-x86_64"),
        };
        action(options, MelodyDevOrchestrator.ResolveImage(options));
    });
}
