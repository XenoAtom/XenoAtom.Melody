// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Builder.Qemu;

/// <summary>
/// Host operating system family used to select QEMU accelerator and transport defaults.
/// </summary>
public enum HostPlatform
{
    /// <summary>Microsoft Windows.</summary>
    Windows,

    /// <summary>Apple macOS.</summary>
    MacOS,

    /// <summary>Linux.</summary>
    Linux,
}

/// <summary>
/// QEMU CPU virtualization accelerator selection.
/// </summary>
public enum QemuAccelerator
{
    /// <summary>Automatically choose the best host accelerator with TCG fallback.</summary>
    Auto,

    /// <summary>Pure software TCG emulation.</summary>
    Tcg,

    /// <summary>Windows Hypervisor Platform (<c>whpx</c>).</summary>
    Whpx,

    /// <summary>macOS Hypervisor.framework (<c>hvf</c>).</summary>
    Hvf,

    /// <summary>Linux KVM (<c>kvm</c>).</summary>
    Kvm,
}

/// <summary>
/// Format of a disk image file.
/// </summary>
public enum QemuDiskFormat
{
    /// <summary>The bytes of the disk.</summary>
    Raw,

    /// <summary>The format of QEMU, which can contain only the changes to another file.</summary>
    Qcow2,
}

/// <summary>
/// Where a disk is connected.
/// </summary>
public enum QemuDiskBus
{
    /// <summary>A disk that only virtual machines have, <c>virtio-blk-pci</c>.</summary>
    Virtio,

    /// <summary>A stick at a USB 3 controller.</summary>
    Usb,

    /// <summary>An NVMe disk.</summary>
    Nvme,

    /// <summary>A disk at a SATA controller.</summary>
    Sata,
}

/// <summary>
/// How fast a disk is at most.
/// </summary>
/// <param name="ReadBytesPerSecond">The bytes that it reads in a second.</param>
/// <param name="ReadsPerSecond">How many reads it does in a second, whatever their size is.</param>
public readonly record struct QemuDiskSpeed(long ReadBytesPerSecond, int ReadsPerSecond);

/// <summary>
/// The ports of this PC that are the two ends of a <see cref="VmNetwork.Wire"/>. Each datagram is one Ethernet frame.
/// </summary>
/// <param name="VmPort">The UDP port of QEMU on <c>127.0.0.1</c>.</param>
/// <param name="PcPort">The UDP port of the program at the other end, on <c>127.0.0.1</c>.</param>
public readonly record struct QemuWire(int VmPort, int PcPort);

/// <summary>
/// GPU presentation backend requested for QEMU virtual machines.
/// </summary>
public enum QemuGpuMode
{
    /// <summary>Portable 2D <c>virtio-gpu-pci</c> with guest Lavapipe software Vulkan (cross-host baseline).</summary>
    Software,

    /// <summary>Hardware-accelerated <c>virtio-gpu-gl-pci</c> with Mesa Venus Vulkan passthrough (<c>blob=on,venus=on</c>, Linux host + virglrenderer render server).</summary>
    Venus,

    /// <summary>Use <see cref="Venus"/> when host QEMU + virglrenderer + DRM render node qualify; otherwise fall back cleanly to <see cref="Software"/>.</summary>
    Auto,
}

/// <summary>
/// Diagnostic outcome from probing whether the current host and QEMU binary can run Venus GPU acceleration.
/// </summary>
/// <param name="IsSupported">Whether host QEMU and OS satisfy Venus prerequisites.</param>
/// <param name="Reason">Human-readable summary of qualification or why Venus is unavailable on this host.</param>
public sealed record QemuVenusProbeResult(bool IsSupported, string Reason);

/// <summary>
/// Transport style used for private per-VM QMP and serial channels.
/// </summary>
public enum QemuControlTransport
{
    /// <summary>Unix domain sockets inside the private per-VM runtime directory (default on Linux/macOS).</summary>
    UnixSocket,

    /// <summary>Loopback TCP endpoints bound strictly to <c>127.0.0.1</c> (default on Windows).</summary>
    LoopbackTcp,
}

/// <summary>
/// Typed configuration for generating a QEMU launch profile.
/// </summary>
public sealed class QemuProfileOptions
{
    /// <summary>
    /// Gets or sets the target guest architecture (<see cref="TargetArchitecture.X64"/> or <see cref="TargetArchitecture.Arm64"/>).
    /// </summary>
    public TargetArchitecture TargetArchitecture { get; set; } = TargetArchitecture.X64;

    /// <summary>
    /// Gets or sets the host platform. Defaults to the current runtime OS.
    /// </summary>
    public HostPlatform HostPlatform { get; set; } = DetectCurrentHostPlatform();

    /// <summary>
    /// Gets or sets the host CPU architecture. Defaults to <see cref="RuntimeInformation.OSArchitecture"/>.
    /// </summary>
    public Architecture HostArchitecture { get; set; } = RuntimeInformation.OSArchitecture;

    /// <summary>
    /// Gets or sets the requested accelerator (defaults to <see cref="QemuAccelerator.Auto"/>).
    /// </summary>
    public QemuAccelerator Accelerator { get; set; } = QemuAccelerator.Auto;

    /// <summary>
    /// Gets or sets whether host virtualization acceleration is actually available (when <see langword="false"/>, <see cref="QemuAccelerator.Auto"/> falls back to <c>tcg</c>).
    /// </summary>
    public bool HostAccelerationAvailable { get; set; } = true;

