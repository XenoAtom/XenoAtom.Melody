// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Live Linux PID 1 implementation of <see cref="IBootstrapPlatform"/> backed by <see cref="EarlySystemInit"/>,
/// <see cref="ModuleLoader"/>, <see cref="IsolatedBuildWorker"/>, <see cref="ComponentSupervisor"/>,
/// and direct <see cref="LinuxSyscall"/> child reaping and shutdown calls.
/// </summary>
public sealed class LinuxBootstrapPlatform : IBootstrapPlatform
{
    private const int PAll = 0;
    private const string OsMountPoint = "/mnt/os";
    private const string OsDeviceSerial = "melody-os";
    private const uint ErofsMagic = 0xE0F5E1E2u;

    private readonly GenerationStore _generationStore;
    private readonly BuildWorkerOptions _buildOptions;
    private readonly CgroupManager _cgroupManager;
    private readonly ComponentSupervisor _supervisor;
    private readonly BoundedRingLogger _logger;
    private readonly DeviceManager _deviceManager;
    private CrashReporter? _crashReporter;
    private string? _osImageDevice;
    private bool OsImageMounted => _osImageDevice is not null;

    /// <summary>
    /// Initializes a new <see cref="LinuxBootstrapPlatform"/>.
    /// </summary>
    public LinuxBootstrapPlatform(
        GenerationStore generationStore,
        BuildWorkerOptions buildOptions,
        BoundedRingLogger logger,
        CgroupManager? cgroupManager = null,
        ModuleLoader? moduleLoader = null,
        DeviceManager? deviceManager = null)
    {
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(buildOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _generationStore = generationStore;
        _buildOptions = buildOptions;
        _logger = logger;
        _cgroupManager = cgroupManager ?? new CgroupManager();
        _supervisor = new ComponentSupervisor(_cgroupManager);
        _deviceManager = deviceManager ?? new DeviceManager(moduleLoader: moduleLoader, logger: logger);
    }

    /// <inheritdoc />
    public EarlySystemInitReport InitializeEarlySystem(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        EarlySystemInitReport report = EarlySystemInit.Initialize(bringUpLoopback: true);
        StartCrashReporter(config);
        return report;
    }

    private void StartCrashReporter(BootConfig config)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        var reporter = new CrashReporter(_logger, config.CrashDumpsEnabled);
        try
        {
            reporter.Start();
            _crashReporter = reporter;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LinuxException)
        {
            // The system runs without crash reports rather than not at all.
            reporter.Dispose();
            _logger.Error("crash", $"Crash reports are unavailable: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public string DescribeCrashes() => _crashReporter?.Describe() ?? "Crash reports are unavailable.";

    /// <inheritdoc />
    public DeviceManagerReport InitializeDeviceManager(string moduleListPath) =>
        _deviceManager.InitializeAndColdplug(modulesRootDirectory: null, bootModulesListPath: moduleListPath);

    /// <inheritdoc />
    public int PollHotplugEvents() => _deviceManager.PollHotplugEvents();

    /// <inheritdoc />
    public bool MountOsImage(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return true;
        }

        string? requested = config.OsImageDevice;
        if (string.IsNullOrWhiteSpace(requested))
        {
            // Single-initramfs legacy image already ships /usr/dotnet/dotnet directly in initramfs.
            if (File.Exists(_buildOptions.DotnetExecutable))
            {
                return true;
            }

            requested = "auto";
        }

        string? osDev = ResolveOsImageDevice(requested);
        if (osDev is null)
        {
            if (File.Exists(_buildOptions.DotnetExecutable))
            {
                return true;
            }

            _logger.Error("bootstrap", $"Read-only EROFS OS image device '{requested}' not found.");
            return false;
        }

        ModuleLoadReport fsReport = _deviceManager.EnsureFileSystemModuleLoaded("erofs");
        foreach (ModuleLoadItemResult item in fsReport.Items)
        {
            if (!item.Loaded)
            {
                _logger.Warn("bootstrap", $"Failed to load EROFS module '{item.ModulePath}': {item.Error}");
            }
        }

        MountStepResult osMount = EarlySystemInit.MountBlockDevice(
            osDev,
            OsMountPoint,
            fsType: "erofs",
            attrFlags: MountAttrFlags.ReadOnly | MountAttrFlags.NoSuid | MountAttrFlags.NoDev);
        if (!osMount.Succeeded)
        {
            _logger.Error("bootstrap", $"Failed to mount EROFS OS image '{osDev}' on {OsMountPoint}: {osMount.Error}");
            return false;
        }

        string osUsr = Path.Combine(OsMountPoint, "usr");
        if (Directory.Exists(osUsr))
        {
            MountStepResult usrBind = EarlySystemInit.BindMount(osUsr, "/usr", readOnly: true);
            if (!usrBind.Succeeded)
            {
                _logger.Error("bootstrap", $"Failed to bind-mount '{osUsr}' onto /usr: {usrBind.Error}");
                return false;
            }
        }

        string osFirmware = Path.Combine(OsMountPoint, "lib", "firmware");
        if (Directory.Exists(osFirmware))
        {
            MountStepResult fwBind = EarlySystemInit.BindMount(osFirmware, "/lib/firmware", readOnly: true);
            if (!fwBind.Succeeded)
            {
                _logger.Warn("bootstrap", $"Failed to bind-mount '{osFirmware}' onto /lib/firmware: {fwBind.Error}");
            }
            else
            {
                _logger.Info("bootstrap", "Mounted read-only firmware store onto /lib/firmware.");
            }
        }

        // Bind-mount any OS-hosted kernel module tree (for example bare-metal drm-hw GPU drivers
        // deferred until /lib/firmware is live) and run a post-firmware coldplug wave so amdgpu/i915/xe/nouveau
        // probe with full microcode available.
        string osModules = Path.Combine(OsMountPoint, "lib", "modules");
        if (Directory.Exists(osModules))
        {
            MountStepResult modBind = EarlySystemInit.BindMount(osModules, "/lib/modules", readOnly: true);
            if (!modBind.Succeeded)
            {
                _logger.Warn("bootstrap", $"Failed to bind-mount '{osModules}' onto /lib/modules: {modBind.Error}");
            }
            else
            {
                DeviceManagerReport postReport = _deviceManager.ReloadModulesAndColdplug();
                _logger.Info(
                    "bootstrap",
                    $"Post-firmware coldplug ready: waves={postReport.ColdplugWaves} modules_loaded={postReport.ModulesLoaded} modules_failed={postReport.ModulesFailed} dev_nodes={postReport.NodesConfigured}");
                foreach (string warning in postReport.Warnings)
                {
                    _logger.Warn("devices", warning);
                }
            }
        }

        _osImageDevice = osDev;
        _logger.Info("bootstrap", $"Mounted read-only EROFS OS image '{osDev}' on {OsMountPoint} (/usr demand-paged).");

        // On stateless boots (no persistent disk), stage the tiny /mnt/os/melody/ metadata (< 1 MiB)
        // onto writable tmpfs /melody so GenerationStore can confirm boot-record.json cleanly.
        if (string.IsNullOrWhiteSpace(config.InstallTarget) && string.IsNullOrWhiteSpace(config.RootDevice))
        {
            StageStatelessFiles();
        }

        return true;
    }

    private void StageStatelessFiles()
    {
        string osMelody = Path.Combine(OsMountPoint, "melody");
        if (OsImageMounted && Directory.Exists(osMelody))
        {
            CopyDirectorySimple(osMelody, "/melody");
        }
    }

    private string? ResolveOsImageDevice(string requested)
    {
        if (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            // Allow up to 10s for slower bare-metal USB 2.0/3.0 storage enumeration (xhci -> usb-storage -> sd_mod).
            // Fast virtio-blk and NVMe drives match on the first poll with zero added latency.
            long deadline = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < deadline)
            {
                _ = _deviceManager.PollHotplugEvents();
                var disks = BlockDeviceDiscovery.EnumerateDisks();
                string? match = SelectOsImageDevice(disks, RuntimeInformation.ProcessArchitecture == Architecture.Arm64);
                if (match is not null) return match;

                Thread.Sleep(25);
            }

            return null;
        }

        return WaitForBlockDeviceNode(requested, 3000) ? requested : null;
    }

    internal static string? SelectOsImageDevice(IReadOnlyList<BlockDeviceInfo> disks, bool arm64)
    {
        // Direct boot explicitly tags its read-only raw OS drive. Otherwise require a unique
        // architecture-compatible GPT candidate, even if a second partition node is still pending.
        var tagged = disks.Where(static d => d.IsReadOnly &&
            string.Equals(d.Serial, OsDeviceSerial, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (tagged.Length != 0)
        {
            return tagged.Length == 1 && HasErofsSuperblock(tagged[0].DevicePath) ? tagged[0].DevicePath : null;
        }

        Guid rootType = arm64 ? GptDiskFormatter.LinuxRootArm64TypeGuid : GptDiskFormatter.LinuxRootX64TypeGuid;
        string? candidate = null;
        foreach (var disk in disks)
        {
            if (!disk.Inspection.HasStandaloneMelodyOsLayout || disk.Inspection.MelodyOsPartition is not { } os ||
                (os.TypeGuid != rootType && os.TypeGuid != GptDiskFormatter.LinuxFilesystemDataTypeGuid)) continue;
            if (candidate is not null) return null;
            candidate = BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, os.PartitionNumber);
        }

        if (candidate is not null) return HasErofsSuperblock(candidate) ? candidate : null;

        var raw = disks.Where(static d => d.IsReadOnly && HasErofsSuperblock(d.DevicePath)).Take(2).ToArray();
        return raw.Length == 1 ? raw[0].DevicePath : null;
    }

    private static bool HasErofsSuperblock(string devicePath)
    {
        try
        {
            if (!File.Exists(devicePath))
            {
                return false;
            }

            // Do not check fs.Length: on Linux block devices (/dev/vda2), fstat().st_size is 0.
            Span<byte> buf = stackalloc byte[4];
            using var fs = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(1024, SeekOrigin.Begin);
            fs.ReadExactly(buf);

            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf) == ErofsMagic;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool MountPersistentStorage(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!string.IsNullOrWhiteSpace(config.InstallTarget))
        {
            return MountOrInstallTargetDisk(config);
        }

        if (string.IsNullOrWhiteSpace(config.RootDevice))
        {
            return true;
        }

        return MountExistingPersistentPartition(config.RootDevice);
    }

    /// <inheritdoc />
    public string DescribeBlockDevices() =>
        BlockDeviceDiscovery.FormatDiskTable(BlockDeviceDiscovery.EnumerateDisks());

    /// <inheritdoc />
    public async Task<(bool Succeeded, string Message)> InstallToDiskAsync(
        string targetDiskPath,
        bool allowOverwrite,
        CancellationToken cancellationToken)
    {
        if (SelectInstallDisk(BlockDeviceDiscovery.EnumerateDisks(), targetDiskPath, _osImageDevice) is not { } disk ||
            disk.DevicePath != targetDiskPath || disk.Inspection.HasStandaloneMelodyOsLayout ||
            (_osImageDevice is not null && disk.Partitions.Contains(_osImageDevice)))
        {
            return (false, $"Refusing whole-disk install on '{targetDiskPath}': select a writable whole disk other than the boot disk.");
        }

        MelodyInstallResult result = await CreateInstaller().InstallAsync(new MelodyInstallOptions
        {
            TargetDiskPath = targetDiskPath,
            AllowOverwriteExisting = allowOverwrite,
            MountPoint = "/melody",
            StageSourceDirectory = StageSourceDirectory,
        }, cancellationToken).ConfigureAwait(false);

        return (result.Succeeded, result.Message);
    }

    private MelodyInstaller CreateInstaller() => new(
        new LinuxInstallerCommandRunner(),
        new LinuxInstallerStoragePlatform(
            fs => _ = _deviceManager.EnsureFileSystemModuleLoaded(fs),
            () => _deviceManager.PollHotplugEvents()),
        _logger);

    private string StageSourceDirectory => OsImageMounted && Directory.Exists(Path.Combine(OsMountPoint, "melody"))
        ? Path.Combine(OsMountPoint, "melody")
        : "/melody";

    private bool MountOrInstallTargetDisk(BootConfig config)
    {
        var selected = ResolveInstallTargetDisk(config.InstallTarget!);
        if (selected is null)
        {
            _logger.Error("installer", $"No unique writable whole disk for '{config.InstallTarget}'. Check 'disks' in recovery.");
            return false;
        }

        string targetDisk = selected.DevicePath;
        var inspection = selected.Inspection;
        // Never translate 'auto' into permission to erase a disk, or force into a whole-disk
        // reinstall of the standalone boot medium. A failed ext4 mount is never a format request.
        bool force = config.InstallForce && !inspection.HasStandaloneMelodyOsLayout &&
                     !string.Equals(config.InstallTarget, "auto", StringComparison.OrdinalIgnoreCase);
        GptPartitionRecord? dataRecord = inspection.MelodyDataPartition;
        if (inspection.HasMelodyLayout && dataRecord is not null && !force)
        {
            string dataPart = BlockDeviceDiscovery.GetPartitionDevicePath(targetDisk, dataRecord.PartitionNumber);
            if (!WaitForBlockDeviceNode(dataPart, 3000))
            {
                _logger.Error("installer", $"Detected MelodyData partition '{dataPart}' on '{targetDisk}', but its device node did not appear.");
                return false;
            }

            if (MelodyInstaller.HasExt4Superblock(dataPart))
            {
                _logger.Info("installer", $"Detected existing Melody GPT installation on '{targetDisk}'; mounting persistent '{dataPart}' on /melody.");
                return MountExistingPersistentPartition(dataPart);
            }

            _logger.Info("installer", $"Checking MelodyData partition '{dataPart}' before first-boot formatting...");
            MelodyInstallResult result = CreateInstaller().FormatExistingDataPartitionAsync(
                targetDisk, dataPart, mountPoint: "/melody", stageSourceDirectory: StageSourceDirectory).GetAwaiter().GetResult();
            if (!result.Succeeded) _logger.Error("installer", result.Message);
            return result.Succeeded;
        }

        if (inspection.HasStandaloneMelodyOsLayout)
        {
            StageStatelessFiles();
            _logger.Info("installer", $"Standalone Melody UEFI disk '{targetDisk}' has no MelodyData partition; continuing in stateless tmpfs mode.");
            return true;
        }

        if (inspection.Kind != DiskPartitionTableKind.Blank && !force)
        {
            _logger.Error("installer", $"Target disk '{targetDisk}' is not blank ({inspection.Kind}); refusing automatic format. An overwrite requires an explicit disk and melody.install_force=1.");
            return false;
        }

        _logger.Info("installer", $"Running Melody Installer on '{targetDisk}' (blank={inspection.Kind == DiskPartitionTableKind.Blank}, force={force})...");
        var (ok, message) = InstallToDiskAsync(targetDisk, force, CancellationToken.None).GetAwaiter().GetResult();
        if (!ok)
        {
            _logger.Error("installer", message);
        }

        return ok;
    }

    private bool WaitForBlockDeviceNode(string devicePath, int timeoutMs)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || File.Exists(devicePath))
        {
            return File.Exists(devicePath);
        }

        long deadline = Environment.TickCount64 + timeoutMs;
        while (!File.Exists(devicePath) && Environment.TickCount64 < deadline)
        {
            _ = _deviceManager.PollHotplugEvents();
            Thread.Sleep(25);
        }

        return File.Exists(devicePath);
    }

