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
/// Transport style used for private per-VM QMP, serial, and guest dev channels.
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
    /// Gets or sets an optional disk image path attached via <c>virtio-blk-pci</c> (or emulated xHCI USB mass storage when <see cref="AttachDiskAsUsb"/> is enabled).
    /// </summary>
    public string? DiskImagePath { get; set; }

    /// <summary>
    /// Gets or sets the format of <see cref="DiskImagePath"/>. Defaults to <see cref="QemuDiskFormat.Raw"/>.
    /// </summary>
    public QemuDiskFormat DiskImageFormat { get; set; }

    /// <summary>
    /// Gets or sets the path of an optional second disk, attached via <c>virtio-blk-pci</c>. The firmware does not start from it.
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
    /// Gets or sets whether to attach <see cref="DiskImagePath"/> as an emulated USB 3.0 flash drive
    /// (<c>qemu-xhci</c> + <c>usb-storage</c>) instead of <c>virtio-blk-pci</c> for testing flashable USB images.
    /// </summary>
    public bool AttachDiskAsUsb { get; set; }

    /// <summary>
    /// Gets or sets whether the machine has a USB controller (<c>xhci.0</c>), to which devices can be added while it runs. With <see cref="AttachDiskAsUsb"/>, it always has one.
    /// </summary>
    public bool HasUsbController { get; set; }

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
    /// Gets or sets the ports of the VM that programs on this PC reach. They need a <see cref="Network"/>.
    /// </summary>
    public IReadOnlyList<ForwardedPort> ForwardedPorts { get; set; } = [];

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
    /// Gets or sets whether to attach the virtio-serial Melody dev channel (<c>org.xenoatom.melody.dev</c>).
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableDevChannel { get; set; } = true;

    /// <summary>
    /// Gets or sets the transport used for QMP, serial, and dev control channels.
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
    /// Gets or sets the loopback TCP port for the Melody virtio-serial dev channel when using <see cref="QemuControlTransport.LoopbackTcp"/>.
    /// </summary>
    public int DevChannelPort { get; set; } = 4446;

    /// <summary>
    /// Gets or sets the <c>pairing.json</c> that lets this PC in, or <see langword="null"/> when no PC can come in. The VM reads it from its firmware, so it is not in the command line, which every user
    /// of the PC sees.
    /// </summary>
    public string? PairingFilePath { get; set; }

    /// <summary>
    /// Gets or sets the loopback TCP port for calls from tests to the services of the machine, or <see langword="null"/> for none. With <see cref="QemuControlTransport.UnixSocket"/>
    /// only whether it has a value counts. It needs <see cref="EnableDevChannel"/>.
    /// </summary>
    public int? RpcPort { get; set; }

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
/// <param name="DevChannelEndpoint">Private Melody dev channel endpoint string, or <see langword="null"/> if disabled.</param>
/// <param name="SerialLogPath">Path to the captured serial log file inside <paramref name="VmStateDirectory"/>.</param>
/// <param name="ResolvedGpuMode">Resolved GPU mode (<see cref="QemuGpuMode.Software"/> or <see cref="QemuGpuMode.Venus"/>).</param>
public sealed record QemuLaunchPlan(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string ResolvedAccelerator,
    string VmStateDirectory,
    string QmpEndpoint,
    string SerialEndpoint,
    string? DevChannelEndpoint,
    string SerialLogPath,
    QemuGpuMode ResolvedGpuMode = QemuGpuMode.Software)
{
    /// <summary>
    /// Gets the private endpoint for calls to the services (Unix socket path or <c>127.0.0.1:port</c>), or <see langword="null"/> without <see cref="QemuProfileOptions.RpcPort"/>.
    /// </summary>
    public string? RpcEndpoint { get; init; }
}

