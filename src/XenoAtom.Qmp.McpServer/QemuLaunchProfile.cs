// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Supported typed QEMU VM profiles. Raw shell/command strings are never accepted from MCP callers.
/// </summary>
public enum QemuProfileKind
{
    /// <summary>
    /// Minimal headless QEMU instance with <c>-M none -display none</c> (useful for QMP smoke testing and protocol diagnostics).
    /// </summary>
    MinimalNone,

    /// <summary>
    /// x86_64 <c>q35</c> headless profile with serial console, virtio-rng, and offline networking (<c>-nic none</c>).
    /// </summary>
    X64Headless,

    /// <summary>
    /// x86_64 <c>q35</c> profile with <c>virtio-gpu-pci</c>, <c>virtio-keyboard-pci</c>, <c>virtio-tablet-pci</c>, and serial console.
    /// </summary>
    X64VirtioGpu,

    /// <summary>
    /// aarch64 <c>virt</c> headless profile with PL011 serial console, virtio-rng, and offline networking (<c>-nic none</c>).
    /// </summary>
    Arm64Virt,
}

/// <summary>
/// Typed parameters for starting a QEMU VM through <see cref="QemuSessionManager"/>.
/// </summary>
public sealed class QemuLaunchRequest
{
    /// <summary>
    /// Gets or sets the VM profile to launch.
    /// </summary>
    public QemuProfileKind Profile { get; set; } = QemuProfileKind.X64Headless;

    /// <summary>
    /// Gets or sets the guest RAM size in MiB (clamped/validated to <c>[64, 65536]</c>).
    /// </summary>
    public int MemoryMb { get; set; } = 512;

    /// <summary>
    /// Gets or sets the guest vCPU count (validated to <c>[1, 64]</c>).
    /// </summary>
    public int CpuCount { get; set; } = 2;

    /// <summary>
    /// Gets or sets the optional Linux kernel image path.
    /// </summary>
    public string? KernelPath { get; set; }

    /// <summary>
    /// Gets or sets the optional initrd/initramfs image path.
    /// </summary>
    public string? InitrdPath { get; set; }

    /// <summary>
    /// Gets or sets the optional virtio block disk image path.
    /// </summary>
    public string? DiskImagePath { get; set; }

    /// <summary>
    /// Gets or sets the optional kernel command line (<c>-append</c>).
    /// </summary>
    public string? KernelAppend { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to enable host virtualization acceleration (WHPX/KVM/HVF) with TCG fallback.
    /// </summary>
    public bool UseAccelerator { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to attach a <c>virtio-serial</c> Melody guest channel device.
    /// </summary>
    public bool AttachGuestChannel { get; set; }

    /// <summary>
    /// Gets or sets the display width in pixels for graphics profiles.
    /// </summary>
    public int DisplayWidth { get; set; } = 1280;

    /// <summary>
    /// Gets or sets the display height in pixels for graphics profiles.
    /// </summary>
    public int DisplayHeight { get; set; } = 720;

    /// <summary>
    /// Parses a profile name string into a <see cref="QemuProfileKind"/>.
    /// </summary>
    /// <param name="name">The profile name.</param>
    /// <returns>The parsed <see cref="QemuProfileKind"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is unrecognized.</exception>
    public static QemuProfileKind ParseProfile(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name.Trim().ToLowerInvariant() switch
        {
            "minimal-none" or "minimal" or "none" => QemuProfileKind.MinimalNone,
            "x64-headless" or "headless" => QemuProfileKind.X64Headless,
            "x64-virtio-gpu" or "virtio-gpu" or "gpu" => QemuProfileKind.X64VirtioGpu,
            "arm64-virt" or "aarch64-virt" or "arm64" => QemuProfileKind.Arm64Virt,
            _ => throw new ArgumentException(
                $"Unknown QEMU profile '{name}'. Supported profiles: minimal-none, x64-headless, x64-virtio-gpu, arm64-virt.",
                nameof(name)),
        };
    }

    /// <summary>
    /// Validates all request parameters before constructing QEMU arguments.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when numeric parameters are out of range.</exception>
    /// <exception cref="ArgumentException">Thrown when path or string parameters are malformed.</exception>
    public void Validate()
    {
        if (Profile is < QemuProfileKind.MinimalNone or > QemuProfileKind.Arm64Virt)
            throw new ArgumentOutOfRangeException(nameof(Profile));
        if (MemoryMb is < 64 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(MemoryMb), MemoryMb, "MemoryMb must be between 64 and 65536.");
        }

        if (CpuCount is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(CpuCount), CpuCount, "CpuCount must be between 1 and 64.");
        }

        if (DisplayWidth is < 64 or > 8192)
        {
            throw new ArgumentOutOfRangeException(nameof(DisplayWidth), DisplayWidth, "DisplayWidth must be between 64 and 8192.");
        }

        if (DisplayHeight is < 64 or > 8192)
        {
            throw new ArgumentOutOfRangeException(nameof(DisplayHeight), DisplayHeight, "DisplayHeight must be between 64 and 8192.");
        }

        ValidateOptionalFilePath(KernelPath, nameof(KernelPath));
        ValidateOptionalFilePath(InitrdPath, nameof(InitrdPath));
        ValidateOptionalFilePath(DiskImagePath, nameof(DiskImagePath));

        if (KernelAppend is not null && KernelAppend.Contains('\0'))
        {
            throw new ArgumentException("KernelAppend must not contain NUL characters.", nameof(KernelAppend));
        }

        if (KernelAppend is not null && string.IsNullOrWhiteSpace(KernelPath))
        {
            throw new ArgumentException("KernelAppend requires KernelPath to be specified.", nameof(KernelAppend));
        }
    }