    /// <summary>
    /// Gets or sets an explicit QEMU executable path. When null, <see cref="QemuProfileBuilder.FindQemuExecutable"/> is used.
    /// </summary>
    public string? QemuExecutablePath { get; set; }

    /// <summary>
    /// Gets or sets the guest RAM size in MiB. Defaults to 1024 MiB.
    /// </summary>
    public int MemoryMiB { get; set; } = 1024;

    /// <summary>
    /// Gets or sets the virtual CPU count. Defaults to 2.
    /// </summary>
    public int CpuCount { get; set; } = 2;

    /// <summary>
    /// Gets or sets the direct-boot kernel image path (optional when UEFI disk booting).
    /// </summary>
    public string? KernelPath { get; set; }

    /// <summary>
    /// Gets or sets the direct-boot initramfs image path (optional when UEFI disk booting).
    /// </summary>
    public string? InitramfsPath { get; set; }

    /// <summary>
    /// Gets or sets optional extra kernel command-line arguments appended to the default console and <c>rdinit=/init</c>.
    /// </summary>
    public string? ExtraKernelCommandLine { get; set; }

    /// <summary>
    /// Gets or sets an optional read-only EROFS OS image path attached via <c>virtio-blk-pci</c>
    /// (<c>readonly=on,serial=melody-os</c>) so Stage 1 mounts <c>/usr</c> demand-paged from block storage.
    /// </summary>
    public string? OsImagePath { get; set; }

    /// <summary>
    /// Gets or sets an optional disk image path. With a firmware and without a kernel, the machine starts from it.
    /// </summary>
    public string? DiskImagePath { get; set; }

    /// <summary>
    /// Gets or sets whether the firmware starts <see cref="DiskImagePath"/> before all other disks. Defaults to <see langword="true"/>. Otherwise its own variables decide, as on a real PC.
    /// </summary>
    public bool PrefersDisk { get; set; } = true;

    /// <summary>
    /// Gets or sets the format of <see cref="DiskImagePath"/>. Defaults to <see cref="QemuDiskFormat.Raw"/>.
    /// </summary>
    public QemuDiskFormat DiskImageFormat { get; set; }

    /// <summary>
    /// Gets or sets the path of an optional second disk. The firmware prefers <see cref="DiskImagePath"/>.
    /// </summary>
    public string? SecondDiskImagePath { get; set; }

    /// <summary>
    /// Gets or sets what the hardware clock shows at the start, for a machine whose clock is wrong. It is the time of this PC by default.
    /// </summary>
    public DateTimeOffset? StartTime { get; set; }

    /// <summary>
    /// Gets or sets the format of <see cref="SecondDiskImagePath"/>. Defaults to <see cref="QemuDiskFormat.Raw"/>.
    /// </summary>
    public QemuDiskFormat SecondDiskImageFormat { get; set; }

    /// <summary>
    /// Gets or sets where <see cref="DiskImagePath"/> is connected. Defaults to <see cref="QemuDiskBus.Virtio"/>.
    /// </summary>
    public QemuDiskBus DiskBus { get; set; }

    /// <summary>
    /// Gets or sets how fast <see cref="DiskImagePath"/> is, or <see langword="null"/> for the speed of this PC.
    /// </summary>
    public QemuDiskSpeed? DiskSpeed { get; set; }

    /// <summary>
    /// Gets or sets how fast <see cref="SecondDiskImagePath"/> is, or <see langword="null"/> for the speed of this PC.
    /// </summary>
    public QemuDiskSpeed? SecondDiskSpeed { get; set; }

    /// <summary>
    /// Gets or sets where <see cref="SecondDiskImagePath"/> is connected. Defaults to <see cref="QemuDiskBus.Virtio"/>.
    /// </summary>
    public QemuDiskBus SecondDiskBus { get; set; }

    /// <summary>
    /// Gets or sets whether the machine has a USB controller (<c>xhci.0</c>), to which devices can be added while it runs. With something at USB, it always has one.
    /// </summary>
    public bool HasUsbController { get; set; }

    /// <summary>
    /// Gets or sets whether the keyboard and the pointer are at USB, as at a real machine, instead of <c>virtio</c>.
    /// </summary>
    public bool HasUsbInput { get; set; }

    /// <summary>
    /// Gets or sets whether the machine has a serial port. Defaults to <see langword="true"/>. Without one, as most PCs, its log file stays empty.
    /// </summary>
    public bool HasSerialPort { get; set; } = true;

    /// <summary>
    /// Gets or sets the name of a VGA card in QEMU (on Arm, it is always <c>ramfb</c>) instead of <c>virtio-gpu</c>, such as <c>VGA</c>. The firmware sets up a screen on it that the kernel can use without a driver for the card, as on
    /// a real PC. It has no Venus, and the size of the screen is that of the firmware.
    /// </summary>
    public string? VgaCard { get; set; }

    /// <summary>
    /// Gets or sets whether to disable the unused ICH9 AHCI SATA controller on x64 <c>q35</c> (<c>sata=off</c>),
    /// avoiding ~350 ms of empty 6-port SATA link-down probing during Stage 1 coldplug.
    /// </summary>
    public bool DisableSata { get; set; }