    private BlockDeviceInfo? ResolveInstallTargetDisk(string requested)
    {
        long deadline = Environment.TickCount64 + 3000;
        do
        {
            _ = _deviceManager.PollHotplugEvents();
            var disk = SelectInstallDisk(BlockDeviceDiscovery.EnumerateDisks(), requested, _osImageDevice);
            if (disk is not null && File.Exists(disk.DevicePath)) return disk;
            Thread.Sleep(50);
        }
        while (Environment.TickCount64 < deadline);
        return null;
    }

    internal static BlockDeviceInfo? SelectInstallDisk(
        IReadOnlyList<BlockDeviceInfo> disks, string requested, string? osDevice)
    {
        if (!string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return disks.FirstOrDefault(d => !d.IsReadOnly && d.DevicePath == requested && d.DevicePath != osDevice);
        }

        if (osDevice is not null && !disks.Any(d => d.DevicePath == osDevice))
        {
            // The mounted OS is a partition, not a raw drive. If its parent vanished, is
            // read-only or failed GPT inspection, never fall back to another writable disk.
            return disks.FirstOrDefault(d => !d.IsReadOnly && d.Inspection.HasStandaloneMelodyOsLayout &&
                d.Inspection.MelodyOsPartition is { } os &&
                BlockDeviceDiscovery.GetPartitionDevicePath(d.DevicePath, os.PartitionNumber) == osDevice);
        }

        BlockDeviceInfo? target = null;
        foreach (var disk in disks)
        {
            if (disk.IsReadOnly || disk.DevicePath == osDevice) continue;
            if (target is not null) return null;
            target = disk;
        }

        return target;
    }