    private static void ValidateOptionalFilePath(string? path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (path.Contains('\0'))
        {
            throw new ArgumentException($"{paramName} must not contain NUL characters.", paramName);
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Configured {paramName} does not exist: '{path}'.", path);
        }
    }
}

/// <summary>
/// Built QEMU launch command description with allocated loopback endpoints.
/// </summary>
/// <param name="BinaryPath">Resolved QEMU executable path.</param>
/// <param name="Arguments">Typed argument vector for <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>.</param>
/// <param name="QmpEndPoint">Allocated QMP endpoint.</param>
/// <param name="SerialEndPoint">Allocated serial endpoint, if enabled for the profile.</param>
/// <param name="GuestChannelEndPoint">Allocated Melody virtio-serial guest channel endpoint, if enabled.</param>
public sealed record QemuLaunchPlan(
    string BinaryPath,
    IReadOnlyList<string> Arguments,
    IPEndPoint QmpEndPoint,
    IPEndPoint? SerialEndPoint,
    IPEndPoint? GuestChannelEndPoint);

/// <summary>
/// Locates QEMU system binaries from server configuration or standard installation paths.
/// </summary>
public static class QemuBinaryLocator
{
    /// <summary>
    /// Attempts to locate the QEMU executable for the specified profile.
    /// </summary>
    /// <param name="profile">The target VM profile.</param>
    /// <param name="configuredBinaryPath">Optional server-configured binary override.</param>
    /// <returns>The resolved path to the QEMU executable, or <see langword="null"/> if not found.</returns>
    public static string? TryFind(QemuProfileKind profile, string? configuredBinaryPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredBinaryPath))
        {
            return File.Exists(configuredBinaryPath) ? Path.GetFullPath(configuredBinaryPath) : null;
        }

        string baseName = profile == QemuProfileKind.Arm64Virt ? "qemu-system-aarch64" : "qemu-system-x86_64";
        string exeName = OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName;

        // Check PATH first.
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        // Standard Windows install locations.
        if (OperatingSystem.IsWindows())
        {
            string[] windowsCandidates =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu", exeName),
                $@"C:\Program Files\qemu\{exeName}",
            ];

            foreach (string candidate in windowsCandidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        else
        {
            string[] unixCandidates =
            [
                $"/usr/bin/{exeName}",
                $"/usr/local/bin/{exeName}",
                $"/opt/homebrew/bin/{exeName}",
            ];

            foreach (string candidate in unixCandidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

/// <summary>
/// Builds a strict, typed QEMU argument vector from a <see cref="QemuLaunchRequest"/>.
/// </summary>
public static class QemuArgumentBuilder
{
    /// <summary>
    /// Builds a <see cref="QemuLaunchPlan"/> with freshly allocated loopback control ports.
    /// </summary>
    /// <param name="request">The validated launch request.</param>
    /// <param name="configuredBinaryPath">Optional server-configured QEMU binary path.</param>
    /// <returns>The constructed <see cref="QemuLaunchPlan"/>.</returns>
    /// <exception cref="FileNotFoundException">Thrown when no matching QEMU binary is installed.</exception>
    public static QemuLaunchPlan Build(QemuLaunchRequest request, string? configuredBinaryPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        string binaryPath = QemuBinaryLocator.TryFind(request.Profile, configuredBinaryPath)
            ?? throw new FileNotFoundException(
                $"Unable to locate QEMU binary for profile '{request.Profile}'. Configure --qemu-binary or install QEMU.");

        using var qmpReservation = ReserveLoopbackPort();
        int qmpPort = ((IPEndPoint)qmpReservation.LocalEndpoint).Port;
        var qmpEndPoint = new IPEndPoint(IPAddress.Loopback, qmpPort);

        var args = new List<string>(32)
        {
            "-nodefaults",
            "-no-user-config",
            "-display", "none",
            "-chardev", $"socket,id=qmp0,host=127.0.0.1,port={qmpPort},server=on,wait=off",
        };
        if (ProbeQmpMonitorObjectSupport(binaryPath))
        {
            args.Add("-object");
            args.Add("monitor-qmp,id=qmp-mon0,chardev=qmp0");
        }
        else
        {
            args.Add("-mon");
            args.Add("chardev=qmp0,mode=control");
        }

        if (request.Profile == QemuProfileKind.MinimalNone)
        {
            args.Add("-M");
            args.Add("none");
            return new QemuLaunchPlan(binaryPath, args, qmpEndPoint, SerialEndPoint: null, GuestChannelEndPoint: null);
        }

        using var serialReservation = ReserveLoopbackPort();
        int serialPort = ((IPEndPoint)serialReservation.LocalEndpoint).Port;
        var serialEndPoint = new IPEndPoint(IPAddress.Loopback, serialPort);
        IPEndPoint? guestChannelEndPoint = null;

        // Machine, accelerator, CPU, memory, offline networking.
        if (request.Profile == QemuProfileKind.Arm64Virt)
        {
            args.Add("-M");
            args.Add("virt");
            args.Add("-cpu");
            args.Add(request.UseAccelerator ? "max" : "cortex-a57");
        }
        else
        {
            args.Add("-M");
            args.Add("q35");
            args.Add("-cpu");
            args.Add("qemu64");
        }

        bool matchingHostArchitecture = RuntimeInformation.ProcessArchitecture ==
            (request.Profile == QemuProfileKind.Arm64Virt ? Architecture.Arm64 : Architecture.X64);
        if (request.UseAccelerator && matchingHostArchitecture)
        {
            string? accel = OperatingSystem.IsWindows() ? "whpx"
                : OperatingSystem.IsLinux() ? "kvm"
                : OperatingSystem.IsMacOS() ? "hvf"
                : null;
            if (accel is not null)
            {
                args.Add("-accel");
                args.Add(accel);
            }
        }
        args.Add("-accel");
        args.Add("tcg");

        args.Add("-m");
        args.Add(request.MemoryMb.ToString(CultureInfo.InvariantCulture));
        args.Add("-smp");
        args.Add(request.CpuCount.ToString(CultureInfo.InvariantCulture));
        args.Add("-nic");
        args.Add("none");

        // Serial console over loopback socket.
        args.Add("-chardev");
        args.Add($"socket,id=serial0,host=127.0.0.1,port={serialPort},server=on,wait=off");
        args.Add("-serial");
        args.Add("chardev:serial0");

        // Entropy source.
        args.Add("-device");
        args.Add("virtio-rng-pci");

        // Graphics & input devices for virtio-gpu profile.
        if (request.Profile == QemuProfileKind.X64VirtioGpu)
        {
            args.Add("-vga");
            args.Add("none");
            args.Add("-device");
            args.Add($"virtio-gpu-pci,xres={request.DisplayWidth},yres={request.DisplayHeight}");
            args.Add("-device");
            args.Add("virtio-keyboard-pci");
            args.Add("-device");
            args.Add("virtio-tablet-pci");
        }

        // Optional virtio-serial Melody guest channel.
        using var guestReservation = request.AttachGuestChannel ? ReserveLoopbackPort() : null;
        if (guestReservation is not null)
        {
            int guestPort = ((IPEndPoint)guestReservation.LocalEndpoint).Port;
            guestChannelEndPoint = new IPEndPoint(IPAddress.Loopback, guestPort);
            args.Add("-device");
            args.Add("virtio-serial-pci,id=melody-vserial");
            args.Add("-chardev");
            args.Add($"socket,id=melody0,host=127.0.0.1,port={guestPort},server=on,wait=off");
            args.Add("-device");
            args.Add("virtserialport,bus=melody-vserial.0,chardev=melody0,name=org.xenoatom.melody.dev");
        }

        // Optional direct boot artifacts.
        if (!string.IsNullOrWhiteSpace(request.KernelPath))
        {
            args.Add("-kernel");
            args.Add(Path.GetFullPath(request.KernelPath));
        }

        if (!string.IsNullOrWhiteSpace(request.InitrdPath))
        {
            args.Add("-initrd");
            args.Add(Path.GetFullPath(request.InitrdPath));
        }

        if (!string.IsNullOrWhiteSpace(request.KernelAppend))
        {
            args.Add("-append");
            args.Add(request.KernelAppend);
        }

        if (!string.IsNullOrWhiteSpace(request.DiskImagePath))
        {
            string escapedDiskPath = Path.GetFullPath(request.DiskImagePath).Replace(",", ",,", StringComparison.Ordinal);
            args.Add("-drive");
            args.Add($"file={escapedDiskPath},if=virtio,format=raw");
        }

        return new QemuLaunchPlan(binaryPath, args, qmpEndPoint, serialEndPoint, guestChannelEndPoint);
    }

    internal static bool ProbeQmpMonitorObjectSupport(string? binaryPath)
    {
        if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = binaryPath,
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
            foreach (string rawLine in combined.Split('\n'))
            {
                if (string.Equals(rawLine.Trim(), "monitor-qmp", StringComparison.Ordinal))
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

    private static TcpListener ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }
}