/// <summary>
/// Builds cross-platform, typed QEMU argument vectors for Windows x64, macOS arm64, and Linux x64/arm64 hosts.
/// </summary>
public static class QemuProfileBuilder
{
    /// <summary>
    /// Virtio-serial port name for the Melody host/guest development channel.
    /// </summary>
    public const string MelodyDevPortName = "org.xenoatom.melody.dev";

    /// <summary>
    /// The name of the virtio-serial port over which tests call the services of a machine.
    /// </summary>
    public const string MelodyRpcPortName = "org.xenoatom.melody.rpc";

    /// <summary>
    /// The name of the network card for QMP, such as for <c>set_link</c>.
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
        if (options.RpcPort is not null && !options.EnableDevChannel)
            throw new ArgumentException("The port for calls needs the development channel.", nameof(options));
        if (options.ForwardedPorts.Count > 0 && options.Network == VmNetwork.None)
            throw new ArgumentException("A forwarded port needs a network.", nameof(options));

        List<int> ports = [.. options.ForwardedPorts.Select(static port => port.PcPort)];
        if (transport == QemuControlTransport.LoopbackTcp)
        {
            ports.AddRange([options.QmpPort, options.SerialPort]);
            if (options.EnableDevChannel) ports.Add(options.DevChannelPort);
            if (options.RpcPort is { } rpcPort) ports.Add(rpcPort);
        }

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
            args.Add($"id=os0,if=none,format=raw,readonly=on,file={EscapeOptionPath(options.OsImagePath)}");
            args.Add("-device");
            args.Add("virtio-blk-pci,drive=os0,serial=melody-os");
        }

        if (options.HasUsbController || (options.AttachDiskAsUsb && !string.IsNullOrWhiteSpace(options.DiskImagePath)))
        {
            args.Add("-device");
            args.Add("qemu-xhci,id=xhci");
        }

        // Optional disk image (virtio-blk or emulated xHCI USB 3.0 mass storage)
        if (!string.IsNullOrWhiteSpace(options.DiskImagePath))
        {
            bool uefiBootDisk = !string.IsNullOrWhiteSpace(options.FirmwareCodePath) && string.IsNullOrWhiteSpace(options.KernelPath);
            if (options.AttachDiskAsUsb)
            {
                args.Add("-drive");
                args.Add($"id=disk0,if=none,{FormatDiskFile(options.DiskImagePath, options.DiskImageFormat)}");
                args.Add("-device");
                args.Add(uefiBootDisk
                    ? "usb-storage,bus=xhci.0,drive=disk0,bootindex=1"
                    : "usb-storage,bus=xhci.0,drive=disk0");
            }
            else
            {
                args.Add("-drive");
                args.Add($"id=disk0,if=none,{FormatDiskFile(options.DiskImagePath, options.DiskImageFormat)}");
                args.Add("-device");
                args.Add(uefiBootDisk
                    ? "virtio-blk-pci,drive=disk0,bootindex=1"
                    : "virtio-blk-pci,drive=disk0");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.SecondDiskImagePath))
        {
            args.Add("-drive");
            args.Add($"id=disk1,if=none,{FormatDiskFile(options.SecondDiskImagePath, options.SecondDiskImageFormat)}");
            args.Add("-device");
            args.Add("virtio-blk-pci,drive=disk1");
        }

        // Core Melody V1 virtio devices: GPU (2D software or GL+Venus hardware), keyboard, tablet, RNG
        args.Add("-device");
        if (resolvedGpuMode == QemuGpuMode.Venus)
        {
            var gpuDevice = $"virtio-gpu-gl-pci,blob=on,venus=on,hostmem={options.VenusHostMemMiB}M";
            if (options.DisplayWidth is int vWidth && options.DisplayHeight is int vHeight && vWidth > 0 && vHeight > 0)
            {
                gpuDevice += $",xres={vWidth},yres={vHeight}";
            }

            args.Add(gpuDevice);
        }
        else if (options.DisplayWidth is int width && options.DisplayHeight is int height && width > 0 && height > 0)
        {
            args.Add($"virtio-gpu-pci,xres={width},yres={height}");
        }
        else
        {
            args.Add("virtio-gpu-pci");
        }
        args.Add("-device");
        args.Add("virtio-keyboard-pci");
        args.Add("-device");
        args.Add("virtio-tablet-pci");
        args.Add("-object");
        args.Add("rng-builtin,id=rng0");
        args.Add("-device");
        args.Add("virtio-rng-pci,rng=rng0");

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
            var network = $"user,id={NetworkCardName}";
            if (options.Network == VmNetwork.PcOnly) network += ",restrict=on";
            foreach (var port in options.ForwardedPorts) network += $",hostfwd=tcp:127.0.0.1:{port.PcPort}-:{port.VmPort}";
            args.Add("-netdev");
            args.Add(network);
            args.Add("-device");
            args.Add($"virtio-net-pci,netdev={NetworkCardName}");
        }

        // Private per-VM QMP, serial, and virtio-serial dev channel endpoints
        var serialLogPath = Path.Combine(vmDir, "serial.log");
        string qmpEndpoint;
        string serialEndpoint;
        string? devEndpoint = null;
        string? rpcEndpoint = null;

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

            args.Add("-chardev");
            args.Add($"socket,id=serial0,path={EscapeOptionPath(serialEndpoint)},server=on,wait=off,logfile={EscapeOptionPath(serialLogPath)},logappend=off");
            args.Add("-serial");
            args.Add("chardev:serial0");

            if (options.EnableDevChannel)
            {
                devEndpoint = Path.Combine(vmDir, "dev.sock");
                args.Add("-device");
                args.Add("virtio-serial-pci,id=vserial0");
                args.Add("-chardev");
                args.Add($"socket,id=melodydev,path={EscapeOptionPath(devEndpoint)},server=on,wait=off");
                args.Add("-device");
                args.Add($"virtserialport,bus=vserial0.0,chardev=melodydev,name={MelodyDevPortName}");
            }

            if (options.RpcPort is not null)
            {
                rpcEndpoint = Path.Combine(vmDir, "rpc.sock");
                AddRpcPort($"path={EscapeOptionPath(rpcEndpoint)}");
            }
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

            args.Add("-chardev");
            args.Add($"socket,id=serial0,host=127.0.0.1,port={options.SerialPort},server=on,wait=off,logfile={EscapeOptionPath(serialLogPath)},logappend=off");
            args.Add("-serial");
            args.Add("chardev:serial0");

            if (options.EnableDevChannel)
            {
                devEndpoint = $"127.0.0.1:{options.DevChannelPort}";
                args.Add("-device");
                args.Add("virtio-serial-pci,id=vserial0");
                args.Add("-chardev");
                args.Add($"socket,id=melodydev,host=127.0.0.1,port={options.DevChannelPort},server=on,wait=off");
                args.Add("-device");
                args.Add($"virtserialport,bus=vserial0.0,chardev=melodydev,name={MelodyDevPortName}");
            }

            if (options.RpcPort is not null)
            {
                rpcEndpoint = $"127.0.0.1:{options.RpcPort}";
                AddRpcPort($"host=127.0.0.1,port={options.RpcPort}");
            }
        }

        return new QemuLaunchPlan(
            ExecutablePath: executable,
            Arguments: args,
            ResolvedAccelerator: accel,
            VmStateDirectory: vmDir,
            QmpEndpoint: qmpEndpoint,
            SerialEndpoint: serialEndpoint,
            DevChannelEndpoint: devEndpoint,
            SerialLogPath: serialLogPath,
            ResolvedGpuMode: resolvedGpuMode)
        {
            RpcEndpoint = rpcEndpoint,
        };

        void AddRpcPort(string address)
        {
            args.Add("-chardev");
            args.Add($"socket,id=melodyrpc,{address},server=on,wait=off");
            args.Add("-device");
            args.Add($"virtserialport,bus=vserial0.0,chardev=melodyrpc,name={MelodyRpcPortName}");
        }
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
