// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Builder.Runtime;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Erofs;
using XenoAtom.UnixTools.Tar;

namespace XenoAtom.Melody.Builder.Dev;

/// <summary>
/// Options for the one-command <c>melody-builder dev</c> build-and-boot workflow.
/// </summary>
public sealed class MelodyDevOptions
{
    /// <summary>Gets or sets the path to <c>substrate.lock.json</c>.</summary>
    public required string LockPath { get; init; }

    /// <summary>Gets or sets the artifact cache directory (defaults to <c>.melody-cache</c>).</summary>
    public required string CacheDirectory { get; init; }

    /// <summary>Gets or sets the output directory for built dev image artifacts (e.g. <c>out/dev-x86_64</c>).</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>Gets or sets the target guest architecture.</summary>
    public TargetArchitecture TargetArchitecture { get; set; } = TargetArchitecture.X64;

    /// <summary>Gets or sets an optional kernel flavor override (<c>linux-lts</c> or <c>linux-virt</c>).</summary>
    public string? KernelFlavor { get; set; }

    /// <summary>Gets or sets optional <c>mkinitfs</c>-style kernel module features overriding the lockfile.</summary>
    public IReadOnlyList<string>? Features { get; set; }

    /// <summary>Gets or sets whether to forbid all network downloads.</summary>
    public bool Offline { get; set; }

    /// <summary>Gets or sets whether to launch existing direct-boot artifacts or a standalone disk without rebuilding.</summary>
    public bool NoBuild { get; set; }

    /// <summary>Gets or sets whether to build the dev image without launching QEMU.</summary>
    public bool NoRun { get; set; }

    /// <summary>Gets or sets whether to run QEMU headless (<c>-display none</c>) instead of opening a GUI window. Defaults to <see langword="false"/>.</summary>
    public bool Headless { get; set; }

    /// <summary>Gets or sets whether to automatically install QEMU via <c>winget</c>/<c>brew</c> when missing. Defaults to <see langword="true"/>.</summary>
    public bool AutoInstallQemu { get; set; } = true;

    /// <summary>Gets or sets an optional explicit QEMU executable path.</summary>
    public string? QemuExecutablePath { get; set; }

    /// <summary>Gets or sets an optional explicit Zig executable path.</summary>
    public string? ZigExecutablePath { get; set; }

    /// <summary>Gets or sets guest RAM in MiB. Defaults to 2048 MiB.</summary>
    public int MemoryMiB { get; set; } = 2048;

    /// <summary>Gets or sets guest vCPU count. Defaults to 2.</summary>
    public int CpuCount { get; set; } = 2;

    /// <summary>Gets or sets the QEMU accelerator selection. Defaults to <see cref="QemuAccelerator.Auto"/>.</summary>
    public QemuAccelerator Accelerator { get; set; } = QemuAccelerator.Auto;

    /// <summary>Gets or sets initial <c>virtio-gpu-pci</c> width in pixels. Defaults to 1280.</summary>
    public int DisplayWidth { get; set; } = 1280;

    /// <summary>Gets or sets initial <c>virtio-gpu-pci</c> height in pixels. Defaults to 720.</summary>
    public int DisplayHeight { get; set; } = 720;

    /// <summary>Gets or sets the loopback QMP port on Windows. Defaults to 4444.</summary>
    public int QmpPort { get; set; } = 4444;

    /// <summary>Gets or sets the loopback serial console port on Windows. Defaults to 4445.</summary>
    public int SerialPort { get; set; } = 4445;

    /// <summary>Gets or sets the loopback Melody dev-channel port on Windows. Defaults to 4446.</summary>
    public int DevChannelPort { get; set; } = 4446;

    /// <summary>Gets or sets what the VM reaches. Defaults to <see cref="VmNetwork.Full"/>.</summary>
    public VmNetwork Network { get; set; } = VmNetwork.Full;

    /// <summary>
    /// Gets or sets the name of the VM for the command <c>melody</c> and in its network. By default, it is <c>melody-vm</c>, or <c>melody-vm-2</c> and so on while another VM has this name.
    /// </summary>
    public string? MachineName { get; set; }

    /// <summary>
    /// Gets or sets an optional raw disk image path to attach via <c>virtio-blk-pci</c>.
    /// Direct boot creates a blank disk if missing. UEFI builds create a new GPT disk with MelodyData;
    /// use <see cref="NoBuild"/> to boot an existing standalone disk without replacing it.
    /// </summary>
    public string? DiskImagePath { get; set; }

    /// <summary>Gets or sets whether to attach a persistent disk (<c>&lt;out&gt;/melody-disk.img</c>) with Melody first-boot installation.</summary>
    public bool Persistent { get; set; }

    /// <summary>Size in MiB for a new persistent disk (UEFI: the data partition only). Defaults to 1024 MiB.</summary>
    public int DiskSizeMiB { get; set; } = 1024;

    /// <summary>Gets or sets the QEMU GPU backend mode (defaults to <see cref="QemuGpuMode.Software"/>).</summary>
    public QemuGpuMode GpuMode { get; set; } = QemuGpuMode.Software;

    /// <summary>Gets or sets whether to pack bare-metal GPU drivers (<c>drm-hw</c>) and pinned <c>gpu-firmware</c> blobs into the image.</summary>
    public bool IncludeHardwareGpuSupport { get; set; }

    /// <summary>Gets or sets whether to build and boot a standalone UEFI GPT disk image via OVMF/AAVMF (no direct <c>-kernel</c>/<c>-initrd</c> flags).</summary>
    public bool UseUefiDiskBoot { get; set; }

    /// <summary>Gets or sets an optional explicit OVMF/AAVMF UEFI firmware code image path for <see cref="UseUefiDiskBoot"/>.</summary>
    public string? FirmwareCodePath { get; set; }

    /// <summary>Gets or sets an optional explicit OVMF/AAVMF UEFI NVRAM template path for <see cref="UseUefiDiskBoot"/>.</summary>
    public string? FirmwareVarsPath { get; set; }

    /// <summary>Gets or sets whether to print verbose Linux kernel boot messages to serial (<c>loglevel=3</c> is set when <see langword="false"/>).</summary>
    public bool VerboseKernel { get; set; }

    /// <summary>
    /// Gets or sets whether to configure the built image for standard bare-metal mode (<c>melody.mode=standard</c>,
    /// generation prefix <c>os</c>, dev channel disabled) instead of <c>melody.mode=dev</c>.
    /// </summary>
    public bool StandardMode { get; set; }

    /// <summary>
    /// Gets or sets whether to include <c>console=tty0</c> ahead of the serial console in the UEFI kernel command line
    /// so bare-metal displays show boot progress alongside serial output.
    /// </summary>
    public bool EnableFramebufferConsole { get; set; }

    /// <summary>
    /// Gets or sets whether to attach a standalone UEFI disk in QEMU as an emulated xHCI USB 3.0 flash drive
    /// (<c>qemu-xhci</c> + <c>usb-storage</c>) instead of <c>virtio-blk-pci</c>.
    /// </summary>
    public bool AttachDiskAsUsb { get; set; }

    /// <summary>
    /// Gets or sets an optional default filename for the emitted standalone UEFI GPT image inside <see cref="OutputDirectory"/>
    /// when <see cref="DiskImagePath"/> is not specified (defaults to <c>melody-uefi.img</c>).
    /// </summary>
    public string? OutputDiskFileName { get; set; }

    /// <summary>
    /// Gets or sets an explicit override for whether a standalone UEFI GPT image includes a blank Partition 3
    /// (<c>MelodyData</c>). When <see langword="null"/>, defaults to <see cref="Persistent"/> or non-empty <see cref="DiskImagePath"/>.
    /// </summary>
    public bool? IncludeUefiDataPartition { get; set; }

    /// <summary>
    /// Gets or sets arguments added at the end of the kernel command line, separated by spaces. A UEFI disk stores its command
    /// line, so they need a new disk there and cannot be combined with <see cref="NoBuild"/>.
    /// </summary>
    public string? ExtraKernelArguments { get; set; }