    /// <summary>
    /// Gets or sets whether to append <c>loglevel=3</c> to the kernel command line to reduce synchronous
    /// serial console boot output while still printing kernel errors and all Melody Stage 1/2 logs.
    /// </summary>
    public bool QuietKernel { get; set; }

    /// <summary>
    /// Gets or sets an optional read-only UEFI firmware code path (OVMF_CODE.fd / AAVMF_CODE.fd).
    /// </summary>
    public string? FirmwareCodePath { get; set; }

    /// <summary>
    /// Gets or sets an optional private writable UEFI NVRAM variables file path for this VM instance.
    /// </summary>
    public string? FirmwareVarsPath { get; set; }

    /// <summary>
    /// Gets or sets the private per-VM runtime state directory (holds sockets, serial logs, and NVRAM state).
    /// </summary>
    public required string VmStateDirectory { get; init; }

    /// <summary>
    /// Gets or sets what the VM reaches. Defaults to <see cref="VmNetwork.None"/>.
    /// </summary>
    public VmNetwork Network { get; set; }

    /// <summary>
    /// Gets or sets the network cards, as the names of devices in QEMU, such as <c>igb</c>. Defaults to one <c>virtio-net-pci</c>. Each one after the first has a network of its own,
    /// <c>10.0.3.0/24</c> and so on.
    /// </summary>
    public IReadOnlyList<string> NetworkCards { get; set; } = ["virtio-net-pci"];

    /// <summary>
    /// Gets or sets the ends of the cable of <see cref="VmNetwork.Wire"/>. With a network of QEMU, the VM has two cards, and the cable is at the second one.
    /// </summary>
    public QemuWire? Wire { get; set; }

    /// <summary>
    /// Gets or sets the ports of the VM that programs on this PC reach, through its first card. They need a <see cref="Network"/> of QEMU.
    /// </summary>
    public IReadOnlyList<ForwardedPort> ForwardedPorts { get; set; } = [];

    /// <summary>
    /// Gets or sets whether the machine has a graphics card, and so a screen. Defaults to <see langword="true"/>.
    /// </summary>
    public bool HasGraphicsCard { get; set; } = true;

    /// <summary>
    /// Gets or sets the requested QEMU GPU mode (defaults to <see cref="QemuGpuMode.Software"/>).
    /// </summary>
    public QemuGpuMode GpuMode { get; set; } = QemuGpuMode.Software;

    /// <summary>
    /// Gets or sets whether host Venus GPU passthrough is available (used when <see cref="GpuMode"/> is <see cref="QemuGpuMode.Auto"/>).
    /// </summary>
    public bool VenusHostAvailable { get; set; }

    /// <summary>
    /// Gets or sets the <c>hostmem</c> window size in MiB for <c>virtio-gpu-gl-pci</c> Venus blobs. Defaults to 256 MiB.
    /// </summary>
    public int VenusHostMemMiB { get; set; } = 256;

    /// <summary>
    /// Gets or sets whether to run headless (<c>-display none</c>) instead of windowed graphics. Defaults to <see langword="true"/>.
    /// </summary>
    public bool Headless { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional initial <c>virtio-gpu-pci</c> display width in pixels (must be paired with <see cref="DisplayHeight"/>).
    /// </summary>
    public int? DisplayWidth { get; set; }

    /// <summary>
    /// Gets or sets an optional initial <c>virtio-gpu-pci</c> display height in pixels (must be paired with <see cref="DisplayWidth"/>).
    /// </summary>
    public int? DisplayHeight { get; set; }

    /// <summary>
    /// Gets or sets the transport used for QMP and the serial console.
    /// When null, defaults to <see cref="QemuControlTransport.LoopbackTcp"/> on Windows and <see cref="QemuControlTransport.UnixSocket"/> on Unix.
    /// </summary>
    public QemuControlTransport? ControlTransport { get; set; }

    /// <summary>
    /// Gets or sets the loopback TCP port for QMP when using <see cref="QemuControlTransport.LoopbackTcp"/>.
    /// </summary>
    public int QmpPort { get; set; } = 4444;

    /// <summary>
    /// Gets or sets the loopback TCP port for the serial console when using <see cref="QemuControlTransport.LoopbackTcp"/>.
    /// </summary>
    public int SerialPort { get; set; } = 4445;

    /// <summary>
    /// Gets or sets the <c>pairing.json</c> that lets this PC in, or <see langword="null"/> when no PC can come in. The VM reads it from its firmware, so it is not in the command line, which every user
    /// of the PC sees.
    /// </summary>
    public string? PairingFilePath { get; set; }

    /// <summary>
    /// Gets or sets whether to emit QEMU 11.2+ <c>-object monitor-qmp,id=qmp-mon0,chardev=qmp0</c>
    /// instead of the deprecated <c>-mon chardev=qmp0,mode=control</c>.
    /// Defaults to <see langword="false"/> for backward compatibility with QEMU 8–10.
    /// </summary>
    public bool UseQmpMonitorObject { get; set; }

    /// <summary>
    /// Detects the current host OS platform.
    /// </summary>
    /// <returns>The detected <see cref="HostPlatform"/>.</returns>
    public static HostPlatform DetectCurrentHostPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return HostPlatform.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return HostPlatform.MacOS;
        }

