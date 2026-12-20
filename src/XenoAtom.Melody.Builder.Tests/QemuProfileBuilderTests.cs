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
    public void Build_WindowsX64_GeneratesQ35WhpxAndTcgProfilesWithTtyS0OfflineAndPrivateEndpoints()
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
            Offline = true,
            QmpPort = 14444,
            SerialPort = 14445,
            DevChannelPort = 14446,
        });

        Assert.AreEqual("whpx", whpxPlan.ResolvedAccelerator);
        Assert.IsTrue(whpxPlan.Arguments.Contains("q35,accel=whpx,kernel-irqchip=off"));
        Assert.IsTrue(ContainsPair(whpxPlan.Arguments, "-cpu", "qemu64,+sse4.2,+popcnt,+avx"));
        Assert.IsTrue(whpxPlan.Arguments.Any(a => a.Contains("console=ttyS0", StringComparison.Ordinal) && a.Contains("rdinit=/init", StringComparison.Ordinal)));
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
            Offline = true,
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