    private bool MountExt4Partition(string devicePath)
    {
        // Autoload the ext4 filesystem module and its softdeps (e.g. crc32c) via modules.alias + modules.softdep.
        ModuleLoadReport fsReport = _deviceManager.EnsureFileSystemModuleLoaded("ext4");
        foreach (ModuleLoadItemResult item in fsReport.Items)
        {
            if (!item.Loaded)
            {
                _logger.Warn("bootstrap", $"Failed to load filesystem module '{item.ModulePath}': {item.Error}");
            }
        }

        if (!WaitForBlockDeviceNode(devicePath, 3000))
        {
            _logger.Error("bootstrap", $"Timed out waiting for persistent device '{devicePath}'.");
            return false;
        }

        MountStepResult res = EarlySystemInit.MountBlockDevice(devicePath, "/melody", fsType: "ext4");
        if (!res.Succeeded)
        {
            _logger.Error("bootstrap", $"Failed to mount persistent storage '{devicePath}' on /melody: {res.Error}");
            return false;
        }

        SyncSharedFrameworksWithReadOnlyOverlay();
        return true;
    }

    private void SyncSharedFrameworksWithReadOnlyOverlay()
    {
        if (!OsImageMounted)
        {
            _ = MelodyInstaller.SyncPersistentSharedFrameworks();
            return;
        }

        string erofsFwRoot = Path.Combine(OsMountPoint, "usr", "dotnet", "shared", MelodySharedFrameworkInfo.DefaultFrameworkName);
        string runtimeFwRoot = Path.Combine(MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot, MelodySharedFrameworkInfo.DefaultFrameworkName);
        string persistentFwRoot = Path.Combine(MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, MelodySharedFrameworkInfo.DefaultFrameworkName);

        // 1. Copy any new booted framework version from read-only EROFS into writable /melody/shared/XenoAtom.Melody.App/.
        if (Directory.Exists(erofsFwRoot))
        {
            Directory.CreateDirectory(persistentFwRoot);
            foreach (string verDir in Directory.EnumerateDirectories(erofsFwRoot))
            {
                string? verName = Path.GetFileName(verDir);
                if (string.IsNullOrEmpty(verName))
                {
                    continue;
                }
                string persistentVer = Path.Combine(persistentFwRoot, verName);
                if (!Directory.Exists(persistentVer))
                {
                    string tempCopy = persistentVer + ".tmp." + Guid.NewGuid().ToString("N")[..8];
                    try
                    {
                        CopyDirectorySimple(verDir, tempCopy);
                        Directory.Move(tempCopy, persistentVer);
                    }
                    catch
                    {
                        if (Directory.Exists(tempCopy))
                        {
                            try { Directory.Delete(tempCopy, recursive: true); } catch { }
                        }

                        throw;
                    }
                }
            }
        }

        // 2. If /melody/shared holds additional prior framework versions not present in read-only EROFS /usr,
        //    mount a tiny tmpfs over /usr/dotnet/shared/XenoAtom.Melody.App containing symlinks to ALL versions
        //    so rolled-back generations resolve their exact original immutable framework closure!
        if (Directory.Exists(persistentFwRoot))
        {
            var extraVersions = Directory.EnumerateDirectories(persistentFwRoot)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n) && !n.Contains(".tmp.", StringComparison.Ordinal) &&
                            !Directory.Exists(Path.Combine(erofsFwRoot, n!)))
                .Select(static n => n!)
                .ToList();