        return HostPlatform.Linux;
    }

    /// <summary>
    /// Gets the guest architecture that this computer runs without emulation. The CPU counts, also when this process is itself emulated.
    /// </summary>
    /// <returns><see cref="TargetArchitecture.Arm64"/> on an ARM64 computer; otherwise <see cref="TargetArchitecture.X64"/>.</returns>
    public static TargetArchitecture DetectNativeGuestArchitecture() => GetNativeGuestArchitecture(RuntimeInformation.OSArchitecture);

    internal static TargetArchitecture GetNativeGuestArchitecture(Architecture host) => host == Architecture.Arm64 ? TargetArchitecture.Arm64 : TargetArchitecture.X64;
}

/// <summary>
/// Complete typed launch specification for a single QEMU VM instance.
/// </summary>
/// <param name="ExecutablePath">Path to <c>qemu-system-x86_64</c> or <c>qemu-system-aarch64</c>.</param>
/// <param name="Arguments">Exact argument vector passed directly via <c>ProcessStartInfo.ArgumentList</c> (no shell quoting).</param>
/// <param name="ResolvedAccelerator">Selected accelerator string (<c>whpx</c>, <c>hvf</c>, <c>kvm</c>, or <c>tcg</c>).</param>
/// <param name="VmStateDirectory">Private per-VM state directory.</param>
/// <param name="QmpEndpoint">Private QMP endpoint string (Unix socket path or <c>127.0.0.1:port</c>).</param>
/// <param name="SerialEndpoint">Private serial endpoint string (Unix socket path or <c>127.0.0.1:port</c>).</param>
/// <param name="SerialLogPath">Path to the captured serial log file inside <paramref name="VmStateDirectory"/>.</param>
/// <param name="ResolvedGpuMode">Resolved GPU mode (<see cref="QemuGpuMode.Software"/> or <see cref="QemuGpuMode.Venus"/>).</param>
public sealed record QemuLaunchPlan(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string ResolvedAccelerator,
    string VmStateDirectory,
    string QmpEndpoint,
    string SerialEndpoint,
    string SerialLogPath,
    QemuGpuMode ResolvedGpuMode = QemuGpuMode.Software);

/// <summary>
/// Builds cross-platform, typed QEMU argument vectors for Windows x64, macOS arm64, and Linux x64/arm64 hosts.
/// </summary>
public static class QemuProfileBuilder
{
    /// <summary>
    /// The name of the first network card for QMP, such as for <c>set_link</c>.
    /// </summary>
    internal const string NetworkCardName = "net0";