    /// <summary>
    /// Gets or sets the private directory of the VM, for the serial log, sockets and NVRAM. Defaults to <c>&lt;out&gt;/vm</c>.
    /// Virtual machines that share an image need one each.
    /// </summary>
    public string? VmStateDirectory { get; set; }

    /// <summary>
    /// Gets or sets a text stored in the generation of the image (<c>label.txt</c>). The id of a generation is a hash of its files,
    /// so another label gives another generation from the same sources.
    /// </summary>
    public string? GenerationLabel { get; set; }

    /// <summary>
    /// Gets or sets a folder for the intermediate files of the projects that the image is built from. Defaults to their <c>bin/</c> and
    /// <c>obj/</c>. A build that runs while the same projects are built or tested needs its own.
    /// </summary>
    public string? ArtifactsDirectory { get; set; }

    /// <summary>
    /// Gets or sets the project that says which services the image contains and what they may do. It can extend another image, which it references.
    /// Defaults to <c>src/XenoAtom.Melody.Image.Development</c>, or to <c>src/XenoAtom.Melody.Image</c> with <see cref="StandardMode"/>.
    /// </summary>
    public string? ImageProjectPath { get; set; }
}

/// <summary>
/// Artifacts produced by building a dev image in <see cref="MelodyDevOrchestrator"/>.
/// </summary>
/// <param name="KernelPath">Path to <c>vmlinuz</c>.</param>
/// <param name="InitramfsPath">Path to tiny zstd boot <c>initramfs.cpio.zst</c>.</param>
/// <param name="InitBinaryPath">Path to the built Stage 1 NativeAOT <c>init</c>.</param>
/// <param name="KernelRelease">Packed kernel module release string.</param>
/// <param name="ModuleCount">Number of compressed kernel modules packed.</param>
/// <param name="OsImagePath">Path to the demand-paged read-only EROFS OS image (<c>melody-os.erofs</c>).</param>
/// <param name="UefiLoaderPath">Optional path to the built freestanding UEFI loader (<c>BOOTX64.EFI</c>/<c>BOOTAA64.EFI</c>).</param>
/// <param name="StandaloneDiskImagePath">Optional path to the built standalone UEFI GPT disk image (<c>melody-uefi.img</c>).</param>
/// <param name="GenerationId">Id of the OS generation in the image, such as <c>dev-1a2b3c4d</c>.</param>
public sealed record MelodyDevBuildResult(
    string KernelPath,
    string InitramfsPath,
    string InitBinaryPath,
    string KernelRelease,
    int ModuleCount,
    string? OsImagePath = null,
    string? UefiLoaderPath = null,
    string? StandaloneDiskImagePath = null,
    string? GenerationId = null);

/// <summary>
/// The files of an image that a VM starts from.
/// </summary>
/// <param name="KernelPath">Path of the kernel.</param>
/// <param name="InitramfsPath">Path of the boot initramfs.</param>
/// <param name="OsImagePath">Path of the EROFS image. Without this file, the initramfs is the whole system.</param>
/// <param name="UefiDiskPath">Path of the standalone UEFI disk that replaces the other files, or <see langword="null"/>.</param>
internal sealed record MelodyDevImage(string KernelPath, string InitramfsPath, string? OsImagePath, string? UefiDiskPath);

/// <summary>
/// A VM that is ready to start with <see cref="QemuRunner"/>.
/// </summary>
/// <param name="Plan">The complete QEMU invocation.</param>
/// <param name="Firmware">The firmware template of a UEFI boot, or <see langword="null"/>.</param>
/// <param name="Headless">Whether QEMU runs without a window.</param>
internal sealed record MelodyLaunch(QemuLaunchPlan Plan, QemuUefiFirmware? Firmware, bool Headless);

/// <summary>
/// End-to-end orchestrator for <c>melody-builder dev</c>: fetches pinned substrate artifacts,
/// cross-builds Stage 1 NativeAOT <c>/init</c> and <c>libxenoatom_linux.so</c> with cached Zig,
/// publishes Stage 2 CoreCLR (<c>Melody.System</c> + <c>Melody.DemoApp</c> + the services of the image), packs the <c>.NET 11</c>
/// runtime into a single self-contained initramfs, ensures QEMU is installed, and boots a live VM.
/// </summary>
public static class MelodyDevOrchestrator
{
    private const string DevGenerationPrefix = "dev";

    /// <summary>How long a VM has to switch itself off. A service has 15 seconds for its end.</summary>
    private static readonly TimeSpan MaxShutdown = TimeSpan.FromSeconds(20);

    // Only an image for a real machine is without them.
    private const string DevArguments = $"melody.mode=dev melody.dev_channel=1 melody.name={DevMachine.DefaultName}";

