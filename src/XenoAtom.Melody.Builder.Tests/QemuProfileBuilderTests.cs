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
            DevChannelPort = 14446,
        });

        Assert.AreEqual("whpx", whpxPlan.ResolvedAccelerator);
        Assert.IsTrue(whpxPlan.Arguments.Contains("q35,accel=whpx,kernel-irqchip=off"));
        Assert.IsTrue(ContainsPair(whpxPlan.Arguments, "-cpu", "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt,+xsave,+avx,+rdrand,+avx2,+bmi1,+bmi2,+f16c,+fma,+abm,+movbe"));
        Assert.IsTrue(whpxPlan.Arguments.Any(a => a.Contains("console=ttyS0 rdinit=/init panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1", StringComparison.Ordinal)));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-gpu-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-keyboard-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-tablet-pci"));
        Assert.IsTrue(whpxPlan.Arguments.Contains("virtio-rng-pci,rng=rng0"));
        Assert.IsTrue(whpxPlan.Arguments.Any(a => a.Contains(QemuProfileBuilder.MelodyDevPortName, StringComparison.Ordinal)));
        Assert.IsTrue(ContainsPair(whpxPlan.Arguments, "-nic", "none"));
        Assert.AreEqual("127.0.0.1:14444", whpxPlan.QmpEndpoint);
        Assert.AreEqual("127.0.0.1:14445", whpxPlan.SerialEndpoint);
        Assert.AreEqual("127.0.0.1:14446", whpxPlan.DevChannelEndpoint);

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
        Assert.IsTrue(hvfPlan.DevChannelEndpoint!.EndsWith("dev.sock", StringComparison.Ordinal));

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
    public void Build_AttachDiskAsUsb_EmitsXhciAndUsbStorageWithBootIndexForUefi()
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
            AttachDiskAsUsb = true,
            EnableDevChannel = false,
            VmStateDirectory = vmDir,
        });

        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "qemu-xhci,id=xhci"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "usb-storage,bus=xhci.0,drive=disk0,bootindex=1"));
        Assert.IsFalse(plan.Arguments.Any(a => a.StartsWith("virtio-blk-pci", StringComparison.Ordinal)));
        Assert.IsNull(plan.DevChannelEndpoint);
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
            AttachDiskAsUsb = isUsbDisk,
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
    [DataRow(QemuGpuMode.Software)]
    [DataRow(QemuGpuMode.Venus)]
    public void Build_WithAVgaCard_HasNoOtherGraphicsCard(QemuGpuMode gpuMode)
    {
        QemuLaunchPlan plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            GpuMode = gpuMode,
            HasVgaCard = true,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-vga"),
        });
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "VGA"));
        Assert.DoesNotContain(static argument => argument.StartsWith("virtio-gpu", StringComparison.Ordinal), plan.Arguments);
    }

    [TestMethod]
    public void Build_WithRpcPort_AddsTheSecondSerialPort()
    {
        QemuProfileOptions options = new()
        {
            TargetArchitecture = TargetArchitecture.X64,
            HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.X64,
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-rpc"),
            QmpPort = 14444,
            SerialPort = 14445,
            DevChannelPort = 14446,
        };
        Assert.IsNull(QemuProfileBuilder.Build(options).RpcEndpoint);

        options.RpcPort = 14447;
        var plan = QemuProfileBuilder.Build(options);
        Assert.AreEqual("127.0.0.1:14447", plan.RpcEndpoint);
        Assert.IsTrue(ContainsPair(plan.Arguments, "-chardev", "socket,id=melodyrpc,host=127.0.0.1,port=14447,server=on,wait=off"));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtserialport,bus=vserial0.0,chardev=melodyrpc,name=org.xenoatom.melody.rpc"));

        options.RpcPort = 14446;
        Assert.ThrowsExactly<ArgumentException>(() => QemuProfileBuilder.Build(options));
        options.RpcPort = 14447;
        options.EnableDevChannel = false;
        Assert.ThrowsExactly<ArgumentException>(() => QemuProfileBuilder.Build(options));
    }

    [TestMethod]
    [DataRow(VmNetwork.PcOnly, "user,id=net0,restrict=on,hostfwd=tcp:127.0.0.1:17700-:7700,hostfwd=tcp:127.0.0.1:17701-:80")]
    [DataRow(VmNetwork.Full, "user,id=net0,hostfwd=tcp:127.0.0.1:17700-:7700,hostfwd=tcp:127.0.0.1:17701-:80")]
    public void Build_WithNetwork_OpensPortsOnlyForThisPc(VmNetwork network, string expected)
    {
        var plan = QemuProfileBuilder.Build(new QemuProfileOptions
        {
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody-test-vm-network"),
            Network = network,
            ForwardedPorts = [new(17700, 7700), new(17701, 80)],
        });

        Assert.IsTrue(ContainsPair(plan.Arguments, "-netdev", expected));
        Assert.IsTrue(ContainsPair(plan.Arguments, "-device", "virtio-net-pci,netdev=net0"));
        Assert.DoesNotContain("-nic", plan.Arguments);
    }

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