            if (extraVersions.Count > 0)
            {
                MountStepResult tmpfsOverlay = EarlySystemInit.MountVirtualFs(
                    runtimeFwRoot,
                    "tmpfs",
                    MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec,
                    sizeOption: "size=1m");
                if (tmpfsOverlay.Succeeded)
                {
                    if (Directory.Exists(erofsFwRoot))
                    {
                        foreach (string verDir in Directory.EnumerateDirectories(erofsFwRoot))
                        {
                            string verName = Path.GetFileName(verDir);
                            Directory.CreateSymbolicLink(Path.Combine(runtimeFwRoot, verName), verDir);
                        }
                    }

                    foreach (string verName in extraVersions)
                    {
                        Directory.CreateSymbolicLink(
                            Path.Combine(runtimeFwRoot, verName!),
                            Path.Combine(persistentFwRoot, verName!));
                    }
                }
                else
                {
                    _logger.Warn("bootstrap", $"Failed to mount rollback framework overlay on '{runtimeFwRoot}': {tmpfsOverlay.Error}");
                }
            }
        }
    }

    private bool MountExistingPersistentPartition(string devicePath)
    {
        // Preserve any prebuilt generation staged in the booted image (/mnt/os/melody/bin or initramfs /melody/bin)
        // before mounting /melody over it, so booting a newer OS image against an existing persistent disk activates
        // it safely as a pending generation while preserving the previous confirmed generation for rollback.
        string? stagedInitramfsBin = null;
        string? stagedInitramfsGenId = null;
        try
        {
            string bootBinSource = OsImageMounted && Directory.Exists(Path.Combine(OsMountPoint, "melody", "bin"))
                ? Path.Combine(OsMountPoint, "melody", "bin")
                : "/melody/bin";

            if (Directory.Exists(bootBinSource))
            {
                var bootStore = new GenerationStore(bootBinSource);
                BootRecord bootRecord = bootStore.LoadBootRecord(out bool corrupted);
                if (!corrupted && !string.IsNullOrWhiteSpace(bootRecord.ConfirmedGenerationId))
                {
                    string srcGenDir = bootStore.GetGenerationDirectory(bootRecord.ConfirmedGenerationId);
                    if (Directory.Exists(srcGenDir))
                    {
                        stagedInitramfsGenId = bootRecord.ConfirmedGenerationId;
                        if (OsImageMounted)
                        {
                            // EROFS stays mounted at /mnt/os across the /melody mount — no temp copy needed!
                            stagedInitramfsBin = srcGenDir;
                        }
                        else
                        {
                            stagedInitramfsBin = Path.Combine("/run", "melody-upgrade-stage-" + Guid.NewGuid().ToString("N")[..8]);
                            CopyDirectorySimple(srcGenDir, stagedInitramfsBin);
                        }
                    }
                }
            }

            if (!MountExt4Partition(devicePath))
            {
                return false;
            }

            if (stagedInitramfsGenId is not null && stagedInitramfsBin is not null)
            {
                StageBootImageUpgradeIfNewer(
                    _generationStore,
                    stagedInitramfsGenId,
                    stagedInitramfsBin,
                    _logger);
            }

            // Ensure any newly bundled OS apps from /mnt/os/melody/apps/ exist on persistent /melody/apps/.
            string osAppsDir = Path.Combine(OsMountPoint, "melody", "apps");
            if (OsImageMounted && Directory.Exists(osAppsDir))
            {
                Directory.CreateDirectory(MelodySharedFrameworkInfo.DefaultAppsDirectory);
                foreach (string appSrc in Directory.EnumerateDirectories(osAppsDir))
                {
                    string appDest = Path.Combine(MelodySharedFrameworkInfo.DefaultAppsDirectory, Path.GetFileName(appSrc));
                    if (!Directory.Exists(appDest))
                    {
                        CopyDirectorySimple(appSrc, appDest);
                    }
                }
            }

            return true;
        }
        finally
        {
            if (!OsImageMounted && stagedInitramfsBin is not null && Directory.Exists(stagedInitramfsBin))
            {
                try { Directory.Delete(stagedInitramfsBin, recursive: true); } catch { }
            }
        }
    }

    internal static bool StageBootImageUpgradeIfNewer(
        GenerationStore persistentStore,
        string bootGenerationId,
        string stagedBootGenerationDirectory,
        BoundedRingLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(persistentStore);
        if (string.IsNullOrWhiteSpace(bootGenerationId) || !Directory.Exists(stagedBootGenerationDirectory))
        {
            return false;
        }

        BootRecord persistentRecord = persistentStore.LoadBootRecord(out _);
        if (string.Equals(persistentRecord.ConfirmedGenerationId, bootGenerationId, StringComparison.Ordinal) ||
            string.Equals(persistentRecord.PendingGenerationId, bootGenerationId, StringComparison.Ordinal))
        {
            return false;
        }

        string targetGenDir = persistentStore.GetGenerationDirectory(bootGenerationId);
        if (Directory.Exists(targetGenDir))
        {
            // This generation was already staged on disk previously (e.g. rolled back or superseded);
            // do not re-arm it as pending on reboot.
            return false;
        }

        string tempDest = targetGenDir + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            CopyDirectorySimple(stagedBootGenerationDirectory, tempDest);
            Directory.Move(tempDest, targetGenDir);
        }
        catch
        {
            if (Directory.Exists(tempDest))
            {
                try { Directory.Delete(tempDest, recursive: true); } catch { }
            }

            throw;
        }

        persistentStore.RecordPendingGeneration(bootGenerationId);
        logger?.Info("bootstrap", $"Staged upgraded prebuilt generation '{bootGenerationId}' as pending (rollback preserved: '{persistentRecord.ConfirmedGenerationId ?? "none"}').");
        return true;
    }

    private static void CopyDirectorySimple(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectorySimple(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }

        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
    }

    /// <inheritdoc />
    public string? ComputeSourceIdentity(BootConfig config)
    {
        if (!Directory.Exists(_buildOptions.SourceDirectory))
        {
            return null;
        }

        var inputs = new SourceIdentityInputs
        {
            SourceRoot = _buildOptions.SourceDirectory,
            SdkVersion = GetInstalledSdkIdentity(_buildOptions.DotnetRoot),
            TargetRid = LinuxRuntimeInfo.CurrentArchitecture == LinuxArchitecture.Arm64 ? "linux-musl-arm64" : "linux-musl-x64",
            BuildOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Configuration"] = _buildOptions.Configuration,
                ["Project"] = _buildOptions.ProjectRelativePath,
            },
        };

        return GenerationStore.ComputeSourceIdentity(inputs);
    }

    // The bootstrap runtime version is not the SDK version used by dotnet build.
    // Include all installed SDK version directories; global.json is already part
    // of the source tree identity and controls selection between those versions.
    internal static string GetInstalledSdkIdentity(string dotnetRoot)
    {
        string sdkRoot = Path.Combine(dotnetRoot, "sdk");
        if (!Directory.Exists(sdkRoot)) throw new DirectoryNotFoundException("The build SDK directory is missing.");
        string[] versions = Directory.EnumerateDirectories(sdkRoot).Select(Path.GetFileName)
            .Where(static name => name is not null).Order(StringComparer.Ordinal).Select(static name => name!).ToArray();
        if (versions.Length == 0) throw new InvalidDataException("No build SDK is installed.");
        return string.Join(';', versions);
    }

    /// <inheritdoc />
    public Task<BuildWorkerResult> RunBuildAsync(string generationId, CancellationToken cancellationToken)
    {
        var worker = new IsolatedBuildWorker(_buildOptions, _generationStore);
        return worker.BuildAndInstallAsync(generationId, targetProjectOverride: null, cancellationToken);
    }

    /// <inheritdoc />
    public ISystemProcessHandle LaunchSystem(string generationId, string generationDirectory, BootConfig config)
    {
        string entryDll = Path.Combine(generationDirectory, "XenoAtom.Melody.System.dll");
        var grant = new CapabilityGrant(
            componentId: "melody.system",
            generationId: generationId,
            entry: "XenoAtom.Melody.System.dll",
            profile: IsolationProfile.System,
            network: NetworkIsolationMode.LoopbackOnly,
            quota: ResourceQuota.DefaultSystem,
            requireLandlockV6: false,
            directories: new Dictionary<string, ResolvedDirectoryGrant>(StringComparer.Ordinal),
            devices: new Dictionary<string, ResolvedDeviceGrant>(StringComparer.Ordinal),
            services: new HashSet<string>(StringComparer.Ordinal));

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_ROOT"] = _buildOptions.DotnetRoot,
            ["PATH"] = _buildOptions.DotnetRoot,
            ["HOME"] = "/run/melody-system",
            ["TMPDIR"] = "/tmp",
            ["DOTNET_EnableWriteXorExecute"] = "1",
            ["MELODY_DEV_CHANNEL"] = config.DevChannelEnabled ? "1" : "0",
            ["MELODY_BOOT_MODE"] = config.Mode switch
            {
                MelodyBootMode.Dev => "dev",
                MelodyBootMode.SelfHost => "selfhost",
                _ => "standard",
            },
        };

        Directory.CreateDirectory("/run/melody-system");

        var consoleFds = LinuxRuntimeInfo.IsSupportedLinuxTarget
            ? new FdMapping[]
            {
                new(new BorrowedFd(0), 0, KeepCloExec: false),
                new(new BorrowedFd(1), 1, KeepCloExec: false),
                new(new BorrowedFd(2), 2, KeepCloExec: false),
            }
            : [];

        var spec = new ComponentLaunchSpec
        {
            Grant = grant,
            ExecutablePath = _buildOptions.DotnetExecutable,
            Arguments = [_buildOptions.DotnetExecutable, entryDll],
            Environment = env,
            Uid = 0,
            Gid = 0,
            ExtraFdMappings = consoleFds,
        };

        // Every component of a generation ends before PID 1 launches the next one, so this is the generation of all of them.
        if (_crashReporter is not null) _crashReporter.GenerationId = generationId;
        return new SupervisedSystemProcessHandle(_supervisor.Launch(spec), _cgroupManager);
    }

    /// <inheritdoc />
    public int ReapOrphanedChildren()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return 0;
        }

        // waitid only returns orphans: the kernel reaps what Melody spawned (CLONE_AUTOREAP), so this never takes the exit
        // status of Stage 2, a build worker or a formatter.
        int reaped = 0;
        while (reaped < 1024 && TryReapChild()) reaped++;
        return reaped;
    }

    private static unsafe bool TryReapChild()
    {
        while (true)
        {
            SigInfo info = default;
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.WaitId,
                PAll,
                0,
                (nint)(&info),
                (int)(WaitIdOptions.Exited | WaitIdOptions.NoHang),
                0);

            if (LinuxError.TryGetError(raw, out LinuxError err))
            {
                if (err == LinuxError.Interrupted)
                {
                    continue;
                }

                // ECHILD or any terminal error stops reaping loop.
                return false;
            }

            return info.Pid > 0;
        }
    }

    /// <inheritdoc />
    public void SyncFilesystems()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return;
        }

        SyncPath("/melody");
        SyncPath("/");
    }

    /// <inheritdoc />
    public void ExecuteReboot(RebootCommand command)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return;
        }

        SyncFilesystems();
        _ = LinuxProcess.Reboot(command);
    }

    private static void SyncPath(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        if (openRes.TryGetValue(out OwnedFd? dirFd))
        {
            using (dirFd)
            using (FdLease lease = dirFd.Borrow())
            {
                _ = LinuxFs.SyncFs(lease.Fd);
            }
        }
    }

    private sealed class SupervisedSystemProcessHandle : ISystemProcessHandle
    {
        private readonly SupervisedProcess _process;
        private readonly CgroupManager _cgroupManager;

        public SupervisedSystemProcessHandle(SupervisedProcess process, CgroupManager cgroupManager)
        {
            _process = process;
            _cgroupManager = cgroupManager;
        }

        public int Pid => _process.Pid;

        public string GenerationId => _process.GenerationId;

        public Task<bool> WaitForReadinessAsync(TimeSpan gracePeriod, CancellationToken cancellationToken) =>
            Task.Run(() => _process.WaitForReadiness(gracePeriod, cancellationToken), cancellationToken);

        public bool TryPollExit(out int exitCode)
        {
            bool exited = _process.TryPollExit(out ProcessExitStatus status);
            exitCode = status.ExitCode;
            return exited;
        }

        public void StopAndCleanup()
        {
            try
            {
                // When Stage 2 has already exited, include its cgroup in the same drain budget.
                if (!_process.TryPollExit(out _)) _process.StopAndReap();
            }
            finally
            {
                // Even if Stage 2's own group failed to drain, try every component it left behind.
                _cgroupManager.KillAndRemoveAllCgroups(TimeSpan.FromSeconds(3));
            }
        }

        public void Dispose() => _process.Dispose();
    }
}
