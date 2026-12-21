// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.CommandLine;
using XenoAtom.Logging;
using XenoAtom.Logging.Writers;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Packaging;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder;

/// <summary>
/// Entrypoint for the <c>melody-builder</c> CLI.
/// </summary>
public static class Program
{
    /// <summary>
    /// Runs the <c>melody-builder</c> CLI.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>Process exit code (<c>0</c> on success).</returns>
    public static async Task<int> Main(string[] args)
    {
        var logConfig = new LogManagerConfig
        {
            RootLogger =
            {
                MinimumLevel = LogLevel.Info,
                Writers =
                {
                    new StreamLogWriter(Console.OpenStandardError(), ownsStream: false),
                },
            },
        };

        LogManager.Initialize(logConfig);
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var logger = LogManager.GetLogger("MelodyBuilder");
            var app = BuildCommandApp(logger, cancellation.Token);
            return await app.RunAsync(args).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("ERROR: Operation cancelled.");
            return 130;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
                                       UnauthorizedAccessException or HttpRequestException or JsonException or Win32Exception or
                                       OverflowException or NotSupportedException)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            LogManager.Shutdown();
        }
    }

    /// <summary>
    /// Constructs the <see cref="CommandApp"/> for <c>melody-builder</c>.
    /// Exposed for unit testing CLI parsing and command dispatch.
    /// </summary>
    /// <param name="logger">Logger instance for diagnostic messages.</param>
    /// <returns>The configured <see cref="CommandApp"/>.</returns>
    public static CommandApp BuildCommandApp(Logger logger)
        => BuildCommandApp(logger, CancellationToken.None);

    private static CommandApp BuildCommandApp(Logger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(logger);

        const string _ = "";
        var lockPath = FindDefaultLockPath();
        var cacheDir = Path.Combine(Path.GetDirectoryName(lockPath) ?? Directory.GetCurrentDirectory(), ".melody-cache");
        var arch = "x86_64";
        void SetArchitecture(string? value) => arch = ParseTargetArchitecture(value ?? "") == TargetArchitecture.X64 ? "x86_64" : "aarch64";
        var offline = false;

        // lock options
        var lockUpdate = false;
        var lockIncludeToolchains = false;

        // verify-lock options
        var verifyCheckCache = false;

        // build-shim options
        var shimSourceDir = Path.Combine(Path.GetDirectoryName(lockPath) ?? Directory.GetCurrentDirectory(), "src", "native", "xenoatom_linux");
        var shimOutput = Path.Combine(Directory.GetCurrentDirectory(), "out", "libxenoatom_linux.so");
        string? zigPath = null;

        // pack / build options
        var outputDir = Path.Combine(Directory.GetCurrentDirectory(), "out");
        string? kernelFlavor = null;
        string? featuresCsv = null;
        var compressInitramfs = true;
        var skipShim = false;
        var withManagedOs = false;
        string? initBinaryPath = null;
        string? efiLoaderPath = null;
        string? packKernelPath = null;
        string? dataPartitionPath = null;
        string? localNuGetDir = null;
        var recordedVersion = "0.1.0-melody.1";

        // dev options
        string? devOutDir = null;
        var devHeadless = false;
        var devNoBuild = false;
        var devNoRun = false;
        var devAutoInstallQemu = true;
        var devMemoryMiB = 2048;
        var devCpus = 2;
        var devDisplayWidth = 1280;
        var devDisplayHeight = 720;
        var devPersistent = false;
        string? devDiskPath = null;
        int? devDiskSizeMiB = null;
        var gpuModeStr = "sw";
        var includeHwGpu = false;
        var verboseKernel = false;
        var devUefi = false;
        string? devFirmwareCode = null;
        string? devFirmwareVars = null;

        // usb options
        string? usbOutDir = null;
        string? usbDiskPath = null;
        int? usbDiskSizeMiB = null;
        var usbStateless = false;
        var usbTestQemu = false;
        var usbNoBuild = false;
        var usbHeadless = false;
        var usbIncludeHwGpu = true;

        // run options
        string? qemuPath = null;
        string? runKernelPath = null;
        string? runInitramfsPath = null;
        string? runOsImagePath = null;
        string? runDiskPath = null;
        string? runVmDir = null;
        var runMemoryMiB = 1024;
        var runCpus = 2;
        var runHeadless = true;
        var runDryRun = false;
        var runAccel = "auto";
        string? firmwareCodePath = null;
        string? firmwareVarsPath = null;
        var qmpPort = 4444;
        var serialPort = 4445;
        var devPort = 4446;

        var app = new CommandApp("melody-builder")
        {
            new CommandUsage(),
            _,
            "Pure C# image builder, substrate fetcher, and QEMU runner for XenoAtom.Melody.",
            _,
            "Global options:",
            { "lock=", "Path to substrate.lock.json {PATH}", v => lockPath = v },
            { "cache=", "Path to artifact cache directory {DIR}", v => cacheDir = v },
            { "arch=", "Target Alpine architecture: x86_64 or aarch64 {ARCH}", (string? v) => SetArchitecture(v) },
            { "offline", "Forbid all network access; fail cleanly on cache misses", v => offline = v is not null },
            new HelpOption(),
            _,
            "Commands:",
            new Command("dev", "Build and boot Melody OS in QEMU in one command (auto-fetches substrate, cross-builds /init + Stage 2, launches windowed QEMU)")
            {
                new CommandUsage(),
                _,
                { "arch=", "Target Alpine architecture: x86_64 or aarch64 {ARCH}", (string? v) => SetArchitecture(v) },
                { "out=", "Output directory for built dev artifacts (defaults to out/dev-<arch>) {DIR}", v => devOutDir = v },
                { "flavor=", "Kernel flavor (linux-lts or linux-virt) {FLAVOR}", v => kernelFlavor = v },
                { "features=", "Comma-separated mkinitfs feature list overriding lockfile features {LIST}", v => featuresCsv = v },
                { "headless", "Run QEMU headless (-display none) instead of opening a GUI window", v => devHeadless = v is not null },
                { "no-build", "Skip rebuilding and launch existing out/dev-<arch> artifacts", v => devNoBuild = v is not null },
                { "no-run", "Build complete dev image artifacts without launching QEMU", v => devNoRun = v is not null },
                { "no-install-qemu", "Do not attempt automatic QEMU installation via winget/brew if missing", v => devAutoInstallQemu = v is null },
                { "qemu=", "Explicit path to qemu-system binary {PATH}", v => qemuPath = v },
                { "zig=", "Explicit path to zig executable {PATH}", v => zigPath = v },
                { "memory=", "Guest memory in MiB (default 2048) {MIB}", (int v) => devMemoryMiB = v },
                { "cpus=", "Guest vCPU count (default 2) {COUNT}", (int v) => devCpus = v },
                { "accel=", "Accelerator: auto, whpx, hvf, kvm, tcg {ACCEL}", v => runAccel = v },
                { "width=", "Initial virtio-gpu display width in pixels (default 1280) {PX}", (int v) => devDisplayWidth = v },
                { "height=", "Initial virtio-gpu display height in pixels (default 720) {PX}", (int v) => devDisplayHeight = v },
                { "qmp-port=", "Loopback QMP port (default 4444) {PORT}", (int v) => qmpPort = v },
                { "serial-port=", "Loopback serial console port (default 4445) {PORT}", (int v) => serialPort = v },
                { "dev-port=", "Loopback Melody dev-channel port (default 4446) {PORT}", (int v) => devPort = v },
                { "persistent", "Attach a persistent disk, or add MelodyData when creating a standalone UEFI disk", v => devPersistent = v is not null },
                { "disk=", "Persistent disk path; with --uefi create a new disk here or reuse it with --no-build {PATH}", v => devDiskPath = v },
                { "disk-size=", "Size in MiB: direct disk (min 130) or UEFI MelodyData (min 128), default 1024 {MIB}", (int v) => devDiskSizeMiB = v },
                { "gpu=", "QEMU GPU mode: sw (virtio-gpu + Lavapipe), venus (virtio-gpu-gl + Venus), or auto (default sw) {MODE}", v => gpuModeStr = v },
                { "hw-gpu", "Include bare-metal GPU kernel modules (drm-hw: i915, xe, amdgpu, nouveau, ARM64) and pinned /lib/firmware GPU microcode", v => includeHwGpu = v is not null },
                { "uefi", "Create a standalone UEFI GPT disk via OVMF/AAVMF; use --no-build to boot an existing disk", v => devUefi = v is not null },
                { "firmware-code=", "Explicit OVMF/AAVMF read-only UEFI firmware code path for --uefi {PATH}", v => devFirmwareCode = v },
                { "firmware-vars=", "Explicit OVMF/AAVMF blank NVRAM template path for --uefi {PATH}", v => devFirmwareVars = v },
                { "verbose-kernel", "Emit full kernel dmesg boot output to serial instead of loglevel=3", v => verboseKernel = v is not null },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var targetArch = ParseTargetArchitecture(arch);
                    var repoRoot = Path.GetDirectoryName(Path.GetFullPath(lockPath)) ?? Directory.GetCurrentDirectory();
                    var resolvedOut = devOutDir ?? Path.Combine(repoRoot, "out", $"dev-{arch}");
                    var accel = ParseAccelerator(runAccel);
                    var gpuMode = ParseGpuMode(gpuModeStr);
                    if (devDiskSizeMiB.HasValue && ((!devPersistent && string.IsNullOrWhiteSpace(devDiskPath)) ||
                        (devUefi && devNoBuild)))
                        throw new ArgumentException("--disk-size requires --persistent or --disk and cannot resize an existing --uefi --no-build disk.");

                    var features = !string.IsNullOrWhiteSpace(featuresCsv)
                        ? featuresCsv.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : null;

                    return await MelodyDevOrchestrator.RunAsync(
                        new MelodyDevOptions
                        {
                            LockPath = lockPath,
                            CacheDirectory = cacheDir,
                            OutputDirectory = resolvedOut,
                            TargetArchitecture = targetArch,
                            KernelFlavor = kernelFlavor,
                            Features = features,
                            Offline = offline,
                            NoBuild = devNoBuild,
                            NoRun = devNoRun,
                            Headless = devHeadless,
                            AutoInstallQemu = devAutoInstallQemu,
                            QemuExecutablePath = qemuPath,
                            ZigExecutablePath = zigPath,
                            MemoryMiB = devMemoryMiB,
                            CpuCount = devCpus,
                            Accelerator = accel,
                            GpuMode = gpuMode,
                            IncludeHardwareGpuSupport = includeHwGpu,
                            UseUefiDiskBoot = devUefi,
                            FirmwareCodePath = devFirmwareCode,
                            FirmwareVarsPath = devFirmwareVars,
                            VerboseKernel = verboseKernel,
                            DisplayWidth = devDisplayWidth,
                            DisplayHeight = devDisplayHeight,
                            QmpPort = qmpPort,
                            SerialPort = serialPort,
                            DevChannelPort = devPort,
                            Persistent = devPersistent,
                            DiskImagePath = devDiskPath,
                            DiskSizeMiB = devDiskSizeMiB ?? 1024,
                        },
                        EnsureCachedZigAsync,
                        ctx.Out,
                        ctx.Error,
                        logger,
                        cancellationToken).ConfigureAwait(false);
                }
            },
            new Command("usb", "Build a bare-metal flashable UEFI GPT USB image (hardware GPUs + firmware + standard mode + console=tty0) and optionally test-boot it via emulated xHCI USB in QEMU")
            {
                new CommandUsage(),
                _,
                { "arch=", "Target Alpine architecture: x86_64 or aarch64 {ARCH}", (string? v) => SetArchitecture(v) },
                { "out=", "Output directory for built USB artifacts (defaults to out/usb-<arch>) {DIR}", v => usbOutDir = v },
                { "disk=", "Output path for the raw flashable USB .img (defaults to <out>/melody-usb-<arch>.img) {PATH}", v => usbDiskPath = v },
                { "disk-size=", "Size in MiB for the persistent MelodyData partition formatted on first boot (min 128, default 512) {MIB}", (int v) => usbDiskSizeMiB = v },
                { "stateless", "Build a 2-partition read-only live USB image without a persistent MelodyData partition", v => usbStateless = v is not null },
                { "no-hw-gpu", "Exclude bare-metal GPU drivers (drm-hw) and /lib/firmware GPU microcode for a smaller software-only USB image", v => usbIncludeHwGpu = v is null },
                { "flavor=", "Kernel flavor (linux-lts or linux-virt) {FLAVOR}", v => kernelFlavor = v },
                { "features=", "Comma-separated mkinitfs feature list overriding lockfile features {LIST}", v => featuresCsv = v },
                { "zig=", "Explicit path to zig executable {PATH}", v => zigPath = v },
                { "verbose-kernel", "Emit full kernel dmesg boot output instead of loglevel=3", v => verboseKernel = v is not null },
                { "test-qemu", "Test-boot the generated USB image in QEMU via emulated xHCI USB 3.0 + blank-NVRAM OVMF/AAVMF", v => usbTestQemu = v is not null },
                { "no-build", "Skip rebuilding and boot an existing USB image with --test-qemu", v => usbNoBuild = v is not null },
                { "headless", "When used with --test-qemu, run QEMU headless (-display none)", v => usbHeadless = v is not null },
                { "qemu=", "Explicit path to qemu-system binary for --test-qemu {PATH}", v => qemuPath = v },
                { "memory=", "Guest memory in MiB for --test-qemu (default 2048) {MIB}", (int v) => devMemoryMiB = v },
                { "cpus=", "Guest vCPU count for --test-qemu (default 2) {COUNT}", (int v) => devCpus = v },
                { "accel=", "Accelerator for --test-qemu: auto, whpx, hvf, kvm, tcg {ACCEL}", v => runAccel = v },
                { "qmp-port=", "Loopback QMP port for --test-qemu (default 4444) {PORT}", (int v) => qmpPort = v },
                { "serial-port=", "Loopback serial console port for --test-qemu (default 4445) {PORT}", (int v) => serialPort = v },
                { "firmware-code=", "Explicit OVMF/AAVMF read-only UEFI firmware code path for --test-qemu {PATH}", v => devFirmwareCode = v },
                { "firmware-vars=", "Explicit OVMF/AAVMF blank NVRAM template path for --test-qemu {PATH}", v => devFirmwareVars = v },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var targetArch = ParseTargetArchitecture(arch);
                    if (usbStateless && usbDiskSizeMiB.HasValue)
                        throw new ArgumentException("--disk-size cannot be combined with --stateless.");
                    if (usbNoBuild && !usbTestQemu)
                        throw new ArgumentException("--no-build requires --test-qemu on the usb command.");
                    if (usbNoBuild && usbDiskSizeMiB.HasValue)
                        throw new ArgumentException("--disk-size cannot resize an existing USB image with --no-build.");

                    var repoRoot = Path.GetDirectoryName(Path.GetFullPath(lockPath)) ?? Directory.GetCurrentDirectory();
                    var resolvedOut = usbOutDir ?? Path.Combine(repoRoot, "out", $"usb-{arch}");
                    var accel = ParseAccelerator(runAccel);
                    var features = !string.IsNullOrWhiteSpace(featuresCsv)
                        ? featuresCsv.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : null;

                    var usbOptions = new MelodyDevOptions
                    {
                        LockPath = lockPath,
                        CacheDirectory = cacheDir,
                        OutputDirectory = resolvedOut,
                        OutputDiskFileName = $"melody-usb-{arch}.img",
                        TargetArchitecture = targetArch,
                        KernelFlavor = kernelFlavor,
                        Features = features,
                        Offline = offline,
                        NoBuild = usbNoBuild,
                        NoRun = !usbTestQemu,
                        Headless = usbHeadless,
                        AutoInstallQemu = devAutoInstallQemu,
                        QemuExecutablePath = qemuPath,
                        ZigExecutablePath = zigPath,
                        MemoryMiB = devMemoryMiB,
                        CpuCount = devCpus,
                        Accelerator = accel,
                        GpuMode = QemuGpuMode.Software,
                        IncludeHardwareGpuSupport = usbIncludeHwGpu,
                        UseUefiDiskBoot = true,
                        StandardMode = true,
                        EnableFramebufferConsole = true,
                        AttachDiskAsUsb = true,
                        FirmwareCodePath = devFirmwareCode,
                        FirmwareVarsPath = devFirmwareVars,
                        VerboseKernel = verboseKernel,
                        DisplayWidth = devDisplayWidth,
                        DisplayHeight = devDisplayHeight,
                        QmpPort = qmpPort,
                        SerialPort = serialPort,
                        DevChannelPort = devPort,
                        Persistent = !usbStateless,
                        IncludeUefiDataPartition = !usbStateless,
                        DiskImagePath = usbDiskPath,
                        DiskSizeMiB = usbDiskSizeMiB ?? 512,
                    };

                    var exitCode = await MelodyDevOrchestrator.RunAsync(
                        usbOptions,
                        EnsureCachedZigAsync,
                        ctx.Out,
                        ctx.Error,
                        logger,
                        cancellationToken).ConfigureAwait(false);

                    if (exitCode == 0 && !usbTestQemu)
                    {
                        var imgPath = MelodyDevOrchestrator.ResolveUefiDiskPath(usbOptions, forBuild: false);
                        ctx.Out.WriteLine();
                        ctx.Out.WriteLine($"Flashable bare-metal UEFI USB image ready: {imgPath}");
                        ctx.Out.WriteLine("  - Windows: Rufus (DD Image mode) or BalenaEtcher -> select your USB drive.");
                        ctx.Out.WriteLine($"  - Linux:   sudo dd if=\"{imgPath}\" of=/dev/sdX bs=4M status=progress conv=fsync");
                        ctx.Out.WriteLine($"  - macOS:   sudo dd if=\"{imgPath}\" of=/dev/rdiskN bs=4m");
                        ctx.Out.WriteLine("  - Firmware: Boot via UEFI (disable Secure Boot; no CSM/Legacy BIOS needed).");
                        ctx.Out.WriteLine($"  - Test in QEMU USB: melody-builder usb --arch {arch} --out \"{resolvedOut}\" --no-build --test-qemu");
                    }

                    return exitCode;
                }
            },
            new Command("verify-lock", "Validate substrate.lock.json schema, HTTPS origins, and pinned hashes")
            {
                new CommandUsage(),
                _,
                { "check-cache", "Also verify hashes of any matching artifacts already in cache", v => verifyCheckCache = v is not null },
                new HelpOption(),
                (ctx, _) =>
                {
                    var manifest = SubstrateLockManager.Load(lockPath);
                    var cache = verifyCheckCache ? new ArtifactCache(cacheDir, offline: true) : null;
                    var result = SubstrateLockManager.Verify(manifest, cache);

                    foreach (var warning in result.Warnings)
                    {
                        logger.Warn($"[verify-lock] {warning}");
                        ctx.Out.WriteLine($"WARN: {warning}");
                    }

                    if (!result.IsValid)
                    {
                        foreach (var error in result.Errors)
                        {
                            logger.Error($"[verify-lock] {error}");
                            ctx.Error.WriteLine($"ERROR: {error}");
                        }

                        return ValueTask.FromResult(1);
                    }

                    ctx.Out.WriteLine($"OK: '{lockPath}' is valid (Alpine {manifest.Alpine.Release}, {manifest.Alpine.Architectures.Count} arch(es), {manifest.DotNetSdk.Count} .NET SDK(s), {manifest.ZigToolchain.Count} Zig toolchain(s)).");
                    return ValueTask.FromResult(0);
                }
            },
            new Command("lock", "Inspect or update pinned hashes in substrate.lock.json")
            {
                new CommandUsage(),
                _,
                { "update", "Fetch upstream feeds/packages and update pinned versions and SHA-256 digests", v => lockUpdate = v is not null },
                { "include-toolchains", "Also download .NET SDK and Zig archives to compute SHA-256 digests", v => lockIncludeToolchains = v is not null },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var manifest = SubstrateLockManager.Load(lockPath);
                    if (!lockUpdate)
                    {
                        var result = SubstrateLockManager.Verify(manifest);
                        ctx.Out.WriteLine($"Lockfile: {lockPath}");
                        if (!result.IsValid)
                        {
                            foreach (var error in result.Errors) ctx.Error.WriteLine($"ERROR: {error}");
                            return 1;
                        }
                        ctx.Out.WriteLine($"Alpine release: {manifest.Alpine.Release} ({manifest.Alpine.MirrorBaseUrl})");
                        ctx.Out.WriteLine($"Status: {(result.IsValid ? "VALID" : $"INVALID ({result.Errors.Count} error(s))")}");
                        return result.IsValid ? 0 : 1;
                    }

                    if (offline)
                    {
                        ctx.Error.WriteLine("ERROR: Cannot run 'lock --update' while --offline is enabled.");
                        return 1;
                    }

                    logger.Info($"Updating substrate lockfile '{lockPath}'...");
                    using var http = new HttpClient();
                    var cache = new ArtifactCache(cacheDir, offline: false, httpClient: http);
                    await SubstrateLockManager.UpdateAsync(manifest, http, cache, lockIncludeToolchains, cancellationToken).ConfigureAwait(false);
                    SubstrateLockManager.Save(lockPath, manifest);
                    ctx.Out.WriteLine($"Updated '{lockPath}' successfully.");
                    return 0;
                }
            },
            new Command("fetch", "Download and verify all pinned artifacts for the selected architecture into .melody-cache/")
            {
                new CommandUsage(),
                _,
                { "flavor=", "Kernel flavor to fetch (linux-lts or linux-virt) {FLAVOR}", v => kernelFlavor = v },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var manifest = SubstrateLockManager.Load(lockPath);
                    var verify = SubstrateLockManager.Verify(manifest);
                    if (!verify.IsValid)
                    {
                        foreach (var err in verify.Errors)
                        {
                            ctx.Error.WriteLine($"ERROR: {err}");
                        }

                        return 1;
                    }

                    if (!manifest.Alpine.Architectures.TryGetValue(arch, out var archLock))
                    {
                        ctx.Error.WriteLine($"ERROR: Architecture '{arch}' is not defined in '{lockPath}'.");
                        return 1;
                    }
                    var sdkRid = arch == "aarch64" ? "linux-musl-arm64" : "linux-musl-x64";
                    var hostRid = NativeShimBuilder.GetCurrentHostRid();
                    var requestedFlavor = kernelFlavor ?? manifest.Alpine.DefaultKernelFlavor;
                    if (!archLock.KernelFlavors.ContainsKey(requestedFlavor) ||
                        !manifest.DotNetSdk.ContainsKey(sdkRid) || !manifest.ZigToolchain.ContainsKey(hostRid))
                        throw new InvalidDataException("Requested kernel flavor, guest SDK, or host toolchain is missing from the lockfile.");

                    using var http = new HttpClient();
                    var cache = new ArtifactCache(cacheDir, offline, http);

                    foreach (var repo in archLock.Repositories)
                    {
                        logger.Info($"Ensuring APKINDEX ({repo.Name}/{arch})...");
                        await cache.EnsureArtifactAsync(repo.IndexUrl, repo.IndexSha256, null, cancellationToken).ConfigureAwait(false);
                    }

                    if (archLock.KernelFlavors.TryGetValue(requestedFlavor, out var flavor))
                    {
                        logger.Info($"Ensuring kernel package {flavor.PackageName}-{flavor.Version}...");
                        await cache.EnsureArtifactAsync(flavor.Url, flavor.Sha256, null, cancellationToken).ConfigureAwait(false);
                    }

                    foreach (var pkg in archLock.Packages)
                    {
                        logger.Info($"Ensuring Alpine package {pkg.Name}-{pkg.Version}...");
                        await cache.EnsureArtifactAsync(pkg.Url, pkg.Sha256, null, cancellationToken).ConfigureAwait(false);
                    }

                    if (manifest.DotNetSdk.TryGetValue(sdkRid, out var sdk))
                    {
                        logger.Info($"Ensuring .NET SDK {sdk.Version} ({sdkRid})...");
                        await cache.EnsureArtifactAsync(sdk.Url, sdk.Sha256, sdk.Sha512, cancellationToken).ConfigureAwait(false);
                    }

                    if (manifest.ZigToolchain.TryGetValue(hostRid, out var zig))
                    {
                        logger.Info($"Ensuring Zig {zig.Version} ({hostRid})...");
                        await cache.EnsureArtifactAsync(zig.Url, zig.Sha256, zig.Sha512, cancellationToken).ConfigureAwait(false);
                    }

                    ctx.Out.WriteLine($"Fetched and verified substrate artifacts for '{arch}' into '{cacheDir}'.");
                    return 0;
                }
            },
            new Command("build-shim", "Cross-compile libxenoatom_linux.so using Zig and audit ELF64 properties")
            {
                new CommandUsage(),
                _,
                { "src=", "Native shim source directory {DIR}", v => shimSourceDir = v },
                { "out=", "Output .so file path {PATH}", v => shimOutput = v },
                { "zig=", "Explicit path to zig executable {PATH}", v => zigPath = v },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var targetArch = ParseTargetArchitecture(arch);
                    var toolsDir = Path.Combine(Path.GetFullPath(cacheDir), "tools");
                    var resolvedZig = await EnsureCachedZigAsync(zigPath, lockPath, cacheDir, toolsDir, offline, logger, cancellationToken).ConfigureAwait(false);
                    var result = await NativeShimBuilder.BuildAsync(new NativeShimBuildOptions
                    {
                        SourceDirectory = shimSourceDir,
                        OutputFilePath = shimOutput,
                        TargetArchitecture = targetArch,
                        ZigExecutablePath = resolvedZig,
                        VerifyElfAudit = true,
                    }, cancellationToken).ConfigureAwait(false);

                    ctx.Out.WriteLine($"Built and audited freestanding shim: {result.OutputFilePath}");
                    return 0;
                }
            },
            new Command("pack", "Pack initramfs, offline guest sources, and optional UEFI GPT/FAT32 disk image")
            {
                new CommandUsage(),
                _,
                { "out=", "Output directory {DIR}", v => outputDir = v },
                { "init=", "Path to Stage 1 /init binary {PATH}", v => initBinaryPath = v },
                { "efi-loader=", "Path to UEFI fallback loader binary {PATH}", v => efiLoaderPath = v },
                { "kernel=", "Kernel image required for a UEFI disk {PATH}", v => packKernelPath = v },
                { "data-part=", "Optional preformatted ext4/data partition image {PATH}", v => dataPartitionPath = v },
                { "nupkg-dir=", "Local directory containing locked .nupkg files {DIR}", v => localNuGetDir = v },
                { "version=", "Recorded semantic version for MinVerSkip=true {VERSION}", v => recordedVersion = v },
                { "gzip=", "Gzip-compress initramfs (true/false)", (bool v) => compressInitramfs = v },
                new HelpOption(),
                (ctx, _) =>
                {
                    var targetArch = ParseTargetArchitecture(arch);
                    RequireFile(initBinaryPath, "--init");
                    if (efiLoaderPath is not null)
                    {
                        RequireFile(efiLoaderPath, "--efi-loader");
                        RequireFile(packKernelPath, "--kernel");
                    }
                    if (dataPartitionPath is not null)
                    {
                        RequireFile(dataPartitionPath, "--data-part");
                        if (efiLoaderPath is null) throw new ArgumentException("--data-part requires --efi-loader.");
                    }
                    Directory.CreateDirectory(outputDir);

                    // 1. Pack initramfs
                    var initramfsBuilder = new InitramfsBuilder();
                    if (!string.IsNullOrWhiteSpace(initBinaryPath) && File.Exists(initBinaryPath))
                    {
                        var initBytes = File.ReadAllBytes(initBinaryPath);
                        ValidateInit(initBytes, targetArch);
                        initramfsBuilder.SetInitBinary(initBytes);
                    }
                    var packAudit = ElfInspector.AuditNativeClosure(initramfsBuilder.FileSystem);
                    if (!packAudit.IsValid) throw new InvalidDataException(string.Join(Environment.NewLine, packAudit.Violations));

                    var initramfsFile = Path.Combine(outputDir, compressInitramfs ? "initramfs.cpio.gz" : "initramfs.cpio");
                    initramfsBuilder.WriteToFile(initramfsFile, new InitramfsBuildOptions { CompressGzip = compressInitramfs });
                    ctx.Out.WriteLine($"Packed initramfs: {initramfsFile}");

                    // 2. Pack offline guest sources
                    var repoRoot = Path.GetDirectoryName(Path.GetFullPath(lockPath)) ?? Directory.GetCurrentDirectory();
                    var srcDir = Path.Combine(repoRoot, "src");
                    if (Directory.Exists(srcDir))
                    {
                        var packOptions = new GuestSourcePackOptions
                        {
                            SourceRootDirectory = srcDir,
                            OutputMelodyDirectory = Path.Combine(outputDir, "melody-guest"),
                            RecordedVersion = recordedVersion,
                        };
                        if (!string.IsNullOrWhiteSpace(localNuGetDir))
                        {
                            packOptions.LocalPackageSourceDirectories.Add(localNuGetDir);
                        }

                        var guestManifest = GuestSourcePacker.Pack(packOptions);
                        ctx.Out.WriteLine($"Packed {guestManifest.SourceFiles.Count} source file(s) and {guestManifest.Packages.Count} .nupkg(s).");
                    }

                    // 3. Optionally build GPT/FAT32 UEFI disk image
                    if (!string.IsNullOrWhiteSpace(efiLoaderPath) && File.Exists(efiLoaderPath))
                    {
                        var diskPath = Path.Combine(outputDir, $"melody-{arch}.img");
                        var diskResult = DiskImageBuilder.BuildToFile(diskPath, new DiskImageBuildOptions
                        {
                            Architecture = targetArch,
                            EfiLoaderBytes = File.ReadAllBytes(efiLoaderPath),
                            KernelBytes = File.ReadAllBytes(packKernelPath!),
                            InitramfsBytes = File.ReadAllBytes(initramfsFile),
                            InitramfsEspPath = compressInitramfs ? "/melody/initramfs.cpio.gz" : "/melody/initramfs.cpio",
                            DataPartitionImagePath = dataPartitionPath,
                        });
                        ctx.Out.WriteLine($"Built GPT/FAT32 disk image: {diskPath} ({diskResult.TotalSizeBytes / (1024 * 1024)} MiB, ESP {diskResult.EfiBootBinaryPath}).");
                    }

                    return ValueTask.FromResult(0);
                }
            },
            new Command("build", "Build native initramfs and optional UEFI disk from pinned packages and a supplied /init")
            {
                new CommandUsage(),
                _,
                { "out=", "Output directory {DIR}", v => outputDir = v },
                { "flavor=", "Kernel flavor (linux-lts or linux-virt) {FLAVOR}", v => kernelFlavor = v },
                { "features=", "Comma-separated mkinitfs feature list overriding lockfile features {LIST}", v => featuresCsv = v },
                { "skip-shim", "Skip cross-building libxenoatom_linux.so", v => skipShim = v is not null },
                { "init=", "Path to Stage 1 /init binary {PATH}", v => initBinaryPath = v },
                { "efi-loader=", "Path to UEFI fallback loader binary {PATH}", v => efiLoaderPath = v },
                { "nupkg-dir=", "Optional local directory containing locked .nupkg files to pack guest sources {DIR}", v => localNuGetDir = v },
                { "version=", "Recorded semantic version for MinVerSkip=true when packing guest sources {VERSION}", v => recordedVersion = v },
                { "zig=", "Explicit path to zig executable {PATH}", v => zigPath = v },
                { "hw-gpu", "Include bare-metal GPU kernel modules (drm-hw) and pinned GPU firmware blobs", v => includeHwGpu = v is not null },
                { "with-managed-os", "Also publish and pack prebuilt .NET 11 runtime, XenoAtom.Melody.App shared framework, Stage 2 host generation, and /melody/apps/melody.demo", v => withManagedOs = v is not null },
                new HelpOption(),
                async (ctx, _) =>
                {
                    RequireFile(initBinaryPath, "--init");
                    if (efiLoaderPath is not null) RequireFile(efiLoaderPath, "--efi-loader");
                    var manifest = SubstrateLockManager.Load(lockPath);
                    var verify = SubstrateLockManager.Verify(manifest);
                    if (!verify.IsValid)
                    {
                        foreach (var err in verify.Errors)
                        {
                            ctx.Error.WriteLine($"ERROR: {err}");
                        }

                        return 1;
                    }

                    if (!manifest.Alpine.Architectures.TryGetValue(arch, out var archLock))
                    {
                        ctx.Error.WriteLine($"ERROR: Architecture '{arch}' is not defined in '{lockPath}'.");
                        return 1;
                    }
                    var requestedFlavor = kernelFlavor ?? manifest.Alpine.DefaultKernelFlavor;
                    if (!archLock.KernelFlavors.TryGetValue(requestedFlavor, out var selectedFlavor))
                        throw new InvalidDataException($"Kernel flavor '{requestedFlavor}' is not defined in the lockfile.");

                    Directory.CreateDirectory(outputDir);
                    using var http = new HttpClient();
                    var cache = new ArtifactCache(cacheDir, offline, http);
                    var targetArch = ParseTargetArchitecture(arch);

                    var rootFs = new UnixInMemoryFileSystem();
                    var initramfs = new InitramfsBuilder(rootFs, initializeSkeleton: true);
                    var kernelPackage = await cache.EnsureArtifactAsync(selectedFlavor.Url, selectedFlavor.Sha256, null, cancellationToken).ConfigureAwait(false);
                    var kernelFs = new UnixInMemoryFileSystem();
                    using (var kernelStream = File.OpenRead(kernelPackage))
                        ApkExtractor.ExtractToFileSystem(kernelStream, kernelFs, new ApkExtractionOptions { AllowAbsoluteSymlinks = true });
                    var kernelImagePath = "/boot/vmlinuz-" + selectedFlavor.PackageName["linux-".Length..];
                    var kernelImage = ReadGuestFile(kernelFs, kernelImagePath);
                    var releases = ((UnixDirectory)kernelFs.GetEntry("/lib/modules")).Entries.OfType<UnixDirectory>().ToArray();
                    if (releases.Length != 1) throw new InvalidDataException("Kernel package must contain exactly one module release.");
                    var release = releases[0].Name;
                    var selectedFeatures = (!string.IsNullOrWhiteSpace(featuresCsv)
                        ? featuresCsv.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : selectedFlavor.Features.ToArray()).ToList();
                    if (includeHwGpu && !selectedFeatures.Any(f => string.Equals(f, "drm-hw", StringComparison.OrdinalIgnoreCase)))
                    {
                        selectedFeatures.Add("drm-hw");
                    }
                    var modulePackageSet = KernelModulePlanner.BuildPackageSet(
                        kernelFs,
                        release,
                        selectedFeatures,
                        selectedFlavor.BootModules);
                    initramfs.AddKernelModulePackage(modulePackageSet);
                    logger.Info($"Packaged {modulePackageSet.Modules.Count} compressed kernel module(s) for release '{release}' (features: {(selectedFeatures.Count > 0 ? string.Join(",", selectedFeatures) : "explicit-only")}).");

                    foreach (var pkg in archLock.Packages)
                    {
                        var pkgPath = await cache.EnsureArtifactAsync(pkg.Url, pkg.Sha256, null, cancellationToken).ConfigureAwait(false);
                        await using var pkgStream = File.OpenRead(pkgPath);
                        ApkExtractor.ExtractToFileSystem(pkgStream, rootFs, new ApkExtractionOptions
                        {
                            StripDocumentationAndHeaders = true,
                            AllowAbsoluteSymlinks = true,
                            AllowOverwrite = false,
                        });
                    }

                    if (includeHwGpu &&
                        archLock.OptionalPackages is not null &&
                        archLock.OptionalPackages.TryGetValue("gpu-firmware", out var gpuFwPackages))
                    {
                        foreach (var fwPkg in gpuFwPackages)
                        {
                            var fwPath = await cache.EnsureArtifactAsync(fwPkg.Url, fwPkg.Sha256, null, cancellationToken).ConfigureAwait(false);
                            await using var fwStream = File.OpenRead(fwPath);
                            ApkExtractor.ExtractToFileSystem(fwStream, rootFs, new ApkExtractionOptions
                            {
                                StripDocumentationAndHeaders = true,
                                AllowAbsoluteSymlinks = true,
                                AllowOverwrite = false,
                            });
                        }
                    }

                    if (!skipShim)
                    {
                        shimSourceDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(lockPath))!, "src", "native", "xenoatom_linux");
                        var builtShimPath = Path.Combine(outputDir, "libxenoatom_linux.so");
                        var toolsDir = Path.Combine(Path.GetFullPath(cacheDir), "tools");
                        var resolvedZig = await EnsureCachedZigAsync(zigPath, lockPath, cacheDir, toolsDir, offline, logger, cancellationToken).ConfigureAwait(false);
                        await NativeShimBuilder.BuildAsync(new NativeShimBuildOptions
                        {
                            SourceDirectory = shimSourceDir,
                            OutputFilePath = builtShimPath,
                            TargetArchitecture = targetArch,
                            ZigExecutablePath = resolvedZig,
                            VerifyElfAudit = true,
                        }, cancellationToken).ConfigureAwait(false);

                        initramfs.SetNativeShim(await File.ReadAllBytesAsync(builtShimPath, cancellationToken).ConfigureAwait(false));
                    }

                    if (!string.IsNullOrWhiteSpace(initBinaryPath) && File.Exists(initBinaryPath))
                    {
                        var initBytes = await File.ReadAllBytesAsync(initBinaryPath, cancellationToken).ConfigureAwait(false);
                        ValidateInit(initBytes, targetArch);
                        initramfs.SetInitBinary(initBytes);
                    }

                    var closureAudit = ElfInspector.AuditNativeClosure(rootFs);
                    if (!closureAudit.IsValid)
                    {
                        foreach (var v in closureAudit.Violations)
                        {
                            ctx.Error.WriteLine($"ERROR: [elf-closure] {v}");
                        }
                        return 1;
                    }

                    if (withManagedOs)
                    {
                        var sdkRid = NativeAotCrossBuilder.GetLinuxMuslRid(targetArch);
                        if (!manifest.DotNetSdk.TryGetValue(sdkRid, out var sdkArtifact))
                        {
                            throw new InvalidDataException($".NET SDK artifact for '{sdkRid}' is not defined in '{lockPath}'.");
                        }

                        var sdkTarballPath = await cache.EnsureArtifactAsync(sdkArtifact.Url, sdkArtifact.Sha256, sdkArtifact.Sha512, cancellationToken).ConfigureAwait(false);
                        var repoRootForOs = Path.GetDirectoryName(Path.GetFullPath(lockPath)) ?? Directory.GetCurrentDirectory();
                        var stage2Dir = Path.Combine(outputDir, $"stage2-{sdkRid}");
                        var (sysDir, appDir) = await NativeAotCrossBuilder.PublishStage2SplitAsync(
                            repoRootForOs,
                            stage2Dir,
                            targetArch,
                            offline,
                            logger,
                            cancellationToken).ConfigureAwait(false);

                        var (genId, fwResult) = MelodyDevOrchestrator.PackManagedOsIntoInitramfs(
                            initramfs,
                            sdkTarballPath,
                            sdkArtifact.Version,
                            sdkRid,
                            sysDir,
                            appDir,
                            "os",
                            logger);
                        ctx.Out.WriteLine($"Packed prebuilt managed OS generation '{genId}' with shared framework '{fwResult.FrameworkName} {fwResult.FrameworkVersion}'.");
                    }

                    var initramfsFile = Path.Combine(outputDir, "initramfs.cpio.gz");
                    initramfs.WriteToFile(initramfsFile, new InitramfsBuildOptions { CompressGzip = true });
                    WriteKernelImage(Path.Combine(outputDir, "vmlinuz"), kernelImage);
                    if (!string.IsNullOrWhiteSpace(localNuGetDir))
                    {
                        var repoRoot = Path.GetDirectoryName(Path.GetFullPath(lockPath)) ?? Directory.GetCurrentDirectory();
                        var srcDir = Path.Combine(repoRoot, "src");
                        if (Directory.Exists(srcDir))
                        {
                            var guestOut = Path.Combine(outputDir, "melody-guest");
                            if (Directory.Exists(guestOut)) Directory.Delete(guestOut, recursive: true);
                            var packOptions = new GuestSourcePackOptions
                            {
                                SourceRootDirectory = srcDir,
                                OutputMelodyDirectory = guestOut,
                                RecordedVersion = recordedVersion,
                            };
                            packOptions.LocalPackageSourceDirectories.Add(localNuGetDir);
                            var guestManifest = GuestSourcePacker.Pack(packOptions);
                            ctx.Out.WriteLine($"Packed {guestManifest.SourceFiles.Count} guest source file(s) and {guestManifest.Packages.Count} .nupkg(s) into '{guestOut}'.");
                        }
                    }
                    if (efiLoaderPath is not null)
                        DiskImageBuilder.BuildToFile(Path.Combine(outputDir, $"melody-{arch}.img"), new DiskImageBuildOptions
                        {
                            Architecture = targetArch,
                            EfiLoaderBytes = File.ReadAllBytes(efiLoaderPath),
                            KernelBytes = kernelImage,
                            InitramfsBytes = File.ReadAllBytes(initramfsFile),
                        });
                    ctx.Out.WriteLine($"Built Melody image artifacts in '{outputDir}'.");
                    return 0;
                }
            },
            new Command("run", "Launch a Melody VM using a typed cross-platform QEMU profile")
            {
                new CommandUsage(),
                _,
                { "qemu=", "Explicit path to qemu-system binary {PATH}", v => qemuPath = v },
                { "kernel=", "Kernel image path for direct boot {PATH}", v => runKernelPath = v },
                { "initrd=", "Initramfs path for direct boot {PATH}", v => runInitramfsPath = v },
                { "os-image=", "Read-only EROFS OS rootfs image path (melody-os.erofs) {PATH}", v => runOsImagePath = v },
                { "disk=", "Raw GPT disk image path {PATH}", v => runDiskPath = v },
                { "firmware-code=", "UEFI firmware code image {PATH}", v => firmwareCodePath = v },
                { "firmware-vars=", "Private writable UEFI variables image {PATH}", v => firmwareVarsPath = v },
                { "qmp-port=", "Loopback QMP port {PORT}", (int v) => qmpPort = v },
                { "serial-port=", "Loopback serial port {PORT}", (int v) => serialPort = v },
                { "dev-port=", "Loopback development channel port {PORT}", (int v) => devPort = v },
                { "vm-dir=", "Private per-VM runtime state directory {DIR}", v => runVmDir = v },
                { "memory=", "Guest memory in MiB {MIB}", (int v) => runMemoryMiB = v },
                { "cpus=", "Guest vCPU count {COUNT}", (int v) => runCpus = v },
                { "accel=", "Accelerator: auto, whpx, hvf, kvm, tcg {ACCEL}", v => runAccel = v },
                { "gpu=", "QEMU GPU mode: sw, venus, or auto (default sw) {MODE}", v => gpuModeStr = v },
                { "headless=", "Headless display mode (true/false)", (bool v) => runHeadless = v },
                { "dry-run", "Print resolved QEMU command and endpoints without launching", v => runDryRun = v is not null },
                new HelpOption(),
                async (ctx, _) =>
                {
                    var targetArch = ParseTargetArchitecture(arch);
                    if (runKernelPath is null && (runDiskPath is null || firmwareCodePath is null))
                        throw new ArgumentException("Supply --kernel for direct boot, or --disk and --firmware-code for UEFI boot.");
                    var vmStateDir = runVmDir ?? Path.Combine(Path.GetTempPath(), "melody-vm", Guid.NewGuid().ToString("N")[..8]);
                    var accel = ParseAccelerator(runAccel);
                    var gpuMode = ParseGpuMode(gpuModeStr);
                    var resolvedQemuForProbe = qemuPath ?? QemuProfileBuilder.FindQemuExecutable(targetArch);
                    bool venusAvail = gpuMode == QemuGpuMode.Auto && resolvedQemuForProbe is not null &&
                        QemuProfileBuilder.ProbeVenusHostSupport(resolvedQemuForProbe).IsSupported;

                    var plan = QemuProfileBuilder.Build(new QemuProfileOptions
                    {
                        TargetArchitecture = targetArch,
                        Accelerator = accel,
                        HostAccelerationAvailable = QemuProfileBuilder.DetectHostAccelerationAvailable(),
                        GpuMode = gpuMode,
                        VenusHostAvailable = venusAvail,
                        QemuExecutablePath = qemuPath,
                        KernelPath = runKernelPath,
                        InitramfsPath = runInitramfsPath,
                        OsImagePath = runOsImagePath,
                        DiskImagePath = runDiskPath,
                        FirmwareCodePath = firmwareCodePath,
                        FirmwareVarsPath = firmwareVarsPath,
                        QmpPort = qmpPort,
                        SerialPort = serialPort,
                        DevChannelPort = devPort,
                        UseQmpMonitorObject = QemuProfileBuilder.ProbeQmpMonitorObjectSupport(resolvedQemuForProbe),
                        VmStateDirectory = vmStateDir,
                        MemoryMiB = runMemoryMiB,
                        CpuCount = runCpus,
                        Headless = runHeadless,
                        Offline = true,
                    });

                    ctx.Out.WriteLine($"QEMU executable: {plan.ExecutablePath}");
                    ctx.Out.WriteLine($"Accelerator:     {plan.ResolvedAccelerator}");
                    ctx.Out.WriteLine($"GPU mode:        {plan.ResolvedGpuMode}");
                    ctx.Out.WriteLine($"QMP endpoint:    {plan.QmpEndpoint}");
                    ctx.Out.WriteLine($"Serial endpoint: {plan.SerialEndpoint}");
                    if (plan.DevChannelEndpoint is not null)
                    {
                        ctx.Out.WriteLine($"Dev channel:     {plan.DevChannelEndpoint}");
                    }

                    if (runDryRun)
                    {
                        ctx.Out.WriteLine($"Arguments:       {string.Join(' ', plan.Arguments)}");
                        return 0;
                    }

                    await using var runner = new QemuRunner(plan);
                    runner.Start(
                        onStandardOutput: line => ctx.Out.WriteLine(line),
                        onStandardError: line => ctx.Error.WriteLine(line));

                    return await runner.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
            },
        };

        return app;
    }

    private static TargetArchitecture ParseTargetArchitecture(string arch) => arch.ToLowerInvariant() switch
    {
        "x86_64" or "x64" => TargetArchitecture.X64,
        "aarch64" or "arm64" => TargetArchitecture.Arm64,
        _ => throw new ArgumentException($"Unsupported target architecture '{arch}'. Expected x86_64 or aarch64."),
    };

    private static QemuAccelerator ParseAccelerator(string value) => value.ToLowerInvariant() switch
    {
        "auto" => QemuAccelerator.Auto,
        "whpx" => QemuAccelerator.Whpx,
        "hvf" => QemuAccelerator.Hvf,
        "kvm" => QemuAccelerator.Kvm,
        "tcg" => QemuAccelerator.Tcg,
        _ => throw new ArgumentException($"Unknown accelerator '{value}'. Expected auto, whpx, hvf, kvm, or tcg."),
    };

    private static QemuGpuMode ParseGpuMode(string value) => value.ToLowerInvariant() switch
    {
        "sw" or "software" => QemuGpuMode.Software,
        "venus" or "hw" or "gl" => QemuGpuMode.Venus,
        "auto" => QemuGpuMode.Auto,
        _ => throw new ArgumentException($"Unknown GPU mode '{value}'. Expected sw, venus, or auto."),
    };

    private static void RequireFile(string? path, string option)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"{option} is required.");
        if (!File.Exists(path)) throw new FileNotFoundException($"{option} file not found: '{path}'.", path);
    }

    private static void ValidateInit(byte[] bytes, TargetArchitecture target)
    {
        var elf = ElfInspector.Inspect(bytes);
        var expected = target == TargetArchitecture.X64 ? ElfMachine.X86_64 : ElfMachine.AArch64;
        if (elf.Machine != expected || !elf.IsLittleEndian || elf.FileType is not (ElfType.Executable or ElfType.SharedObject))
            throw new InvalidDataException("/init must be a little-endian executable ELF for the selected architecture.");
    }

    private static void WriteKernelImage(string path, byte[] bytes)
    {
        var temporary = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static byte[] ReadGuestFile(UnixInMemoryFileSystem fs, string path)
    {
        if (!fs.TryGetEntry(path, out var entry) || entry is not UnixFile file)
            throw new InvalidDataException($"Missing regular guest file '{path}'.");
        if (file.Content.Data is byte[] rawBytes)
            return rawBytes;
        using var bytes = new MemoryStream();
        file.Content.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static string FindDefaultLockPath()
    {
        var current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current))
        {
            var candidate = Path.Combine(current, "substrate.lock.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent == current)
            {
                break;
            }

            current = parent;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "substrate.lock.json");
    }

    private static async Task<string?> EnsureCachedZigAsync(
        string? explicitZigPath,
        string lockPath,
        string cacheDir,
        string toolsDir,
        bool offline,
        Logger logger,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitZigPath))
        {
            return NativeShimBuilder.FindZigExecutable(explicitZigPath, null);
        }

        var hostRid = NativeShimBuilder.GetCurrentHostRid();
        if (File.Exists(lockPath))
        {
            var manifest = SubstrateLockManager.Load(lockPath);
            if (manifest.ZigToolchain.TryGetValue(hostRid, out var zig))
            {
                var extractRoot = Path.Combine(toolsDir, $"zig-{zig.Version}-{hostRid}");
                var readyMarker = Path.Combine(extractRoot, ".extracted");
                if (File.Exists(readyMarker))
                {
                    var cached = NativeShimBuilder.FindZigExecutable(null, extractRoot);
                    if (cached is not null)
                    {
                        return cached;
                    }
                }

                using var http = new HttpClient();
                var cache = new ArtifactCache(cacheDir, offline, http);
                var archivePath = await cache.EnsureArtifactAsync(zig.Url, zig.Sha256, zig.Sha512, cancellationToken).ConfigureAwait(false);
                var isZip = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                var isTarXz = archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase);
                if (isZip || isTarXz)
                {
                    logger.Info($"Extracting cached Zig {zig.Version} ({hostRid}) into '{extractRoot}'...");
                    var stagingDir = extractRoot + ".tmp." + Guid.NewGuid().ToString("N");
                    Directory.CreateDirectory(stagingDir);
                    try
                    {
                        var fullStaging = Path.GetFullPath(stagingDir);
                        if (isZip)
                        {
                            using var archive = ZipFile.OpenRead(archivePath);
                            foreach (var entry in archive.Entries)
                            {
                                if (string.IsNullOrEmpty(entry.Name))
                                {
                                    continue;
                                }

                                var destPath = Path.GetFullPath(Path.Combine(fullStaging, entry.FullName));
                                if (!destPath.StartsWith(fullStaging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new InvalidDataException($"Zig archive entry escapes staging directory: '{entry.FullName}'.");
                                }

                                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                                entry.ExtractToFile(destPath, overwrite: true);
                            }
                        }
                        else
                        {
                            await ExtractTarXzAsync(archivePath, fullStaging, cancellationToken).ConfigureAwait(false);
                        }

                        await File.WriteAllTextAsync(Path.Combine(fullStaging, ".extracted"), zig.Sha256, cancellationToken).ConfigureAwait(false);
                        if (Directory.Exists(extractRoot))
                        {
                            Directory.Delete(extractRoot, recursive: true);
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(extractRoot)!);
                        Directory.Move(fullStaging, extractRoot);
                    }
                    finally
                    {
                        if (Directory.Exists(stagingDir))
                        {
                            Directory.Delete(stagingDir, recursive: true);
                        }
                    }

                    return NativeShimBuilder.FindZigExecutable(null, extractRoot);
                }
            }
        }

        return NativeShimBuilder.FindZigExecutable(null, toolsDir);
    }

    private static async Task ExtractTarXzAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        var attempts = new (string FileName, string[] Args)[]
        {
            ("tar", ["-xJf", archivePath, "-C", destinationDir]),
            ("tar", ["-I", "unxz", "-xf", archivePath, "-C", destinationDir]),
            ("busybox", ["tar", "-xJf", archivePath, "-C", destinationDir]),
        };

        string? lastError = null;
        foreach (var (fileName, args) in attempts)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (var arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is null)
                {
                    continue;
                }

                var stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (proc.ExitCode == 0)
                {
                    return;
                }

                lastError = stderr.Trim();
            }
            catch (Win32Exception ex)
            {
                lastError = ex.Message;
            }
        }

        throw new InvalidOperationException($"Failed to extract '{archivePath}' (install 'xz'/'xz-utils' if missing): {lastError}");
    }
}
