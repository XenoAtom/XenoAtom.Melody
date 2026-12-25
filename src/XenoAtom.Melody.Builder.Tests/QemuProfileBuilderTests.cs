// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class QemuProfileBuilderTests
{
    [TestMethod]
    public void Build_WindowsX64_GeneratesQ35WhpxAndTcgProfilesWithTtyS0AndPrivateEndpoints()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-win");

        var whpxPlan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Auto,
            HostAccelerationAvailable = true,
            KernelPath = @"C:\out\vmlinuz",
            InitramfsPath = @"C:\out\initramfs.cpio.gz",
            VmStateDirectory = vmDir,
            QmpPort = 14444,
            SerialPort = 14445,
        });

        Assert.AreEqual("whpx", whpxPlan.ResolvedAccelerator);
        Assert.IsTrue(whpxPlan.Arguments.Contains("q35,accel=whpx,kernel-irqchip=off"));
        Assert.IsTrue(ContainsPair(whpxPlan.Arguments, "-cpu", "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt,+xsave,+avx,+rdrand,+avx2,+bmi1,+bmi2,+f16c,+fma,+abm,+movbe"));
        Assert.IsTrue(whpxPlan.Arguments.Any(a => a.Contains("console=ttyS0 rdinit=/init panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1", StringComparison.Ordinal)));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-gpu-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-keyboard-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-tablet-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-rng-pci,rng=rng0"));
        Assert.IsTrue(ContainsPair(whpxPlan.Arguments, "-nic", "none"));
        Assert.AreEqual("127.0.0.1:14444", whpxPlan.QmpEndpoint);
        Assert.AreEqual("127.0.0.1:14445", whpxPlan.SerialEndpoint);

        // TCG fallback when host acceleration is unavailable
        var tcgPlan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Auto,
            HostAccelerationAvailable = false,
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual("tcg", tcgPlan.ResolvedAccelerator);
        Assert.IsTrue(tcgPlan.Arguments.Contains("q35,accel=tcg"));
    }

    [TestMethod]
    public void Build_WithAPairingFile_PassesItOverTheFirmware()
    {
        string folder = Path.Combine(Path.GetTempPath(), "a, b");
        string path = Path.Combine(folder, "pairing.json");
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions { VmStateDirectory = folder, PairingFilePath = path });
        Assert.IsTrue(ContainsPair(plan.Arguments, "-fw_cfg", $"name=opt/org.xenoatom.melody/pairing,file={path.Replace(",", ",,", StringComparison.Ordinal)}"));
        Assert.DoesNotContain("-fw_cfg", QemuProfileBuilder.Build(new QemuProfileOptions { VmStateDirectory = folder }).Arguments);
    }

    [TestMethod]
    public void Build_MacOsArm64_GeneratesVirtHvfProfileWithTtyAma0AndPerVmUnixSockets()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-mac");

        var hvfPlan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.Arm64,
            HostPlatform = HostPlatform.MacOS,
            HostArchitecture = Architecture.Arm64,
            Accelerator = QemuAccelerator.Auto,
            HostAccelerationAvailable = true,
            KernelPath = "/tmp/vmlinuz",
            InitramfsPath = "/tmp/initramfs.cpio.gz",
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual("hvf", hvfPlan.ResolvedAccelerator);
        Assert.IsTrue(hvfPlan.Arguments.Contains("virt,accel=hvf"));
        Assert.IsTrue(ContainsPair(hvfPlan.Arguments, "-cpu", "host"));
        Assert.IsTrue(hvfPlan.Arguments.Any(a => a.Contains("console=ttyAMA0", StringComparison.Ordinal) && a.Contains("rdinit=/init", StringComparison.Ordinal)));
        Assert.IsTrue(ContainsPair(hvfPlan.Arguments, "-nic", "none"));
        Assert.IsTrue(hvfPlan.QmpEndpoint.EndsWith("qmp.sock", StringComparison.Ordinal));
        Assert.IsTrue(hvfPlan.SerialEndpoint.EndsWith("serial.sock", StringComparison.Ordinal));

        // Cross-arch x64 on macOS arm64 must fall back to TCG
        var crossPlan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.MacOS,
            HostArchitecture = Architecture.Arm64,
            Accelerator = QemuAccelerator.Auto,
            HostAccelerationAvailable = true,
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual("tcg", crossPlan.ResolvedAccelerator);
        Assert.IsTrue(crossPlan.Arguments.Contains("q35,accel=tcg"));
    }

    [TestMethod]
    public void Build_LinuxX64_UsesKvmAndDiskImageWhenSpecified()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-linux");

        var kvmPlan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Auto,
            HostAccelerationAvailable = true,
            DiskImagePath = "/tmp/melody.img",
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual("kvm", kvmPlan.ResolvedAccelerator);
        Assert.IsTrue(kvmPlan.Arguments.Contains("q35,accel=kvm"));
        Assert.IsTrue(kvmPlan.Arguments.Contains("virtio-blk-pci,drive=disk0"));
    }

    [TestMethod]
    public void Build_LinuxX64_VenusMode_ConfiguresMemfdSharedRamGlDisplayAndVirtioGpuGl()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-venus");

        var headlessVenus = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Kvm,
            HostAccelerationAvailable = true,
            GpuMode = QemuGpuMode.Venus,
            Headless = true,
            MemoryMiB = 2048,
            DisplayWidth = 1280,
            DisplayHeight = 720,
            VenusHostMemMiB = 256,
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual(QemuGpuMode.Venus, headlessVenus.ResolvedGpuMode);
        Assert.IsTrue(ContainsPair(headlessVenus.Arguments, "-machine", "q35,accel=kvm,memory-backend=melody-ram"));
        Assert.IsTrue(ContainsPair(headlessVenus.Arguments, "-object", "memory-backend-memfd,id=melody-ram,size=2048M,share=on"));
        Assert.IsTrue(ContainsPair(headlessVenus.Arguments, "-display", "egl-headless,gl=on"));
        Assert.IsTrue(ContainsPair(headlessVenus.Arguments, "-device", "virtio-gpu-gl-pci,blob=on,venus=on,hostmem=256M,xres=1280,yres=720"));

        var windowedVenus = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Kvm,
            HostAccelerationAvailable = true,
            GpuMode = QemuGpuMode.Auto,
            VenusHostAvailable = true,
            Headless = false,
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual(QemuGpuMode.Venus, windowedVenus.ResolvedGpuMode);
        Assert.IsTrue(ContainsPair(windowedVenus.Arguments, "-display", "gtk,gl=on"));

        var autoFallback = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            Accelerator = QemuAccelerator.Auto,
            GpuMode = QemuGpuMode.Auto,
            VenusHostAvailable = false,
            Headless = true,
            VmStateDirectory = vmDir,
        });

        Assert.AreEqual(QemuGpuMode.Software, autoFallback.ResolvedGpuMode);
        Assert.IsTrue(ContainsPair(autoFallback.Arguments, "-device", "virtio-gpu-pci"));
    }

    [TestMethod]
    public void Build_QmpMonitorObject_EmitsObjectMonitorQmpOnUnixAndLoopbackTcp()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-qmp-obj");

        // Legacy QEMU 8-10 default keeps -mon chardev=qmp0,mode=control
        var legacyTcp = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            ControlTransport = QemuControlTransport.LoopbackTcp,
            UseQmpMonitorObject = false,
            VmStateDirectory = vmDir,
        });
        Assert.IsTrue(ContainsPair(legacyTcp.Arguments, "-mon", "chardev=qmp0,mode=control"));
        Assert.IsFalse(legacyTcp.Arguments.Contains("monitor-qmp,id=qmp-mon0,chardev=qmp0"));

        // QEMU 11.2+ object monitor-qmp on LoopbackTcp
        var modernTcp = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            ControlTransport = QemuControlTransport.LoopbackTcp,
            UseQmpMonitorObject = true,
            VmStateDirectory = vmDir,
        });
        Assert.IsTrue(ContainsPair(modernTcp.Arguments, "-object", "monitor-qmp,id=qmp-mon0,chardev=qmp0"));
        Assert.IsFalse(modernTcp.Arguments.Contains("-mon"));

        // QEMU 11.2+ object monitor-qmp on UnixSocket
        var modernUnix = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Linux,
            ControlTransport = QemuControlTransport.UnixSocket,
            UseQmpMonitorObject = true,
            VmStateDirectory = vmDir,
        });
        Assert.IsTrue(ContainsPair(modernUnix.Arguments, "-object", "monitor-qmp,id=qmp-mon0,chardev=qmp0"));
        Assert.IsFalse(modernUnix.Arguments.Contains("-mon"));

        Assert.IsFalse(QemuProfileBuilder.ProbeQmpMonitorObjectSupport(null));
        Assert.IsFalse(QemuProfileBuilder.ProbeQmpMonitorObjectSupport(Path.Combine(vmDir, "does-not-exist-qemu")));
    }

    [TestMethod]
    public void Build_WithADiskAtUsb_EmitsXhciAndUsbStorageWithBootIndexForUefi()
    {
        var vmDir = Path.Combine(Path.GetTempPath(), "melody-test-vm-usb");
        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            FirmwareCodePath = @"C:\fw\OVMF_CODE.fd",
            FirmwareVarsPath = Path.Combine(vmDir, "OVMF_VARS.fd"),
            DiskImagePath = @"C:\out\melody-usb-x86_64.img",
            DiskBus = QemuDiskBus.Usb,
            VmStateDirectory = vmDir,
        });

        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "qemu-xhci,id=xhci"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-storage,bus=xhci.0,removable=on,drive=disk0,bootindex=1"));
        Assert.IsFalse(plan.Arguments.Any(a => a.StartsWith("virtio-blk-pci", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false, false, 0)]
    [DataRow(true, false, 1)]
    [DataRow(false, true, 1)]
    [DataRow(true, true, 1)]
    public void Build_HasOneUsbControllerAtMost(bool hasController, bool isUsbDisk, int count)
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            DiskImagePath = @"C:\out\disk.img",
            HasUsbController = hasController,
            DiskBus = isUsbDisk ? QemuDiskBus.Usb : QemuDiskBus.Virtio,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-usb"),
        });
        Assert.AreEqual(count, plan.Arguments.Count(static argument => argument == "qemu-xhci,id=xhci"));
    }

    [TestMethod]
    [DataRow(true, 1)]
    [DataRow(false, 0)]
    public void Build_HasAGraphicsCardIfWanted(bool hasGraphicsCard, int count)
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            HasGraphicsCard = hasGraphicsCard,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-gpu"),
        });
        Assert.AreEqual(count, plan.Arguments.Count(static argument => argument.StartsWith("virtio-gpu", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(TargetArchitecture.X64, QemuGpuMode.Software, "VGA")]
    [DataRow(TargetArchitecture.X64, QemuGpuMode.Venus, "VGA")]
    [DataRow(TargetArchitecture.Arm64, QemuGpuMode.Software, "ramfb")]
    public void Build_WithAVgaCard_HasNoOtherGraphicsCard(TargetArchitecture architecture, QemuGpuMode gpuMode, string card)
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = architecture,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            GpuMode = gpuMode,
            VgaCard = "VGA",
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-vga"),
        });
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", card));
        Assert.DoesNotContain(static argument => argument.StartsWith("virtio-gpu", StringComparison.Ordinal), plan.Arguments);
    }

    [TestMethod]
    [DataRow(VmNetwork.PcOnly, "user,id=net0,restrict=on,hostfwd=tcp:127.0.0.1:17700-:7700,hostfwd=tcp:127.0.0.1:17701-10.0.2.50:80")]
    [DataRow(VmNetwork.Full, "user,id=net0,hostfwd=tcp:127.0.0.1:17700-:7700,hostfwd=tcp:127.0.0.1:17701-10.0.2.50:80")]
    public void Build_WithNetwork_OpensPortsOnlyForThisPc(VmNetwork network, string expected)
    {
        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-network"),
            Network = network,
            ForwardedPorts = [new(17700, 7700), new(17701, 80) { VmAddress = "10.0.2.50" }],
        });

        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", expected));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtio-net-pci,romfile=,netdev=net0"));
        Assert.DoesNotContain("-nic", plan.Arguments);
    }

    /// <summary>A machine as a person has it: nothing of it is made for virtual machines, except the generator of random numbers.</summary>
    [TestMethod]
    public void Build_LikeAPc_HasNoVirtioAndNoSerialPort()
    {
        string folder = Path.Combine(Path.GetTempPath(), "melody-test-vm-pc");
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            FirmwareCodePath = @"C:\fw\code.fd",
            DiskImagePath = @"C:\out\stick.img",
            DiskBus = QemuDiskBus.Usb,
            DiskSpeed = new QemuDiskSpeed(20_000_000, 500),
            SecondDiskImagePath = @"C:\out\disk.img",
            SecondDiskBus = QemuDiskBus.Nvme,
            SecondDiskSpeed = new QemuDiskSpeed(100_000_000, 2000),
            VgaCard = "VGA",
            HasUsbInput = true,
            HasSerialPort = false,
            NetworkCards = ["igb", "usb-net"],
            Network = VmNetwork.PcOnly,
            ForwardedPorts = [new(17700, 7700)],
            VmStateDirectory = folder,
        });

        Assert.IsTrue(plan.Arguments.Any(static argument => argument.StartsWith("id=disk0,", StringComparison.Ordinal) && argument.EndsWith(",throttling.bps-read=20000000,throttling.iops-read=500", StringComparison.Ordinal)));
        Assert.IsTrue(plan.Arguments.Any(static argument => argument.StartsWith("id=disk1,", StringComparison.Ordinal) && argument.EndsWith(",throttling.bps-read=100000000,throttling.iops-read=2000", StringComparison.Ordinal)));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-storage,bus=xhci.0,removable=on,drive=disk0,bootindex=1"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "nvme,serial=melody-1,drive=disk1"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-kbd,bus=xhci.0"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-tablet,bus=xhci.0"));
        Assert.AreEqual(1, plan.Arguments.Count(static argument => argument == "qemu-xhci,id=xhci"));
        Assert.AreSequenceEqual(["virtio-rng-pci,rng=rng0"], plan.Arguments.Where(static argument => argument.StartsWith("virtio", StringComparison.Ordinal)));

        // Each card has a network of its own, and the PC comes in through the first one.
        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", "user,id=net0,restrict=on,hostfwd=tcp:127.0.0.1:17700-:7700"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "igb,romfile=,netdev=net0"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", "user,id=net1,net=10.0.3.0/24,restrict=on"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-net,bus=xhci.0,netdev=net1"));

        Assert.DoesNotContain("-serial", plan.Arguments);
        Assert.IsTrue(ContainsPair(plan.Arguments, "-chardev", $"null,id=serial0,logfile={plan.SerialLogPath},logappend=off"));
    }

    [TestMethod]
    public void Build_WithoutAPreferredDisk_LeavesTheChoiceToTheFirmware()
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            DiskImagePath = @"C:\out\one.img",
            FirmwareCodePath = "code.fd",
            PrefersDisk = false,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-order"),
        });
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtio-blk-pci,drive=disk0"));
        Assert.IsFalse(plan.Arguments.Any(static argument => argument.Contains("bootindex")));
    }

    [TestMethod]
    public void Build_WithADiskAtSata_HasOneController()
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            DisableSata = true,
            DiskImagePath = @"C:\out\one.img",
            DiskBus = QemuDiskBus.Sata,
            SecondDiskImagePath = @"C:\out\two.img",
            SecondDiskBus = QemuDiskBus.Sata,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-sata"),
        });
        Assert.AreEqual(1, plan.Arguments.Count(static argument => argument == "ich9-ahci,id=ahci"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "ide-hd,bus=ahci.0,drive=disk0"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "ide-hd,bus=ahci.1,drive=disk1"));
    }

    [TestMethod]
    public void Build_WithAWire_ConnectsOneCardWithTheProgram()
    {
        QemuLaunchPlan plan = Build(new QemuWire(20001, 20002), ["e1000e"]);
        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", "dgram,id=net0,local.type=inet,local.host=127.0.0.1,local.port=20001,remote.type=inet,remote.host=127.0.0.1,remote.port=20002"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "e1000e,romfile=,netdev=net0"));
        Assert.ThrowsExactly<ArgumentException>(() => Build(null, ["e1000e"]));
        Assert.ThrowsExactly<ArgumentException>(() => Build(new QemuWire(20001, 20002), ["e1000e", "igb"]));
        Assert.ThrowsExactly<ArgumentException>(() => Build(new QemuWire(20001, 20002), ["igb,romfile=x"]));
        Assert.ThrowsExactly<ArgumentException>(() => Build(new QemuWire(20001, 20002), ["igb"], new ForwardedPort(17700, 7700)));

        static QemuLaunchPlan Build(QemuWire? wire, string[] cards, params ForwardedPort[] ports) => BuildWithWire(VmNetwork.Wire, wire, cards, ports);
    }

    [TestMethod]
    public void Build_WithANetworkAndAWire_ConnectsTheSecondCardWithTheProgram()
    {
        var wire = new QemuWire(20001, 20002);
        QemuLaunchPlan plan = BuildWithWire(VmNetwork.PcOnly, wire, ["e1000e", "igb"], new ForwardedPort(17700, 7700));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", "user,id=net0,restrict=on,hostfwd=tcp:127.0.0.1:17700-:7700"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "e1000e,romfile=,netdev=net0"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", "dgram,id=net1,local.type=inet,local.host=127.0.0.1,local.port=20001,remote.type=inet,remote.host=127.0.0.1,remote.port=20002"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "igb,romfile=,netdev=net1"));
        Assert.ThrowsExactly<ArgumentException>(() => BuildWithWire(VmNetwork.PcOnly, wire, ["igb"]));
        Assert.ThrowsExactly<ArgumentException>(() => BuildWithWire(VmNetwork.PcOnly, wire, ["igb", "igb", "igb"]));
        Assert.ThrowsExactly<ArgumentException>(() => BuildWithWire(VmNetwork.None, wire, ["igb", "igb"]));
    }

    private static QemuLaunchPlan BuildWithWire(VmNetwork network, QemuWire? wire, string[] cards, params ForwardedPort[] ports) => QemuProfileBuilder.Build(new QemuProfileOptions
    {
        Network = network,
        Wire = wire,
        NetworkCards = cards,
        ForwardedPorts = ports,
        VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-wire"),
    });

    [TestMethod]
    public void Build_WithForwardedPortsThatCannotWork_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Build(VmNetwork.None, (17700, 7700)));
        Assert.ThrowsExactly<ArgumentException>(() => Build(VmNetwork.PcOnly, (17700, 7700), (17700, 7701)));
        Assert.ThrowsExactly<ArgumentException>(() => Build(VmNetwork.PcOnly, (14445, 7700)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Build(VmNetwork.PcOnly, (0, 7700)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Build(VmNetwork.PcOnly, (17700, 65536)));

        static void Build(VmNetwork network, params (int Pc, int Vm)[] ports) => QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Windows,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-network"),
            SerialPort = 14445,
            Network = network,
            ForwardedPorts = [.. ports.Select(static port => new ForwardedPort(port.Pc, port.Vm))],
        });
    }

    [TestMethod]
    public void Build_TwoDisks_HaveTheirFormatsAndOnlyTheFirstOneStarts()
    {
        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            HostPlatform = HostPlatform.Linux,
            HostArchitecture = Architecture.X64,
            FirmwareCodePath = "/fw/code.fd",
            DiskImagePath = "/disks/own.qcow2",
            DiskImageFormat = QemuDiskFormat.Qcow2,
            SecondDiskImagePath = "/disks/a,b.img",
            StartTime = new DateTimeOffset(2020, 1, 1, 2, 0, 0, TimeSpan.FromHours(1)),
            VmStateDirectory = "/tmp/vm",
        });

        Assert.IsTrue(ContainsPair(plan.Arguments, "-drive", $"id=disk0,if=none,format=qcow2,file={Path.GetFullPath("/disks/own.qcow2")}"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtio-blk-pci,drive=disk0,bootindex=1"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-drive", $"id=disk1,if=none,format=raw,file={Path.GetFullPath("/disks/a,b.img").Replace(",", ",,", StringComparison.Ordinal)}"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtio-blk-pci,drive=disk1"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-rtc", "base=2020-01-01T01:00:00"));
    }

    [TestMethod]
    public void ProbeVenusHostSupport_NonLinuxHost_ExplainsMissingRenderServer()
    {
        var winProbe = QemuProfileBuilder.ProbeVenusHostSupport("qemu-system-x86_64.exe", HostPlatform.Windows);
        Assert.IsFalse(winProbe.IsSupported);
        StringAssert.Contains(winProbe.Reason, "Linux host");

        var macProbe = QemuProfileBuilder.ProbeVenusHostSupport("qemu-system-aarch64", HostPlatform.MacOS);
        Assert.IsFalse(macProbe.IsSupported);
        StringAssert.Contains(macProbe.Reason, "Linux host");
    }

    [TestMethod]
    public void InitramfsFeatureCatalog_DrmHw_IncludesIntelXeAndArm64Drivers()
    {
        var patterns = XenoAtom.Melody.Builder.Kernel.InitramfsFeatureCatalog.ExpandFeaturePatterns(["drm-hw"]);
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/i915/*");
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/xe/*");
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/amd/amdgpu/*");
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/nouveau/*");
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/panfrost/*");
        CollectionAssert.Contains(patterns.ToList(), "kernel/drivers/gpu/drm/vc4/*");
    }

    private static bool ContainsPair(System.Collections.Generic.IReadOnlyList<string> args, string first, string second)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == first && args[i + 1] == second)
            {
                return true;
            }
        }

        return false;
    }
}
