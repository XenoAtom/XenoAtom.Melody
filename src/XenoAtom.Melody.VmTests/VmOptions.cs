// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Builder.Qemu;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// What starts the kernel of a virtual machine.
/// </summary>
public enum VmFirmware
{
    /// <summary>
    /// QEMU starts the kernel of <see cref="VmOptions.Image"/>, and shows the read-only image as another disk. This is 2 seconds faster.
    /// An Arm machine always starts through the firmware, as with <see cref="DirectWithVariables"/>.
    /// </summary>
    Direct,

    /// <summary>
    /// As <see cref="Direct"/>, but through the firmware, so that the kernel has its variables. They are new at each start.
    /// </summary>
    DirectWithVariables,

    /// <summary>
    /// The firmware starts the boot loader on <see cref="VmOptions.Disk"/>, as on a real machine. <see cref="VmDisk.FromImageAsync"/> creates such a disk.
    /// </summary>
    Uefi,
}

/// <summary>
/// What a test can choose about its virtual machine. Everything else is as in <c>melody-builder dev</c>.
/// </summary>
public sealed record VmOptions
{
    /// <summary>
    /// Gets what starts the kernel.
    /// </summary>
    public VmFirmware Firmware { get; init; }

    /// <summary>
    /// Gets the image of a direct start. Defaults to <see cref="VmImage.Default"/>. With UEFI, the image is on the disk.
    /// </summary>
    public VmImage? Image { get; init; }

    /// <summary>
    /// Gets the disk for the data of Melody. Without one, the data is in memory and lost at the end.
    /// </summary>
    public VmDisk? Disk { get; init; }

    /// <summary>
    /// Gets another disk, for example one with a new version of Melody. The firmware prefers <see cref="Disk"/>.
    /// </summary>
    public VmDisk? SecondDisk { get; init; }

    /// <summary>
    /// Gets whether the variables of the firmware decide which disk starts, as on a real PC, instead of QEMU, which prefers <see cref="Disk"/>.
    /// </summary>
    public bool FirmwareChoosesDisk { get; init; }

    /// <summary>
    /// Gets arguments that are added at the end of the kernel command line, after <c>melody.confirm_sec=1</c>: a test does not wait
    /// longer for the confirmation. With UEFI, they are the settings of the machine on the disk, so both copies of the system get them.
    /// </summary>
    public IReadOnlyList<string> KernelArguments { get; init; } = [];

    /// <summary>
    /// Gets what the machine reaches. By default, only this PC reaches the machine, so no test depends on what else is in the network.
    /// </summary>
    public VmNetwork Network { get; init; } = VmNetwork.PcOnly;

    /// <summary>
    /// Gets the network cards, as the names of devices in QEMU: <c>igb</c>, <c>e1000e</c>, <c>rtl8139</c>, <c>usb-net</c> or <c>vmxnet3</c>. This PC reaches the machine through the first one. A card
    /// that is not <c>virtio-net-pci</c> needs <see cref="VmImage.Hardware"/>.
    /// </summary>
    public IReadOnlyList<string> Cards { get; init; } = ["virtio-net-pci"];

    /// <summary>
    /// Gets the other end of the cable, for <see cref="VmNetwork.Wire"/>. With <see cref="VmNetwork.PcOnly"/> or <see cref="VmNetwork.Full"/>, the machine needs two <see cref="Cards"/>, and the cable is at the
    /// second one, so this PC still reaches <see cref="MelodyVm.Device"/>.
    /// </summary>
    public VmWire? Wire { get; init; }

    /// <summary>
    /// Gets the TCP ports of the machine that the test connects to, besides the one of <see cref="MelodyVm.Device"/>. <see cref="MelodyVm.GetPort"/> says where each one is on this PC.
    /// </summary>
    public IReadOnlyList<int> ForwardedPorts { get; init; } = [];

    /// <summary>
    /// Gets the address of the machine when a setting gives it another one than DHCP, such as <c>10.0.2.50</c>. The connections of this PC go there.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>
    /// Gets an address that a change of the settings gives to the machine later. This PC then reaches it with <see cref="MelodyVm.NewDevice"/>, which has a port of its own.
    /// </summary>
    public string? NewAddress { get; init; }

    /// <summary>
    /// Gets what the hardware clock shows at the start. It is the time of this PC by default.
    /// </summary>
    public DateTimeOffset? StartTime { get; init; }

    /// <summary>
    /// Gets the memory in MiB.
    /// </summary>
    public int MemoryMiB { get; init; } = 1536;

    /// <summary>
    /// Gets the number of processors.
    /// </summary>
    public int CpuCount { get; init; } = 2;

    /// <summary>
    /// Gets whether the machine has a USB controller, for <see cref="MelodyVm.AddUsbDeviceAsync"/>.
    /// </summary>
    public bool HasUsb { get; init; }

    /// <summary>
    /// Gets whether the keyboard and the pointer are at USB, as at a real machine.
    /// </summary>
    public bool HasUsbInput { get; init; }

    /// <summary>
    /// Gets whether the machine has a serial port. Without one, <see cref="MelodyVm.Console"/> stays empty, and only the screen and the log of Melody tell what happens.
    /// </summary>
    public bool HasSerialPort { get; init; } = true;

    /// <summary>
    /// Gets whether the machine has a graphics card, and so a screen.
    /// </summary>
    public bool HasGraphicsCard { get; init; } = true;

    /// <summary>
    /// Gets the name of a VGA card in QEMU instead of <c>virtio-gpu</c>. With UEFI, the firmware sets up its screen, as on a real PC. The images have a driver for <c>VGA</c>, and none for
    /// <c>vmware-svga</c>. A machine for Arm has <c>ramfb</c> instead of any of them, for which there is no driver either.
    /// </summary>
    public string? VgaCard { get; init; }

    /// <summary>
    /// Gets whether QEMU also shows the screen over VNC, for <see cref="MelodyVm.ReadCursorAsync"/>.
    /// </summary>
    public bool HasVnc { get; init; }

    /// <summary>
    /// Gets whether the tools on the PC know the machine as a virtual one, as they know that of <c>dev</c>. They then have a control port of QEMU of their own, because each one has only one user.
    /// </summary>
    public bool IsVirtualForTools { get; init; }

    /// <summary>
    /// Gets whether the test makes the kernel panic, or reads about a panic. Otherwise the text of one ends each wait for the console with a failure.
    /// </summary>
    public bool ExpectPanic { get; init; }

    /// <summary>
    /// Gets whether the test takes about a minute or more. It then gets a free place before the other tests, so that the run does not end with this test alone.
    /// </summary>
    public bool IsLongTest { get; init; }

    /// <summary>
    /// Gets what returns the ports for one attempt to start QEMU.
    /// </summary>
    internal Func<int, int[]> FindPorts { get; init; } = MelodyVm.FindFreePorts;
}