    /// <summary>
    /// The Alpine packages of the small <c>initramfs.cpio.zst</c>: only what the NativeAOT <c>/init</c> needs until it has mounted the
    /// image, which has all others.
    /// </summary>
    private static readonly HashSet<string> BootInitramfsPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "musl",
        "libgcc",
        "ca-certificates-bundle",
    };

    /// <summary>
    /// Bare-metal hardware GPU Vulkan ICD packages (~78 MiB uncompressed on x64) that are only packed when
    /// <c>--hw-gpu</c> is enabled, avoiding unused driver payload and probe noise on QEMU software/Venus VMs.
    /// </summary>
    private static readonly HashSet<string> BareMetalGpuIcdPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "mesa-vulkan-intel",
        "mesa-vulkan-ati",
        "mesa-vulkan-nouveau",
        "mesa-vulkan-panfrost",
        "mesa-vulkan-freedreno",
        "mesa-vulkan-broadcom",
    };

    private static readonly UnixFileMode Mode0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// Runs the full <c>dev</c> workflow (build and/or launch QEMU with live serial streaming).
    /// </summary>
    /// <param name="options">Workflow options.</param>
    /// <param name="zigResolver">Delegate that ensures and returns the cached Zig executable path.</param>
    /// <param name="output">Standard output writer for status and live guest serial console output.</param>
    /// <param name="error">Standard error writer.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">
    /// Ends the build at once. When the VM runs already, it is switched off with its power button, so that its services end in order. The next Ctrl+C, or 20 seconds, cut its power.
    /// </param>
    /// <returns>Process exit code (<c>0</c> on success).</returns>
    public static async Task<int> RunAsync(
        MelodyDevOptions options,
        Func<string?, string, string, string, bool, Logger, CancellationToken, Task<string?>> zigResolver,
        TextWriter output,
        TextWriter error,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(zigResolver);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(logger);

        if (!options.UseUefiDiskBoot && (options.FirmwareCodePath is not null || options.FirmwareVarsPath is not null))
            throw new ArgumentException("--firmware-code and --firmware-vars require dev --uefi.", nameof(options));
        if (options.FirmwareVarsPath is not null && string.IsNullOrWhiteSpace(options.FirmwareCodePath))
            throw new ArgumentException("--firmware-vars requires --firmware-code.", nameof(options));
        if (options.UseUefiDiskBoot && options.NoBuild && !string.IsNullOrWhiteSpace(options.ExtraKernelArguments))
            throw new ArgumentException("--append cannot change the kernel command line of an existing --uefi --no-build disk.", nameof(options));
        if (options.NoBuild && options.ImageProjectPath is not null)
            throw new ArgumentException("--image-project cannot change an existing image with --no-build.", nameof(options));

        MelodyDevImage image;
        if (options.NoBuild)
        {
            image = ResolveImage(options);
        }
        else
        {
            var buildResult = await BuildDevImageAsync(options, zigResolver, logger, cancellationToken).ConfigureAwait(false);
            image = new MelodyDevImage(buildResult.KernelPath, buildResult.InitramfsPath, buildResult.OsImagePath, buildResult.StandaloneDiskImagePath);
            output.WriteLine($"Built Melody dev image ({buildResult.KernelRelease}, {buildResult.ModuleCount} modules): {Path.GetFullPath(options.OutputDirectory)}");
        }

        if (options.NoRun)
        {
            return 0;
        }

        // Only a development image lets this PC in, and only over a network card.
        DevMachine? machine = options.StandardMode || options.Network == VmNetwork.None
            ? null
            : DevMachine.Pair(options.MachineName, ResolveVmStateDirectory(options, QemuProfileOptions.DetectCurrentHostPlatform()), new DeviceStore(), PcKey.LoadOrCreate());
        if (machine is not null) options.MachineName = machine.Name;
        var launch = await PrepareLaunchAsync(options, image, output, error, logger, cancellationToken, profile => machine?.Configure(profile)).ConfigureAwait(false);
        if (launch is null)
        {
            return 1;
        }

        var plan = launch.Plan;
        output.WriteLine($"Launching Melody OS in QEMU ({plan.ResolvedAccelerator}, gpu={plan.ResolvedGpuMode}, {(launch.Headless ? "headless" : $"{options.DisplayWidth}x{options.DisplayHeight} window")})...");
        output.WriteLine($"  QEMU:        {plan.ExecutablePath}");
        output.WriteLine($"  QMP:         {plan.QmpEndpoint}");
        output.WriteLine($"  Serial:      {plan.SerialEndpoint} (log: {plan.SerialLogPath})");
        if (plan.DevChannelEndpoint is not null)
        {
            output.WriteLine($"  Dev channel: {plan.DevChannelEndpoint}");
        }
        output.WriteLine(machine is null
            ? "  Machine:     the command melody does not reach it"
            : $"  Machine:     {machine.Name}, for example: melody services --device {machine.Name}");
        output.WriteLine("Press Ctrl+C to switch it off. To close the QEMU window cuts its power.");
        output.WriteLine(new string('-', 72));

        await using var runner = new QemuRunner(plan) { FirmwareTemplate = launch.Firmware };
        runner.Start(
            onStandardOutput: line => output.WriteLine($"[qemu] {line}"),
            onStandardError: line => error.WriteLine($"[qemu] {line}"));
        VirtualMachine? vm = runner.ProcessId is { } processId ? DevMachine.Describe(plan, processId) : null;
        if (vm is not null) machine?.Save(vm);

        // It also shows how the VM ends.
        using var serialCts = new CancellationTokenSource();
        var serialTask = StreamSerialConsoleAsync(plan.SerialEndpoint, output, serialCts.Token);
        var exitCode = await WaitForEndAsync(runner, vm, output, cancellationToken).ConfigureAwait(false);
        serialCts.CancelAfter(TimeSpan.FromSeconds(1)); // Until then, it shows the last lines.
        try
        {
            await serialTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return exitCode;
    }

    private static async Task<int> WaitForEndAsync(QemuRunner runner, VirtualMachine? vm, TextWriter output, CancellationToken cancellationToken)
    {
        // This token would cut the power.
        var ended = runner.WaitForExitAsync(CancellationToken.None);
        try
        {
            return await ended.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            output.WriteLine("The VM switches itself off. Press Ctrl+C again to cut its power.");
        }

        using var again = new CancellationTokenSource();
        ConsoleCancelEventHandler onKey = (_, key) => { key.Cancel = true; again.Cancel(); };
        Console.CancelKeyPress += onKey;
        try
        {
            if (vm is null || await vm.SwitchOffAsync(MaxShutdown, again.Token).ConfigureAwait(false)) return 0;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Console.CancelKeyPress -= onKey;
        }
        output.WriteLine("The power of the VM is cut.");
        await runner.StopAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// Finds the files of an image that an earlier build left in <see cref="MelodyDevOptions.OutputDirectory"/>.
    /// </summary>
    /// <param name="options">Workflow options.</param>
    /// <returns>The files that a VM starts from.</returns>
    /// <exception cref="FileNotFoundException">The image is missing or not complete.</exception>
    internal static MelodyDevImage ResolveImage(MelodyDevOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var outDir = Path.GetFullPath(options.OutputDirectory);
        var kernelPath = Path.Combine(outDir, "vmlinuz");
        var initramfsPath = Path.Combine(outDir, "initramfs.cpio.zst");
        var osImagePath = Path.Combine(outDir, "melody-os.erofs");
        if (options.UseUefiDiskBoot)
        {
            var uefiDiskPath = ResolveUefiDiskPath(options, forBuild: false);
            if (!File.Exists(uefiDiskPath))
            {
                throw new FileNotFoundException(
                    $"Cannot run with --uefi --no-build because standalone UEFI disk image '{uefiDiskPath}' does not exist. Run with --uefi first.");
            }
            DiskImageBuilder.ValidateStandaloneDisk(uefiDiskPath, options.TargetArchitecture, options.IncludeUefiDataPartition ?? options.Persistent);
            return new MelodyDevImage(kernelPath, initramfsPath, osImagePath, uefiDiskPath);
        }

        if (!File.Exists(initramfsPath) && File.Exists(Path.Combine(outDir, "initramfs.cpio.gz")))
        {
            initramfsPath = Path.Combine(outDir, "initramfs.cpio.gz");
        }

        if (!File.Exists(kernelPath) || !File.Exists(initramfsPath))
        {
            throw new FileNotFoundException(
                $"Cannot run with --no-build because '{kernelPath}' or '{initramfsPath}' does not exist. Run without --no-build first.");
        }

        return new MelodyDevImage(kernelPath, initramfsPath, osImagePath, UefiDiskPath: null);
    }

    /// <summary>
    /// Prepares a VM: finds QEMU and the firmware, creates a missing disk and composes the arguments. The boot tests use it as well,
    /// so they run with the settings of <c>dev</c>.
    /// </summary>
    /// <param name="options">Workflow options.</param>
    /// <param name="image">The files of the image.</param>
    /// <param name="output">Writer for status messages.</param>
    /// <param name="error">Writer for the reason when the host cannot run this VM.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="configure">Changes the QEMU profile before the arguments are composed, or <see langword="null"/>.</param>
    /// <returns>The VM to start, or <see langword="null"/> when this host cannot run it.</returns>
    internal static async Task<MelodyLaunch?> PrepareLaunchAsync(
        MelodyDevOptions options,
        MelodyDevImage image,
        TextWriter output,
        TextWriter error,
        Logger logger,
        CancellationToken cancellationToken = default,
        Action<QemuProfileOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(logger);

        var qemuPath = await QemuProvisioner.EnsureQemuAsync(
            options.TargetArchitecture,
            options.QemuExecutablePath,
            options.Offline,
            options.AutoInstallQemu,
            logger,
            cancellationToken).ConfigureAwait(false);

        var hostPlatform = QemuProfileOptions.DetectCurrentHostPlatform();
        var effectiveHeadless = options.Headless;
        if (!effectiveHeadless && hostPlatform == HostPlatform.Linux &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            logger.Warn("No DISPLAY or WAYLAND_DISPLAY environment variable detected on Linux; falling back to headless mode (-display none).");
            effectiveHeadless = true;
        }

        var hostAccelAvailable = QemuProfileBuilder.DetectHostAccelerationAvailable(hostPlatform);
        if (!hostAccelAvailable && hostPlatform == HostPlatform.Linux && options.Accelerator == QemuAccelerator.Auto)
        {
            logger.Warn("KVM (/dev/kvm) is unavailable or inaccessible; falling back to software TCG. On Linux, ensure /dev/kvm exists and your user is in the 'kvm' group.");
        }

        bool venusHostAvailable = false;
        if (options.GpuMode is QemuGpuMode.Venus or QemuGpuMode.Auto)
        {
            var venusProbe = QemuProfileBuilder.ProbeVenusHostSupport(qemuPath, hostPlatform);
            venusHostAvailable = venusProbe.IsSupported;
            if (!venusProbe.IsSupported)
            {
                if (options.GpuMode == QemuGpuMode.Venus)
                {
                    error.WriteLine($"ERROR: --gpu venus requested, but host is not qualified: {venusProbe.Reason}");
                    error.WriteLine("Hint: Use '--gpu sw' (or '--gpu auto') for portable software Vulkan (Lavapipe), or run on a Linux host with virglrenderer render-server + /dev/dri/renderD*.");
                    return null;
                }

                logger.Info($"GPU auto-probe: {venusProbe.Reason} Using portable virtio-gpu-pci + Lavapipe.");
            }
            else
            {
                logger.Info($"GPU Venus probe: {venusProbe.Reason}");
            }
        }

        var vmDir = ResolveVmStateDirectory(options, hostPlatform);
        var qemuOptions = new QemuProfileOptions
        {
            TargetArchitecture = options.TargetArchitecture,
            HostPlatform = hostPlatform,
            Accelerator = options.Accelerator,
            HostAccelerationAvailable = hostAccelAvailable,
            QemuExecutablePath = qemuPath,
            DisableSata = true,
            VmStateDirectory = vmDir,
            MemoryMiB = options.MemoryMiB,
            CpuCount = options.CpuCount,
            Headless = effectiveHeadless,
            GpuMode = options.GpuMode,
            VenusHostAvailable = venusHostAvailable,
            DisplayWidth = options.DisplayWidth,
            DisplayHeight = options.DisplayHeight,
            Network = options.Network,
            EnableDevChannel = !options.StandardMode,
            AttachDiskAsUsb = options.AttachDiskAsUsb,
            QmpPort = options.QmpPort,
            SerialPort = options.SerialPort,
            DevChannelPort = options.DevChannelPort,
            UseQmpMonitorObject = QemuProfileBuilder.ProbeQmpMonitorObjectSupport(qemuPath),
        };
        QemuUefiFirmware? firmware = null;

        if (options.UseUefiDiskBoot)
        {
            firmware = QemuFirmwareLocator.FindFirmware(
                options.TargetArchitecture,
                hostPlatform,
                qemuPath,
                options.FirmwareCodePath,
                options.FirmwareVarsPath);
            if (firmware is null)
            {
                error.WriteLine($"ERROR: Could not locate UEFI firmware (OVMF/AAVMF) for {options.TargetArchitecture} on {hostPlatform}.");
                error.WriteLine("Hint: Pass --firmware-code <path> --firmware-vars <template>, or install a matching OVMF/AAVMF pair.");
                return null;
            }

            qemuOptions.FirmwareCodePath = firmware.CodePath;
            qemuOptions.FirmwareVarsPath = QemuFirmwareLocator.GetVmVarsPath(vmDir);
            ArgumentNullException.ThrowIfNull(image.UefiDiskPath);
            qemuOptions.DiskImagePath = image.UefiDiskPath;
            logger.Info($"Standalone UEFI boot: disk='{image.UefiDiskPath}', firmware='{firmware.CodePath}' (fresh NVRAM='{qemuOptions.FirmwareVarsPath}').");
        }
        else
        {
            string? diskPath = options.DiskImagePath;
            if (string.IsNullOrWhiteSpace(diskPath) && options.Persistent)
            {
                diskPath = Path.Combine(Path.GetFullPath(options.OutputDirectory), "melody-disk.img");
            }

            string? effectiveOsImage = File.Exists(image.OsImagePath) ? image.OsImagePath : null;
            string extraCmdline = DevArguments;
            if (effectiveOsImage is not null)
            {
                extraCmdline += " melody.os=auto";
            }
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                diskPath = Path.GetFullPath(diskPath);
                if (!File.Exists(diskPath))
                {
                    // Direct boot needs an ESP, a 64 MiB data partition and two aligned GPT margins.
                    ArgumentOutOfRangeException.ThrowIfLessThan(options.DiskSizeMiB, 130, nameof(options.DiskSizeMiB));
                    Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
                    using (var fs = new FileStream(diskPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.SetLength((long)options.DiskSizeMiB * 1024L * 1024L);
                    }
                    output.WriteLine($"Created blank {options.DiskSizeMiB} MiB persistent disk image: {diskPath}");
                }

                // Use melody.install=auto when an EROFS OS disk is also attached so read-only melody-os is skipped automatically.
                extraCmdline += effectiveOsImage is not null ? " melody.install=auto" : " melody.install=/dev/vda";
            }

            qemuOptions.KernelPath = image.KernelPath;
            qemuOptions.InitramfsPath = image.InitramfsPath;
            qemuOptions.OsImagePath = effectiveOsImage;
            qemuOptions.DiskImagePath = diskPath;
            qemuOptions.QuietKernel = !options.VerboseKernel;
            if (options.MachineName is { } name && name != DevMachine.DefaultName) extraCmdline += $" melody.name={name}"; // The last one counts.
            qemuOptions.ExtraKernelCommandLine = AppendExtraKernelArguments(extraCmdline, options);
        }

        configure?.Invoke(qemuOptions);
        return new MelodyLaunch(QemuProfileBuilder.Build(qemuOptions), firmware, effectiveHeadless);
    }

    private static string AppendExtraKernelArguments(string commandLine, MelodyDevOptions options)
        => string.IsNullOrWhiteSpace(options.ExtraKernelArguments) ? commandLine : $"{commandLine} {options.ExtraKernelArguments.Trim()}";

    internal static bool ShouldIncludeUefiDataPartition(MelodyDevOptions options)
        => options.IncludeUefiDataPartition ?? (options.Persistent || !string.IsNullOrWhiteSpace(options.DiskImagePath));

    internal static string ResolveUefiDiskPath(MelodyDevOptions options, bool forBuild)
    {
        if (options.DiskImagePath is not null) ArgumentException.ThrowIfNullOrWhiteSpace(options.DiskImagePath);
        string defaultFileName = string.IsNullOrWhiteSpace(options.OutputDiskFileName) ? "melody-uefi.img" : options.OutputDiskFileName;
        var path = Path.GetFullPath(options.DiskImagePath ?? Path.Combine(options.OutputDirectory, defaultFileName));
        string vmDir = ResolveVmStateDirectory(options, QemuProfileOptions.DetectCurrentHostPlatform());
        if (string.Equals(Path.GetDirectoryName(path), vmDir, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Store the UEFI disk outside the private VM state directory.", nameof(options));

        if (forBuild)
        {
            if (HostPathSafety.Exists(path))
                throw new IOException($"Refusing to replace existing UEFI disk '{path}'. Use --no-build to boot it or select a new --disk or --out path.");
            if (ShouldIncludeUefiDataPartition(options))
                ArgumentOutOfRangeException.ThrowIfLessThan(options.DiskSizeMiB, 128, nameof(options.DiskSizeMiB));
        }

        return path;
    }

    /// <summary>
    /// Builds the complete dev <c>vmlinuz</c>, <c>initramfs.cpio.zst</c>, EROFS and optional UEFI disk
    /// (Alpine rootfs + compressed modules + <c>libxenoatom_linux.so</c> + NativeAOT <c>/init</c> +
    /// <c>.NET 11</c> runtime + Stage 2 <c>Melody.System</c>/<c>Melody.DemoApp</c> + the services of the image).
    /// </summary>
    /// <exception cref="InvalidDataException">The image has mistakes, for example a service without a grant. The message has all of them.</exception>
    public static async Task<MelodyDevBuildResult> BuildDevImageAsync(
        MelodyDevOptions options,
        Func<string?, string, string, string, bool, Logger, CancellationToken, Task<string?>> zigResolver,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(zigResolver);
        ArgumentNullException.ThrowIfNull(logger);

        // Refuse existing disks before starting downloads or touching any other build output.
        string? standaloneDiskPath = options.UseUefiDiskBoot ? ResolveUefiDiskPath(options, forBuild: true) : null;
        var commandLine = BuildStandaloneUefiCommandLine(options);
        if (SystemDiskLayout.FindCommandLineProblem(commandLine) is { } problem) throw new ArgumentException(problem, nameof(options));
        var lockPath = Path.GetFullPath(options.LockPath);
        var repoRoot = Path.GetDirectoryName(lockPath) ?? Directory.GetCurrentDirectory();
        var cacheDir = Path.GetFullPath(options.CacheDirectory);
        var toolsDir = Path.Combine(cacheDir, "tools");
        var outDir = Path.GetFullPath(options.OutputDirectory);
        var archName = options.TargetArchitecture == TargetArchitecture.X64 ? "x86_64" : "aarch64";
        var sdkRid = NativeAotCrossBuilder.GetLinuxMuslRid(options.TargetArchitecture);

        var manifest = SubstrateLockManager.Load(lockPath);
        var verify = SubstrateLockManager.Verify(manifest);
        if (!verify.IsValid)
        {
            throw new InvalidDataException(string.Join(Environment.NewLine, verify.Errors));
        }

        if (!manifest.Alpine.Architectures.TryGetValue(archName, out var archLock))
        {
            throw new InvalidDataException($"Architecture '{archName}' is not defined in '{lockPath}'.");
        }

        var requestedFlavor = options.KernelFlavor ?? manifest.Alpine.DefaultKernelFlavor;
        if (!archLock.KernelFlavors.TryGetValue(requestedFlavor, out var selectedFlavor))
        {
            throw new InvalidDataException($"Kernel flavor '{requestedFlavor}' is not defined in '{lockPath}'.");
        }

        if (!manifest.DotNetSdk.TryGetValue(sdkRid, out var sdkArtifact))
        {
            throw new InvalidDataException($".NET SDK artifact for '{sdkRid}' is not defined in '{lockPath}'.");
        }

        Directory.CreateDirectory(outDir);
        using var http = new HttpClient();
        var cache = new ArtifactCache(cacheDir, options.Offline, http);

        logger.Info($"Ensuring pinned Alpine {manifest.Alpine.Release} ({archName}) kernel, packages, .NET SDK, and Zig...");
        var kernelPackagePath = await cache.EnsureArtifactAsync(selectedFlavor.Url, selectedFlavor.Sha256, null, cancellationToken).ConfigureAwait(false);
        var sdkTarballPath = await cache.EnsureArtifactAsync(sdkArtifact.Url, sdkArtifact.Sha256, sdkArtifact.Sha512, cancellationToken).ConfigureAwait(false);
        var resolvedZig = await zigResolver(options.ZigExecutablePath, lockPath, cacheDir, toolsDir, options.Offline, logger, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException("Zig toolchain could not be resolved from cache or PATH.");

        var cachedPackages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pkg in archLock.Packages)
        {
            cachedPackages[pkg.Name] = await cache.EnsureArtifactAsync(pkg.Url, pkg.Sha256, null, cancellationToken).ConfigureAwait(false);
        }

        if (!cachedPackages.TryGetValue("musl", out var muslApkPath) ||
            !cachedPackages.TryGetValue("libgcc", out var libgccApkPath))
        {
            throw new InvalidDataException("Lockfile is missing required 'musl' or 'libgcc' packages for NativeAOT cross-linking.");
        }

        // First, because a mistake in the path is found in a second.
        var images = await ImageProject.ReadAsync(options.ImageProjectPath ?? ImageProject.GetDefaultPath(repoRoot, isDevelopment: !options.StandardMode), options.ArtifactsDirectory, cancellationToken).ConfigureAwait(false);

        // 1. Cross-build NativeAOT Stage 1 (/init) and Stage 2 CoreCLR assemblies
        var bootstrapProject = Path.Combine(repoRoot, "src", "XenoAtom.Melody.Bootstrap", "XenoAtom.Melody.Bootstrap.csproj");
        var initPath = Path.Combine(outDir, "init");
        await NativeAotCrossBuilder.BuildNativeProgramAsync(
            bootstrapProject,
            initPath,
            options.TargetArchitecture,
            resolvedZig,
            muslApkPath,
            libgccApkPath,
            toolsDir,
            options.ArtifactsDirectory,
            options.Offline,
            logger,
            cancellationToken).ConfigureAwait(false);

        var stage2StagingDir = Path.Combine(outDir, $"stage2-{sdkRid}");
        var stage2 = await Stage2Publisher.PublishAsync(
            repoRoot,
            stage2StagingDir,
            images,
            options.TargetArchitecture,
            options.ArtifactsDirectory,
            options.Offline,
            logger,
            cancellationToken).ConfigureAwait(false);
        var services = await ImageServices.ReadAsync(images, stage2.ServiceDirectories, logger, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.GenerationLabel))
        {
            WriteGenerationLabel(stage2.SystemDirectory, options.GenerationLabel);
        }

        // 2. Cross-build freestanding libxenoatom_linux.so
        var shimSourceDir = Path.Combine(repoRoot, "src", "native", "xenoatom_linux");
        var shimPath = Path.Combine(outDir, "libxenoatom_linux.so");
        await NativeShimBuilder.BuildAsync(new NativeShimBuildOptions
        {
            SourceDirectory = shimSourceDir,
            OutputFilePath = shimPath,
            TargetArchitecture = options.TargetArchitecture,
            ZigExecutablePath = resolvedZig,
            VerifyElfAudit = true,
        }, cancellationToken).ConfigureAwait(false);

        // 3. Build production split layout:
        //    - Tiny boot initramfs (initramfs.cpio.zst): /init + libxenoatom_linux.so + minimal Stage 1 ELF closure
        //      + compressed kernel modules (including erofs.ko.gz).
        //    - Read-only demand-paged EROFS OS image (melody-os.erofs), the complete root after early boot: mountpoints, /etc,
        //      full /usr (Alpine runtime libs + .NET 11 + XenoAtom.Melody.App/<ver>/), all kernel modules (hotplug), the
        //      programs that format a disk, prebuilt /melody/bin/gen-<id>/ + /melody/apps/melody.demo/ + optional GPU firmware.
        var bootRootFs = new UnixInMemoryFileSystem();
        var bootInitramfs = new InitramfsBuilder(bootRootFs, initializeSkeleton: true);

        var osRootFs = new UnixInMemoryFileSystem();
        var osBuilder = new InitramfsBuilder(osRootFs, initializeSkeleton: true);

        var kernelFs = new UnixInMemoryFileSystem();
        await using (var kernelStream = File.OpenRead(kernelPackagePath))
        {
            ApkExtractor.ExtractToFileSystem(kernelStream, kernelFs, new ApkExtractionOptions { AllowAbsoluteSymlinks = true });
        }

        var kernelImagePath = "/boot/vmlinuz-" + selectedFlavor.PackageName["linux-".Length..];
        var kernelImage = ReadGuestFile(kernelFs, kernelImagePath);
        if (standaloneDiskPath is not null) NativeUefiBootBuilder.ValidateEfiStub(kernelImage, options.TargetArchitecture);
        var releases = ((UnixDirectory)kernelFs.GetEntry("/lib/modules")).Entries.OfType<UnixDirectory>().ToArray();
        if (releases.Length != 1)
        {
            throw new InvalidDataException("Kernel package must contain exactly one module release.");
        }

        var release = releases[0].Name;
        var requestedFeatures = options.Features is { Count: > 0 } ? options.Features : selectedFlavor.Features;
        var (bootFeatures, osFeatures) = PartitionModuleFeatures(requestedFeatures, options.IncludeHardwareGpuSupport);
        var bootModulePackageSet = KernelModulePlanner.BuildPackageSet(
            kernelFs,
            release,
            bootFeatures,
            selectedFlavor.BootModules);
        bootInitramfs.AddKernelModulePackage(bootModulePackageSet);

        // The OS image holds every module, because the initramfs, which finds and mounts it, is gone after that. Most are only there,
        // also those of bare-metal GPUs (drm-hw: amdgpu, i915, xe, nouveau, ARM64), which need its /lib/firmware.
        var osModulePackageSet = osFeatures is null
            ? bootModulePackageSet
            : KernelModulePlanner.BuildPackageSet(kernelFs, release, osFeatures, selectedFlavor.BootModules);
        osBuilder.AddKernelModulePackage(osModulePackageSet, writeBootModulesList: false);
        int totalPackagedModules = osModulePackageSet.Modules.Count;
        if (osFeatures is not null)
        {
            logger.Info($"Packaged {bootModulePackageSet.Modules.Count} early-boot module(s) in initramfs + {osModulePackageSet.Modules.Count} total module(s) in melody-os.erofs for '{release}'.");
        }
        else
        {
            logger.Info($"Packaged {bootModulePackageSet.Modules.Count} compressed kernel module(s) for '{release}'.");
        }

        var filteredPackages = FilterPackagesForImageProfile(archLock.Packages, options.IncludeHardwareGpuSupport, options.GpuMode);

        // Populate tiny boot initramfs with Stage 1's minimal native packages, and full OS EROFS with the complete userland.
        foreach (var pkg in filteredPackages)
        {
            var extractOpts = new ApkExtractionOptions
            {
                StripDocumentationAndHeaders = true,
                AllowAbsoluteSymlinks = true,
                AllowOverwrite = false,
            };

            if (BootInitramfsPackages.Contains(pkg.Name))
            {
                await using var bootPkgStream = File.OpenRead(cachedPackages[pkg.Name]);
                ApkExtractor.ExtractToFileSystem(bootPkgStream, bootRootFs, extractOpts);
            }

            await using var osPkgStream = File.OpenRead(cachedPackages[pkg.Name]);
            ApkExtractor.ExtractToFileSystem(osPkgStream, osRootFs, extractOpts);
        }

        if (options.IncludeHardwareGpuSupport &&
            archLock.OptionalPackages is not null &&
            archLock.OptionalPackages.TryGetValue("gpu-firmware", out var gpuFirmwarePackages))
        {
            foreach (var fwPkg in gpuFirmwarePackages)
            {
                logger.Info($"Ensuring bare-metal GPU firmware package '{fwPkg.Name}-{fwPkg.Version}'...");
                var fwPath = await cache.EnsureArtifactAsync(fwPkg.Url, fwPkg.Sha256, null, cancellationToken).ConfigureAwait(false);
                await using var fwStream = File.OpenRead(fwPath);
                ApkExtractor.ExtractToFileSystem(fwStream, osRootFs, new ApkExtractionOptions
                {
                    StripDocumentationAndHeaders = true,
                    AllowAbsoluteSymlinks = true,
                    AllowOverwrite = false,
                });
            }
        }

        byte[] shimBytes = await File.ReadAllBytesAsync(shimPath, cancellationToken).ConfigureAwait(false);
        byte[] initBytes = await File.ReadAllBytesAsync(initPath, cancellationToken).ConfigureAwait(false);
        bootInitramfs.SetNativeShim(shimBytes);
        bootInitramfs.SetInitBinary(initBytes);
        osBuilder.SetNativeShim(shimBytes);

        // 4. Audit native ELF closure on both roots: the tiny boot initramfs and the OS image that replaces it.
        var bootClosureAudit = ElfInspector.AuditNativeClosure(bootRootFs);
        if (!bootClosureAudit.IsValid)
        {
            throw new InvalidDataException("Boot initramfs ELF closure audit failed:" + Environment.NewLine + string.Join(Environment.NewLine, bootClosureAudit.Violations));
        }

        var osClosureAudit = ElfInspector.AuditNativeClosure(osRootFs);
        if (!osClosureAudit.IsValid)
        {
            throw new InvalidDataException("OS image ELF closure audit failed:" + Environment.NewLine + string.Join(Environment.NewLine, osClosureAudit.Violations));
        }

        // 5. Pack .NET 11 runtime subset, layered XenoAtom.Melody.App shared framework,
        //    content-addressed Stage 2 generation + integrity manifest, and distributed DemoApp into melody-os.erofs.
        var (generationId, sharedFramework) = PackManagedOsIntoInitramfs(
            osBuilder,
            sdkTarballPath,
            sdkArtifact.Version,
            sdkRid,
            stage2.SystemDirectory,
            stage2.DemoAppDirectory,
            services,
            options.StandardMode ? "os" : DevGenerationPrefix,
            logger);

        // 6. Write vmlinuz, tiny zstd initramfs.cpio.zst, and demand-paged melody-os.erofs atomically.
        var finalKernelPath = Path.Combine(outDir, "vmlinuz");
        var finalInitramfsPath = Path.Combine(outDir, "initramfs.cpio.zst");
        var finalOsImagePath = Path.Combine(outDir, "melody-os.erofs");
        WriteFileAtomic(finalKernelPath, kernelImage);
        bootInitramfs.WriteToFile(finalInitramfsPath, new InitramfsBuildOptions { Compression = InitramfsCompression.Zstd });
        var erofsResult = ErofsImageBuilder.WriteToFile(osRootFs, finalOsImagePath, new ErofsBuildOptions
        {
            VolumeName = "melody-os",
            NormalizedTimestamp = InitramfsBuildOptions.DefaultTimestamp,
            NormalizeOwnershipToRoot = true,
            InlineData = true,
            Compression = ErofsCompressionKind.None,
            Checksum = true,
        });

        string initrdMiB = (new FileInfo(finalInitramfsPath).Length / (1024.0 * 1024.0)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string erofsMiB = (erofsResult.TotalBytes / (1024.0 * 1024.0)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        logger.Info($"Emitted tiny boot initramfs ({initrdMiB} MiB zstd) + read-only EROFS OS image ({erofsMiB} MiB, {erofsResult.FileCount} files, {erofsResult.SymlinkCount} symlinks).");

        var initramfsBytes = await File.ReadAllBytesAsync(finalInitramfsPath, cancellationToken).ConfigureAwait(false);
        SystemImageFile osFile;
        await using (var osImage = File.OpenRead(finalOsImagePath)) osFile = SystemImageFile.FromStream(osImage);
        var imageInfo = new SystemImageInfo(
            SystemImageInfo.CurrentFormat,
            sharedFramework.FrameworkVersion,
            generationId,
            options.TargetArchitecture == TargetArchitecture.Arm64 ? "arm64" : "x64",
            commandLine,
            osFile,
            SystemImageFile.FromBytes(kernelImage),
            SystemImageFile.FromBytes(initramfsBytes));
        WriteFileAtomic(Path.Combine(outDir, SystemDiskLayout.ImageInfoFileName), imageInfo.ToJson());

        string? uefiLoaderPath = null;
        if (standaloneDiskPath is not null)
        {
            uefiLoaderPath = GetUefiLoaderPath(options);
            var files = new MelodyDevImage(finalKernelPath, finalInitramfsPath, finalOsImagePath, UefiDiskPath: null);
            await BuildStandaloneDiskAsync(options, files, standaloneDiskPath, resolvedZig, configure: null, logger, cancellationToken).ConfigureAwait(false);
        }

        return new MelodyDevBuildResult(
            finalKernelPath,
            finalInitramfsPath,
            initPath,
            release,
            totalPackagedModules,
            finalOsImagePath,
            uefiLoaderPath,
            standaloneDiskPath,
            generationId);
    }

    private static string GetUefiLoaderPath(MelodyDevOptions options)
        => Path.Combine(Path.GetFullPath(options.OutputDirectory), options.TargetArchitecture == TargetArchitecture.Arm64 ? "BOOTAA64.EFI" : "BOOTX64.EFI");

    /// <summary>
    /// Builds the boot loader and writes a new disk that starts an image. The boot tests use it as well, so they start the disk of <c>dev --uefi</c>.
    /// </summary>
    /// <param name="options">Workflow options.</param>
    /// <param name="image">The files of the image, with <see cref="SystemDiskLayout.ImageInfoFileName"/> beside the OS image.</param>
    /// <param name="diskPath">Path of the new disk.</param>
    /// <param name="zigPath">Path of the Zig compiler.</param>
    /// <param name="configure">Changes the disk before it is written, or <see langword="null"/>.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Where the partitions are.</returns>
    internal static async Task<DiskImageBuildResult> BuildStandaloneDiskAsync(
        MelodyDevOptions options,
        MelodyDevImage image,
        string diskPath,
        string zigPath,
        Action<DiskImageBuildOptions>? configure,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        var loaderPath = GetUefiLoaderPath(options);
        var loaderName = Path.GetFileName(loaderPath);
        logger.Info($"Cross-building freestanding UEFI loader '{loaderName}' using Zig...");
        var loader = await NativeUefiBootBuilder.BuildAsync(new NativeUefiBootBuildOptions
        {
            SourceDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.LockPath))!, "src", "native", "melody_boot"),
            OutputFilePath = loaderPath,
            TargetArchitecture = options.TargetArchitecture,
            ZigExecutablePath = zigPath,
            VerifyPeAudit = true,
        }, cancellationToken).ConfigureAwait(false);
        string efiKiB = (new FileInfo(loaderPath).Length / 1024.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        logger.Info($"Built verified UEFI loader '{loaderName}' ({efiKiB} KiB, {loader.PeAudit?.Machine}/{loader.PeAudit?.Subsystem}).");

        var kernel = await File.ReadAllBytesAsync(image.KernelPath, cancellationToken).ConfigureAwait(false);
        var initramfs = await File.ReadAllBytesAsync(image.InitramfsPath, cancellationToken).ConfigureAwait(false);
        var infoPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(image.OsImagePath!))!, SystemDiskLayout.ImageInfoFileName);
        var disk = new DiskImageBuildOptions
        {
            Architecture = options.TargetArchitecture,
            // Both copies have their kernel and their initramfs here. An update must find room for larger ones.
            EspSizeBytes = Math.Max(256L << 20, (kernel.LongLength + initramfs.LongLength) * 3 + (1L << 20)),
            EfiLoaderBytes = await File.ReadAllBytesAsync(loaderPath, cancellationToken).ConfigureAwait(false),
            KernelBytes = kernel,
            InitramfsBytes = initramfs,
            ImageInfo = SystemImageInfo.Parse(await File.ReadAllBytesAsync(infoPath, cancellationToken).ConfigureAwait(false)),
            OsPartitionImagePath = image.OsImagePath,
            BlankDataPartitionSizeBytes = ShouldIncludeUefiDataPartition(options) ? (long)options.DiskSizeMiB << 20 : 0,
        };
        configure?.Invoke(disk);

        var result = DiskImageBuilder.BuildToFile(diskPath, disk, overwrite: false);
        string diskMiB = (result.TotalSizeBytes / (1024.0 * 1024.0)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        logger.Info($"Emitted standalone UEFI GPT disk image '{diskPath}' ({diskMiB} MiB, ESP + system copy A + empty copy B{(result.HasDataPartition ? " + blank MelodyData" : "")}).");
        return result;
    }

    internal static void WriteGenerationLabel(string systemStageDir, string label)
        => File.WriteAllText(Path.Combine(systemStageDir, "label.txt"), label);

    /// <summary>
    /// Partitions the requested feature profiles: the initramfs gets those of <see cref="InitramfsFeatureCatalog.InitramfsFeatures"/>,
    /// and the EROFS OS image gets all. <c>OsFeatures</c> is <see langword="null"/> when both have the same.
    /// </summary>
    internal static (IReadOnlyList<string> BootFeatures, IReadOnlyList<string>? OsFeatures) PartitionModuleFeatures(
        IEnumerable<string> requestedFeatures,
        bool includeHardwareGpuSupport)
    {
        ArgumentNullException.ThrowIfNull(requestedFeatures);
        string[] osFeatures =
        [
            .. requestedFeatures
                .Concat(includeHardwareGpuSupport ? ["erofs", "drm-hw"] : ["erofs"])
                .Where(static feature => !string.IsNullOrWhiteSpace(feature))
                .Select(static feature => feature.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        string[] bootFeatures = [.. osFeatures.Where(static feature => InitramfsFeatureCatalog.InitramfsFeatures.Contains(feature, StringComparer.OrdinalIgnoreCase))];
        return (bootFeatures, bootFeatures.Length == osFeatures.Length ? null : osFeatures);
    }

    /// <summary>
    /// Composes the kernel command line that <see cref="SystemDiskLayout.ImageInfoFileName"/> has. The boot loader uses it. A direct start in QEMU has one of its own.
    /// </summary>
    internal static string BuildStandaloneUefiCommandLine(MelodyDevOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var consoleDev = options.TargetArchitecture == TargetArchitecture.Arm64 ? "ttyAMA0" : "ttyS0";
        var consoleArg = options.EnableFramebufferConsole
            ? $"console=tty0 console={consoleDev}"
            : $"console={consoleDev}";
        var cmdline = $"{consoleArg} rdinit=/init {KernelCommandLine.Shared}";
        if (!options.VerboseKernel)
        {
            cmdline += " loglevel=3";
        }

        cmdline += options.StandardMode
            ? " melody.mode=standard melody.os=auto"
            : $" {DevArguments} melody.os=auto";

        // An update can bring the image to another disk than the one of this build, and without the argument it would not use the data there.
        // An image that keeps no data by choice does not have it: PID 1 would refuse a write-protected USB stick.
        if (options.IncludeUefiDataPartition is not false)
        {
            cmdline += " melody.install=auto";
        }

        return AppendExtraKernelArguments(cmdline, options);
    }

    internal static IReadOnlyList<LockedApkPackage> FilterPackagesForImageProfile(
        IReadOnlyList<LockedApkPackage> packages,
        bool includeHardwareGpuSupport,
        QemuGpuMode gpuMode)
    {
        ArgumentNullException.ThrowIfNull(packages);
        bool keepGallium = includeHardwareGpuSupport || gpuMode != QemuGpuMode.Software;
        var filtered = new List<LockedApkPackage>(packages.Count);
        foreach (var pkg in packages)
        {
            if (!includeHardwareGpuSupport && BareMetalGpuIcdPackages.Contains(pkg.Name))
            {
                continue;
            }

            if (!keepGallium && string.Equals(pkg.Name, "mesa-dri-gallium", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            filtered.Add(pkg);
        }

        return filtered;
    }

    /// <summary>
    /// Packs the prebuilt managed Melody OS layer into <paramref name="initramfs"/>:
    /// <list type="bullet">
    /// <item><c>/usr/dotnet/</c> runtime subset (<c>dotnet</c>, <c>host/</c>, <c>shared/Microsoft.NETCore.App/</c>, and <c>shared/Microsoft.AspNetCore.App/</c> when a service needs it).</item>
    /// <item>Content-addressed layered shared framework <c>/usr/dotnet/shared/XenoAtom.Melody.App/&lt;ver&gt;/</c>.</item>
    /// <item>Content-addressed Stage 2 host <c>/melody/bin/gen-&lt;prefix&gt;-&lt;hash8&gt;/</c> with <c>rollForward: Disable</c>, its services, <c>boot-plan.json</c>, <c>policy.json</c> and <c>generation-manifest.json</c>. It is the only one in an image.</item>
    /// <item>Distributed framework-dependent <c>/melody/apps/melody.demo/</c> with <c>melody-app.json</c>.</item>
    /// </list>
    /// </summary>
    /// <param name="initramfs">Target initramfs builder.</param>
    /// <param name="sdkTarballPath">Path to the pinned .NET SDK tarball.</param>
    /// <param name="sdkVersion">Pinned .NET SDK version string for logging.</param>
    /// <param name="sdkRid">Target Linux musl RID (for example <c>linux-musl-x64</c>).</param>
    /// <param name="systemStageDir">Published framework-dependent <c>XenoAtom.Melody.System</c> directory.</param>
    /// <param name="demoAppStageDir">Published framework-dependent <c>XenoAtom.Melody.DemoApp</c> directory.</param>
    /// <param name="services">The services of the image.</param>
    /// <param name="generationPrefix">Short prefix for the content-addressed generation identifier (for example <c>dev</c> or <c>os</c>).</param>
    /// <param name="logger">Logger instance.</param>
    /// <returns>The generated content-addressed generation identifier and packed shared framework metadata.</returns>
    internal static (string GenerationId, MelodySharedFrameworkPackageResult SharedFramework) PackManagedOsIntoInitramfs(
        InitramfsBuilder initramfs,
        string sdkTarballPath,
        string sdkVersion,
        string sdkRid,
        string systemStageDir,
        string demoAppStageDir,
        ImageServices services,
        string generationPrefix,
        Logger logger)
    {
        ArgumentNullException.ThrowIfNull(initramfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkTarballPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkRid);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemStageDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(demoAppStageDir);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(generationPrefix);
        ArgumentNullException.ThrowIfNull(logger);

        logger.Info($"Packing .NET {sdkVersion} runtime ({sdkRid}) into /usr/dotnet/...");
        var needsAspNetCore = services.Plan.Services.Any(service => ModuleFiles.UsesAspNetCore(services.Directories[service.Id], service.Manifest.Entry));
        var runtimeFiles = PackDotNetRuntimeFromSdkTarball(sdkTarballPath, initramfs, needsAspNetCore);
        logger.Info($"Packed {runtimeFiles} .NET runtime file(s) into /usr/dotnet/.");

        var sharedFramework = MelodySharedFrameworkPacker.PackSharedFramework(
            initramfs,
            systemStageDir,
            sdkRid);
        logger.Info($"Packed shared framework '{sharedFramework.FrameworkName} {sharedFramework.FrameworkVersion}' ({sharedFramework.SharedAssemblies.Count} assemblies, parent Microsoft.NETCore.App {sharedFramework.ParentRuntimeVersion}).");

        var (generationId, generation) = MelodySharedFrameworkPacker.PackGeneration(initramfs, generationPrefix, systemStageDir, services, sharedFramework);
        logger.Info($"Packed {generation.PackedFiles.Count} file(s) of System and {services.Plan.Services.Length} service(s) + integrity manifest into {generation.GuestDirectory}/.");

        var demoAppPack = MelodySharedFrameworkPacker.PackFrameworkDependentModule(
            initramfs,
            demoAppStageDir,
            $"{MelodySharedFrameworkPacker.DefaultAppsDirectory}/melody.demo",
            "XenoAtom.Melody.DemoApp.dll",
            sharedFramework,
            new MelodyAppPackageSpec(
                Id: "melody.demo",
                Version: "0.1.0",
                EntryAssembly: "XenoAtom.Melody.DemoApp.dll",
                Description: "Capability-confined Melody V1b sample application"),
            rollForward: "LatestPatch");
        logger.Info($"Packed {demoAppPack.PackedFiles.Count} distributed app file(s) into {demoAppPack.GuestDirectory}/.");

        return (generationId, sharedFramework);
    }

    internal static int PackDotNetRuntimeFromSdkTarball(string sdkTarballPath, InitramfsBuilder initramfs, bool includeAspNetCore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkTarballPath);
        ArgumentNullException.ThrowIfNull(initramfs);

        var rootFs = initramfs.FileSystem;
        var dotnetDir = rootFs.TryGetEntry("/usr/dotnet", out var existingDir) && existingDir is UnixDirectory dir
            ? dir
            : rootFs.CreateDirectory("/usr/dotnet", createIntermediateDirectories: true);
        dotnetDir.Mode = Mode0755;

        using var fileStream = File.OpenRead(sdkTarballPath);
        using var gzip = new GZipStream(fileStream, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        dotnetDir.ReadFrom(tar, new TarReadOptions
        {
            Overwrite = true,
            AllowAbsoluteSymlinks = false,
            MaxTotalBytes = long.MaxValue,
            EntryFilter = path =>
            {
                const string prefix = "/usr/dotnet/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return false;
                }

                return ShouldIncludeDotNetRuntimeEntry(path[prefix.Length..], includeAspNetCore);
            },
        });

        if (dotnetDir.TryGetEntry("dotnet", out var dotnetEntry) &&
            dotnetEntry is UnixFile &&
            (dotnetEntry.Mode & UnixFileMode.UserExecute) == 0)
        {
            dotnetEntry.Mode = Mode0755;
        }

        int fileCount = CountRegularFiles(dotnetDir);
        if (fileCount == 0)
        {
            throw new InvalidDataException($"No .NET runtime entries found in SDK tarball '{sdkTarballPath}'.");
        }

        return fileCount;
    }

    private static int CountRegularFiles(UnixDirectory directory)
    {
        int count = 0;
        foreach (var entry in directory.Entries)
        {
            if (entry is UnixFile)
            {
                count++;
            }
            else if (entry is UnixDirectory subDir)
            {
                count += CountRegularFiles(subDir);
            }
        }

        return count;
    }

    private static bool ShouldIncludeDotNetRuntimeEntry(string relativePath, bool includeAspNetCore)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        return string.Equals(relativePath, "dotnet", StringComparison.Ordinal) ||
               string.Equals(relativePath, "host", StringComparison.Ordinal) ||
               relativePath.StartsWith("host/", StringComparison.Ordinal) ||
               string.Equals(relativePath, "shared", StringComparison.Ordinal) ||
               IsFramework("Microsoft.NETCore.App") ||
               (includeAspNetCore && IsFramework(ModuleFiles.AspNetCoreFramework));

        bool IsFramework(string name) =>
            relativePath.StartsWith($"shared/{name}", StringComparison.Ordinal) && (relativePath.Length == "shared/".Length + name.Length || relativePath["shared/".Length + name.Length] == '/');
    }

    private static byte[] ReadGuestFile(UnixInMemoryFileSystem fs, string path)
    {
        if (!fs.TryGetEntry(path, out var entry) || entry is not UnixFile file)
        {
            throw new InvalidDataException($"Missing regular guest file '{path}'.");
        }

        if (file.Content.Data is byte[] rawBytes)
        {
            return rawBytes;
        }

        using var ms = new MemoryStream();
        file.Content.CopyTo(ms);
        return ms.ToArray();
    }

    private static void WriteFileAtomic(string path, byte[] bytes)
    {
        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static async Task StreamSerialConsoleAsync(string serialEndpoint, TextWriter output, CancellationToken cancellationToken)
    {
        Stream? stream = null;
        try
        {
            // Retry briefly while QEMU initializes its server chardev listener.
            for (int attempt = 0; attempt < 50 && !cancellationToken.IsCancellationRequested; attempt++)
            {
                try
                {
                    if (serialEndpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal) &&
                        int.TryParse(serialEndpoint["127.0.0.1:".Length..], out var port))
                    {
                        var tcp = new TcpClient();
                        try
                        {
                            await tcp.ConnectAsync("127.0.0.1", port, cancellationToken).ConfigureAwait(false);
                            stream = tcp.GetStream();
                            break;
                        }
                        catch
                        {
                            tcp.Dispose();
                            throw;
                        }
                    }
                    else
                    {
                        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                        try
                        {
                            await socket.ConnectAsync(new UnixDomainSocketEndPoint(serialEndpoint), cancellationToken).ConfigureAwait(false);
                            stream = new NetworkStream(socket, ownsSocket: true);
                            break;
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }

            if (stream is null)
            {
                return;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                await output.WriteLineAsync(line).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static string ResolveVmStateDirectory(MelodyDevOptions options, HostPlatform hostPlatform)
    {
        var candidate = Path.GetFullPath(options.VmStateDirectory ?? Path.Combine(options.OutputDirectory, "vm"));
        // Linux/macOS AF_UNIX sun_path is bounded (104-108 bytes). Use a short private temp directory
        // when the workspace path would make "<vmDir>/serial.sock" exceed the safe limit.
        if (hostPlatform != HostPlatform.Windows &&
            Encoding.UTF8.GetByteCount(Path.Combine(candidate, "serial.sock")) > 96)
        {
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(candidate)))[..8];
            return Path.Combine(Path.GetTempPath(), $"melody-vm-{hash}");
        }

        return candidate;
    }
}