    /// <summary>
    /// Builds a deterministic <see cref="QemuLaunchPlan"/> from <paramref name="options"/>.
    /// </summary>
    /// <param name="options">Profile options.</param>
    /// <returns>A complete <see cref="QemuLaunchPlan"/>.</returns>
    public static QemuLaunchPlan Build(QemuProfileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.VmStateDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MemoryMiB);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.CpuCount);
        if (!Enum.IsDefined(options.TargetArchitecture) || !Enum.IsDefined(options.HostPlatform) ||
            !Enum.IsDefined(options.Accelerator) || !Enum.IsDefined(options.GpuMode) ||
            !Enum.IsDefined(options.DiskImageFormat) || !Enum.IsDefined(options.SecondDiskImageFormat) || !Enum.IsDefined(options.Network) ||
            !Enum.IsDefined(options.DiskBus) || !Enum.IsDefined(options.SecondDiskBus) ||
            (options.ControlTransport is { } control && !Enum.IsDefined(control)))
            throw new ArgumentException("Unsupported QEMU profile enum value.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.VenusHostMemMiB);
        if (options.FirmwareVarsPath is not null && options.FirmwareCodePath is null)
            throw new ArgumentException("Firmware variables require a firmware code image.", nameof(options));
        if (options.InitramfsPath is not null && options.KernelPath is null)
            throw new ArgumentException("An initramfs requires a direct-boot kernel.", nameof(options));

        var vmDir = Path.GetFullPath(options.VmStateDirectory);
        var transport = options.ControlTransport ?? (options.HostPlatform == HostPlatform.Windows
            ? QemuControlTransport.LoopbackTcp
            : QemuControlTransport.UnixSocket);

        if (options.ForwardedPorts.Count > 0 && options.Network is VmNetwork.None or VmNetwork.Wire)
            throw new ArgumentException("A forwarded port needs a network.", nameof(options));
        int wiredCard = options.Network == VmNetwork.Wire ? 0 : 1; // Beside a network of QEMU, which has the first one
        if (options.Wire is null ? options.Network == VmNetwork.Wire : options.Network == VmNetwork.None || options.NetworkCards.Count != wiredCard + 1)
            throw new ArgumentException("A cable needs its two ends, and connects one card, which is the last one.", nameof(options));
        if (options.Network != VmNetwork.None && (options.NetworkCards.Count == 0 || options.NetworkCards.Any(static card => string.IsNullOrEmpty(card) || !card.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))))
            throw new ArgumentException("A network needs cards, which have the names of devices in QEMU.", nameof(options));

        List<int> ports = [.. options.ForwardedPorts.Select(static port => port.PcPort)];
        if (transport == QemuControlTransport.LoopbackTcp) ports.AddRange([options.QmpPort, options.SerialPort]);

        if (ports.Concat(options.ForwardedPorts.Select(static port => port.VmPort)).Any(static port => port is < 1 or > 65535))
            throw new ArgumentOutOfRangeException(nameof(options), "TCP ports must be in 1..65535.");
        if (ports.Distinct().Count() != ports.Count) throw new ArgumentException("The ports of this PC must be distinct.", nameof(options));

        var accel = ResolveAccelerator(options);
        var resolvedGpuMode = options.GpuMode switch
        {
            QemuGpuMode.Venus => QemuGpuMode.Venus,
            QemuGpuMode.Auto => options.VenusHostAvailable ? QemuGpuMode.Venus : QemuGpuMode.Software,
            _ => QemuGpuMode.Software,
        };
        var isX64 = options.TargetArchitecture == TargetArchitecture.X64;

        var machine = isX64
            ? (accel == "whpx" ? "q35,accel=whpx,kernel-irqchip=off" : $"q35,accel={accel}")
            : $"virt,accel={accel}";
        if (isX64 && options.DisableSata)
        {
            machine += ",sata=off";
        }
        if (resolvedGpuMode == QemuGpuMode.Venus && options.HostPlatform == HostPlatform.Linux)
        {
            machine += ",memory-backend=melody-ram";
        }
        var cpu = accel switch
        {
            "kvm" or "hvf" => "host",
            // WHPX has no "host" model. The libraries of .NET 11 are compiled for x86-64-v3: without all of its features, the runtime
            // ignores that code and compiles the methods again at each start.
            "whpx" => "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt,+xsave,+avx,+rdrand,+avx2,+bmi1,+bmi2,+f16c,+fma,+abm,+movbe",
            _ => "max",
        };
        var consoleDevice = isX64 ? "ttyS0" : "ttyAMA0";

        var executable = !string.IsNullOrWhiteSpace(options.QemuExecutablePath)
            ? options.QemuExecutablePath
            : FindQemuExecutable(options.TargetArchitecture, options.HostPlatform)
              ?? GetDefaultExecutableName(options.TargetArchitecture, options.HostPlatform);

        var args = new List<string>
        {
            "-nodefaults",
            "-no-user-config",
            "-machine", machine,
            "-cpu", cpu,
            "-smp", options.CpuCount.ToString(),
            "-m", $"{options.MemoryMiB}M",
        };

        if (options.StartTime is { } startTime)
        {
            args.Add("-rtc");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"base={startTime.UtcDateTime:yyyy-MM-ddTHH:mm:ss}"));
        }

        if (resolvedGpuMode == QemuGpuMode.Venus && options.HostPlatform == HostPlatform.Linux)
        {
            args.Add("-object");
            args.Add($"memory-backend-memfd,id=melody-ram,size={options.MemoryMiB}M,share=on");
        }

        // Display backend
        if (resolvedGpuMode == QemuGpuMode.Venus)
        {
            args.Add("-display");
            if (options.Headless)
            {
                args.Add("egl-headless,gl=on");
            }
            else
            {
                args.Add(options.HostPlatform == HostPlatform.Linux ? "gtk,gl=on" : "sdl,gl=on");
            }
        }
        else if (options.Headless)
        {
            args.Add("-display");
            args.Add("none");
        }

        // UEFI firmware (read-only code + private per-VM NVRAM vars)
        if (!string.IsNullOrWhiteSpace(options.FirmwareCodePath))
        {
            args.Add("-drive");
            args.Add($"if=pflash,format=raw,readonly=on,file={EscapeOptionPath(options.FirmwareCodePath)}");

            if (!string.IsNullOrWhiteSpace(options.FirmwareVarsPath))
            {
                args.Add("-drive");
                args.Add($"if=pflash,format=raw,file={EscapeOptionPath(options.FirmwareVarsPath)}");
            }
        }

        // Direct kernel / initramfs boot
        if (!string.IsNullOrWhiteSpace(options.KernelPath))
        {
            args.Add("-kernel");
            args.Add(Path.GetFullPath(options.KernelPath));

            if (!string.IsNullOrWhiteSpace(options.InitramfsPath))
            {
                args.Add("-initrd");
                args.Add(Path.GetFullPath(options.InitramfsPath));
            }

            var cmdline = $"console={consoleDevice} rdinit=/init {KernelCommandLine.Shared}";
            if (options.QuietKernel)
            {
                cmdline += " loglevel=3";
            }
            if (!string.IsNullOrWhiteSpace(options.ExtraKernelCommandLine))
            {
                cmdline = $"{cmdline} {options.ExtraKernelCommandLine.Trim()}";
            }

            args.Add("-append");
            args.Add(cmdline);
        }

        // Optional read-only EROFS OS rootfs image (demand-paged /usr + prebuilt generations)
        if (!string.IsNullOrWhiteSpace(options.OsImagePath))
        {
            args.Add("-drive");
            // On macOS, the lock of .NET on a file that it reads, for example for an update, would stop QEMU. Nobody writes this file.
            var locking = options.HostPlatform == HostPlatform.MacOS ? "file.locking=off," : "";
            args.Add($"id=os0,if=none,format=raw,readonly=on,{locking}file={EscapeOptionPath(options.OsImagePath)}");
            args.Add("-device");
            args.Add("virtio-blk-pci,drive=os0,serial=melody-os");
        }

        bool hasDisk = !string.IsNullOrWhiteSpace(options.DiskImagePath), hasSecondDisk = !string.IsNullOrWhiteSpace(options.SecondDiskImagePath);
        QemuDiskBus[] diskBuses = [.. (QemuDiskBus[])(hasDisk ? [options.DiskBus] : []), .. (QemuDiskBus[])(hasSecondDisk ? [options.SecondDiskBus] : [])];
        if (options.HasUsbController || options.HasUsbInput || diskBuses.Contains(QemuDiskBus.Usb) || (options.Network != VmNetwork.None && options.NetworkCards.Any(IsAtUsb)))
        {
            args.Add("-device");
            args.Add("qemu-xhci,id=xhci");
        }
        if (diskBuses.Contains(QemuDiskBus.Sata))
        {
            args.Add("-device");
            args.Add("ich9-ahci,id=ahci"); // Not the one of the machine, which DisableSata removes.
        }

        if (hasDisk)
        {
            bool isBootDisk = options.PrefersDisk && !string.IsNullOrWhiteSpace(options.FirmwareCodePath) && string.IsNullOrWhiteSpace(options.KernelPath);
            AddDisk(args, 0, FormatDiskFile(options.DiskImagePath!, options.DiskImageFormat), options.DiskBus, isBootDisk, options.DiskSpeed);
        }
        if (hasSecondDisk) AddDisk(args, 1, FormatDiskFile(options.SecondDiskImagePath!, options.SecondDiskImageFormat), options.SecondDiskBus, isBootDisk: false, options.SecondDiskSpeed);

        // Core Melody V1 virtio devices: GPU (2D software or GL+Venus hardware), keyboard, tablet, RNG
        if (options.VgaCard is { } vgaCard)
        {
            args.Add("-device");
            args.Add(options.TargetArchitecture == TargetArchitecture.Arm64 ? "ramfb" : vgaCard); // The firmware for Arm has no driver for VGA.
        }
        else if (options.HasGraphicsCard)
        {
            var gpuDevice = resolvedGpuMode == QemuGpuMode.Venus ? $"virtio-gpu-gl-pci,blob=on,venus=on,hostmem={options.VenusHostMemMiB}M" : "virtio-gpu-pci";
            if (options.DisplayWidth is int width && options.DisplayHeight is int height && width > 0 && height > 0) gpuDevice += $",xres={width},yres={height}";
            args.Add("-device");
            args.Add(gpuDevice);
        }

        args.Add("-device");
        args.Add(options.HasUsbInput ? "usb-kbd,bus=xhci.0" : "virtio-keyboard-pci");
        args.Add("-device");
        args.Add(options.HasUsbInput ? "usb-tablet,bus=xhci.0" : "virtio-tablet-pci");
        args.Add("-object");
        args.Add("rng-builtin,id=rng0");
        args.Add("-device");
        args.Add("virtio-rng-pci,rng=rng0");

        // The machine q35 has a watchdog of its own, and virt has none.
        if (options.TargetArchitecture == TargetArchitecture.Arm64)
        {
            args.Add("-device");
            args.Add("i6300esb");
        }

        if (options.PairingFilePath is not null)
        {
            args.Add("-fw_cfg");
            args.Add($"name={PairingFile.FirmwareName},file={EscapeOptionPath(options.PairingFilePath)}");
        }

        if (options.Network == VmNetwork.None)
        {
            args.Add("-nic");
            args.Add("none");
        }
        else
        {
            for (var index = 0; index < options.NetworkCards.Count; index++)
            {
                var name = index == 0 ? NetworkCardName : $"net{index}";
                string network;
                if (options.Wire is { } wire && index == wiredCard)
                {
                    network = $"dgram,id={name},local.type=inet,local.host=127.0.0.1,local.port={wire.VmPort},remote.type=inet,remote.host=127.0.0.1,remote.port={wire.PcPort}";
                }
                else
                {
                    network = $"user,id={name}";
                    if (index > 0) network += $",net=10.0.{index + 2}.0/24";
                    if (options.Network == VmNetwork.PcOnly) network += ",restrict=on";
                    if (index == 0) foreach (var port in options.ForwardedPorts) network += $",hostfwd=tcp:127.0.0.1:{port.PcPort}-{port.VmAddress}:{port.VmPort}";
                }

                args.Add("-netdev");
                args.Add(network);
                args.Add("-device");
                // The ROM of a PCI card starts a PC from the network, which Melody never does. It only has code for x64 PCs, which the firmware for Arm refuses with an error.
                args.Add($"{options.NetworkCards[index]},{(IsAtUsb(options.NetworkCards[index]) ? "bus=xhci.0" : "romfile=")},netdev={name}");
            }
        }

        // Private per-VM QMP and serial endpoints
        var serialLogPath = Path.Combine(vmDir, "serial.log");
        string qmpEndpoint;
        string serialEndpoint;

        if (transport == QemuControlTransport.UnixSocket)
        {
            qmpEndpoint = Path.Combine(vmDir, "qmp.sock");
            serialEndpoint = Path.Combine(vmDir, "serial.sock");

            args.Add("-chardev");
            args.Add($"socket,id=qmp0,path={EscapeOptionPath(qmpEndpoint)},server=on,wait=off");
            if (options.UseQmpMonitorObject)
            {
                args.Add("-object");
                args.Add("monitor-qmp,id=qmp-mon0,chardev=qmp0");
            }
            else
            {
                args.Add("-mon");
                args.Add("chardev=qmp0,mode=control");
            }

            AddSerialPort($"socket,id=serial0,path={EscapeOptionPath(serialEndpoint)},server=on,wait=off");
        }
        else
        {
            qmpEndpoint = $"127.0.0.1:{options.QmpPort}";
            serialEndpoint = $"127.0.0.1:{options.SerialPort}";

            args.Add("-chardev");
            args.Add($"socket,id=qmp0,host=127.0.0.1,port={options.QmpPort},server=on,wait=off");
            if (options.UseQmpMonitorObject)
            {
                args.Add("-object");
                args.Add("monitor-qmp,id=qmp-mon0,chardev=qmp0");
            }
            else
            {
                args.Add("-mon");
                args.Add("chardev=qmp0,mode=control");
            }

            AddSerialPort($"socket,id=serial0,host=127.0.0.1,port={options.SerialPort},server=on,wait=off");
        }

        return new QemuLaunchPlan(
            ExecutablePath: executable,
            Arguments: args,
            ResolvedAccelerator: accel,
            VmStateDirectory: vmDir,
            QmpEndpoint: qmpEndpoint,
            SerialEndpoint: serialEndpoint,
            SerialLogPath: serialLogPath,
            ResolvedGpuMode: resolvedGpuMode);

        // The empty log file without a port still says that this QEMU runs, and has its control port.
        void AddSerialPort(string channel)
        {
            args.Add("-chardev");
            args.Add($"{(options.HasSerialPort ? channel : "null,id=serial0")},logfile={EscapeOptionPath(serialLogPath)},logappend=off");
            if (!options.HasSerialPort) return;
            args.Add("-serial");
            args.Add("chardev:serial0");
        }
    }

    private static bool IsAtUsb(string device) => device.StartsWith("usb-", StringComparison.Ordinal);

    private static void AddDisk(List<string> args, int number, string file, QemuDiskBus bus, bool isBootDisk, QemuDiskSpeed? speed)
    {
        var drive = $"id=disk{number},if=none,{file}";
        if (speed is { } limit) drive += string.Create(CultureInfo.InvariantCulture, $",throttling.bps-read={limit.ReadBytesPerSecond},throttling.iops-read={limit.ReadsPerSecond}");
        args.Add("-drive");
        args.Add(drive);
        args.Add("-device");
        args.Add($"{bus switch
        {
            QemuDiskBus.Usb => "usb-storage,bus=xhci.0,removable=on",
            QemuDiskBus.Nvme => $"nvme,serial=melody-{number}",
            QemuDiskBus.Sata => $"ide-hd,bus=ahci.{number}",
            _ => "virtio-blk-pci",
        }},drive=disk{number}{(isBootDisk ? ",bootindex=1" : "")}");
    }

    private static string FormatDiskFile(string path, QemuDiskFormat format)
        => $"format={(format == QemuDiskFormat.Qcow2 ? "qcow2" : "raw")},file={EscapeOptionPath(path)}";

    internal static string EscapeOptionPath(string path)
        => Path.GetFullPath(path).Replace(",", ",,", StringComparison.Ordinal);

    /// <summary>
    /// Auto-detects the QEMU system binary for <paramref name="targetArchitecture"/> on <paramref name="hostPlatform"/>
    /// by inspecting <c>MELODY_QEMU_PATH</c>, <c>PATH</c>, and standard Windows/macOS install locations.
    /// </summary>
    /// <param name="targetArchitecture">Target guest architecture.</param>
    /// <param name="hostPlatform">Host platform.</param>
    /// <returns>Full path to the QEMU executable if found; otherwise <see langword="null"/>.</returns>
    public static string? FindQemuExecutable(TargetArchitecture targetArchitecture, HostPlatform? hostPlatform = null)
    {
        var platform = hostPlatform ?? QemuProfileOptions.DetectCurrentHostPlatform();
        var exeName = GetDefaultExecutableName(targetArchitecture, platform);

        var envOverride = Environment.GetEnvironmentVariable("MELODY_QEMU_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            if (File.Exists(envOverride))
            {
                return Path.GetFullPath(envOverride);
            }

            var inEnvDir = Path.Combine(envOverride, exeName);
            if (File.Exists(inEnvDir))
            {
                return Path.GetFullPath(inEnvDir);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        if (platform == HostPlatform.Windows)
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var dir in new[]
            {
                @"C:\Program Files\qemu",
                string.IsNullOrEmpty(programFiles) ? string.Empty : Path.Combine(programFiles, "qemu"),
                string.IsNullOrEmpty(localAppData) ? string.Empty : Path.Combine(localAppData, "Programs", "qemu"),
            })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        else if (platform == HostPlatform.MacOS)
        {
            foreach (var brewDir in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
            {
                var candidate = Path.Combine(brewDir, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        else if (platform == HostPlatform.Linux)
        {
            foreach (var linuxDir in new[] { "/usr/bin", "/usr/local/bin", "/usr/libexec" })
            {
                var candidate = Path.Combine(linuxDir, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Probes whether hardware virtualization acceleration is usable on the current host
    /// (for example <c>/dev/kvm</c> read/write access on Linux).
    /// </summary>
    /// <param name="hostPlatform">Optional host platform override.</param>
    /// <returns><see langword="true"/> if host virtualization acceleration appears available; otherwise <see langword="false"/>.</returns>
    public static bool DetectHostAccelerationAvailable(HostPlatform? hostPlatform = null)
    {
        var platform = hostPlatform ?? QemuProfileOptions.DetectCurrentHostPlatform();
        if (platform == HostPlatform.Linux)
        {
            if (!File.Exists("/dev/kvm"))
            {
                return false;
            }

            try
            {
                using var stream = File.Open("/dev/kvm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Probes whether <paramref name="qemuExecutable"/> supports the QEMU 11.2+ <c>-object monitor-qmp</c>
    /// QMP monitor syntax (avoiding the <c>-mon</c> deprecation warning) by inspecting <c>-object help</c>.
    /// </summary>
    /// <param name="qemuExecutable">Path to the QEMU system binary, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when <c>monitor-qmp</c> is listed by QEMU; otherwise <see langword="false"/>.</returns>
    public static bool ProbeQmpMonitorObjectSupport(string? qemuExecutable)
    {
        if (string.IsNullOrWhiteSpace(qemuExecutable))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = qemuExecutable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-object");
            psi.ArgumentList.Add("help");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            string combined = stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult();
            foreach (var rawLine in combined.Split('\n'))
            {
                var line = rawLine.Trim();
                if (string.Equals(line, "monitor-qmp", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Probes whether the current host OS, DRM render nodes, and <paramref name="qemuExecutable"/> support
    /// QEMU <c>virtio-gpu-gl-pci</c> with Mesa Venus Vulkan passthrough (<c>blob=on,venus=on,hostmem</c>).
    /// </summary>
    public static QemuVenusProbeResult ProbeVenusHostSupport(string qemuExecutable, HostPlatform? hostPlatform = null)
    {
        var platform = hostPlatform ?? QemuProfileOptions.DetectCurrentHostPlatform();
        if (platform != HostPlatform.Linux)
        {
            return new QemuVenusProbeResult(
                false,
                $"QEMU Venus requires a Linux host with POSIX virglrenderer render-server support (current host: {platform}).");
        }

        if (!Directory.Exists("/dev/dri") || !Directory.EnumerateFiles("/dev/dri", "renderD*").Any())
        {
            return new QemuVenusProbeResult(
                false,
                "No host DRM render node (/dev/dri/renderD*) found for Venus Vulkan forwarding.");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = qemuExecutable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-device");
            psi.ArgumentList.Add("virtio-gpu-gl-pci,help");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new QemuVenusProbeResult(false, $"Failed to start '{qemuExecutable}' to probe virtio-gpu-gl-pci.");
            }

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            string combined = stdout + "\n" + stderr;

            bool hasVenus = combined.Contains("venus=", StringComparison.Ordinal);
            bool hasBlob = combined.Contains("blob=", StringComparison.Ordinal);
            bool hasHostMem = combined.Contains("hostmem=", StringComparison.Ordinal);
            if (!hasVenus || !hasBlob || !hasHostMem)
            {
                return new QemuVenusProbeResult(
                    false,
                    $"QEMU binary '{qemuExecutable}' lacks virtio-gpu-gl-pci Venus properties (venus={hasVenus}, blob={hasBlob}, hostmem={hasHostMem}).");
            }

            return new QemuVenusProbeResult(true, "Linux host DRM render node and QEMU virtio-gpu-gl-pci (venus+blob+hostmem) detected.");
        }
        catch (Exception ex)
        {
            return new QemuVenusProbeResult(false, $"Failed to probe QEMU Venus support: {ex.Message}");
        }
    }

    private static string ResolveAccelerator(QemuProfileOptions options)
    {
        var sameArch = (options.TargetArchitecture == TargetArchitecture.X64 && options.HostArchitecture == Architecture.X64) ||
                       (options.TargetArchitecture == TargetArchitecture.Arm64 && options.HostArchitecture == Architecture.Arm64);
        if (options.Accelerator != QemuAccelerator.Auto)
        {
            if (options.Accelerator != QemuAccelerator.Tcg &&
                (!sameArch || !options.HostAccelerationAvailable || (options.Accelerator switch
                {
                    QemuAccelerator.Whpx => options.HostPlatform != HostPlatform.Windows || options.TargetArchitecture != TargetArchitecture.X64,
                    QemuAccelerator.Hvf => options.HostPlatform != HostPlatform.MacOS,
                    QemuAccelerator.Kvm => options.HostPlatform != HostPlatform.Linux,
                    _ => true,
                })))
                throw new ArgumentException("Requested accelerator is incompatible with the host/guest profile.", nameof(options));
            return options.Accelerator switch
            {
                QemuAccelerator.Whpx => "whpx",
                QemuAccelerator.Hvf => "hvf",
                QemuAccelerator.Kvm => "kvm",
                QemuAccelerator.Tcg => "tcg",
                _ => "tcg",
            };
        }

        if (!options.HostAccelerationAvailable)
        {
            return "tcg";
        }

        if (!sameArch)
        {
            return "tcg";
        }

        return options.HostPlatform switch
        {
            HostPlatform.Windows => options.TargetArchitecture == TargetArchitecture.X64 ? "whpx" : "tcg",
            HostPlatform.MacOS => "hvf",
            HostPlatform.Linux => "kvm",
            _ => "tcg",
        };
    }

    private static string GetDefaultExecutableName(TargetArchitecture arch, HostPlatform platform)
    {
        var baseName = arch == TargetArchitecture.X64 ? "qemu-system-x86_64" : "qemu-system-aarch64";
        return platform == HostPlatform.Windows ? baseName + ".exe" : baseName;
    }
}
