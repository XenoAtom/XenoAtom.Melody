// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Firmware;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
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
    private const string OsDeviceSerial = "melody-os";
    private const uint ErofsMagic = 0xE0F5E1E2u;

    private readonly GenerationStore _generationStore;
    private readonly BuildWorkerOptions _buildOptions;
    private readonly CgroupManager _cgroupManager;
    private readonly ComponentSupervisor _supervisor;
    private static readonly Logger BootstrapLog = LogManager.GetLogger("bootstrap");
    private static readonly Logger CrashLog = LogManager.GetLogger("crash");
    private static readonly Logger DevicesLog = LogManager.GetLogger("devices");
    private static readonly Logger InstallerLog = LogManager.GetLogger("installer");
    private static readonly Logger SupervisorLog = LogManager.GetLogger("supervisor");
    private readonly DeviceManager _deviceManager;
    private CrashReporter? _crashReporter;
    private readonly KernelCrashLog _kernelCrashes = new();
    private readonly EarlySystemInit _earlySystem = new();
    private readonly MachineWatchdog _watchdog = new();
    private readonly WorkProgress _installerProgress = new();
    private TimeSpan _watchdogTimeout;
    private string? _kernelRelease;
    private KernelLogCopy? _kernelLogCopy;
    private string? _kernelLogCopyError;
    private string? _osImageDevice;
    private bool _reloadImageModules;
    private bool _rebootFailed;

    /// <summary>
    /// Initializes a new <see cref="LinuxBootstrapPlatform"/>.
    /// </summary>
    public LinuxBootstrapPlatform(
        GenerationStore generationStore,
        BuildWorkerOptions buildOptions,
        CgroupManager? cgroupManager = null,
        ModuleLoader? moduleLoader = null,
        DeviceManager? deviceManager = null)
    {
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(buildOptions);

        _generationStore = generationStore;
        _buildOptions = buildOptions;
        _cgroupManager = cgroupManager ?? new CgroupManager();
        _supervisor = new ComponentSupervisor(_cgroupManager);
        _deviceManager = deviceManager ?? new DeviceManager(moduleLoader: moduleLoader);
    }

    /// <inheritdoc />
    public EarlySystemInitReport InitializeEarlySystem(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        EarlySystemInitReport report = _earlySystem.Initialize(bringUpLoopback: true);
        _kernelRelease = report.KernelFeatures.KernelRelease;
        _watchdogTimeout = config.WatchdogTimeout;
        if (_crashReporter is null && report.Mounts.All(static mount => mount.Succeeded))
        {
            StartCrashReporter(config);
            ReadKernelCrashes(config);
            if (config.Copy is not null) MountFirmwareVariables();
        }

        return report;
    }

    // Before the devices, like the log of a panic: the recovery console orders the other copy even when a driver brings the kernel down.
    private void MountFirmwareVariables()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        LinuxResult loaded = _deviceManager.ModuleLoader.LoadFromKernel(_kernelRelease ?? "unknown", "kernel/fs/efivarfs/efivarfs.ko");
        MountStepResult mount = loaded.IsError
            ? new MountStepResult(EfiVariables.MountPoint, "efivarfs", false, loaded.Error)
            : EarlySystemInit.MountVirtualFs(EfiVariables.MountPoint, "efivarfs", MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec);
        if (!mount.Succeeded) BootstrapLog.Warn($"The variables of the firmware are not available, so the other copy of the system cannot be started: {mount.Error}.");
    }

    // Before the devices: their drivers are the most likely to bring the kernel down.
    private void ReadKernelCrashes(BootConfig config)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        try
        {
            string? unavailable = config.EfiCrashLogEnabled
                ? _kernelCrashes.Enable(_deviceManager.ModuleLoader, _kernelRelease ?? string.Empty)
                : "disabled on the kernel command line";
            if (unavailable is not null) CrashLog.Warn($"The log of a kernel panic will not survive a restart: {unavailable}.");
            _kernelCrashes.Read();
        }
        catch (Exception ex)
        {
            // Never required to boot.
            CrashLog.Error(ex, "Some kernel failures could not be read or copied.");
        }

        foreach (KernelCrash crash in _kernelCrashes.Crashes)
        {
            CrashLog.Error(BootEvents.PreviousCrash, $"An earlier boot failed at {crash.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC ({crash.Reason}): {crash.Cause}");
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<KernelCrash> PreviousCrashes => _kernelCrashes.Crashes;

    /// <inheritdoc />
    public void ConfirmBoot()
    {
        try
        {
            _kernelCrashes.SaveAndClear();
        }
        catch (Exception ex)
        {
            CrashLog.Error(ex, "The kernel failures of the earlier boots cannot be saved.");
        }
    }

    /// <inheritdoc />
    public void ConfirmImage(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        IReadOnlyList<BlockDeviceInfo> disks = BlockDeviceDiscovery.EnumerateDisks();
        if (config.Copy is not { } copy)
        {
            // Each start can have another image, so nobody comes back to the older ones, except to the copies on a disk.
            if (!disks.Any(static disk => disk.Inspection.HasStandaloneMelodyOsLayout)) _generationStore.ForgetOtherImages([]);
            return;
        }

        // The default copy changes nothing.
        if (copy.Reason is BootCopyReason.Default or BootCopyReason.Fallback) return;
        using SystemCopies copies = SystemCopies.Open(copy, disks, _generationStore);
        copies.ConfirmCurrent();
        BootstrapLog.Info($"Copy {copy.Letter} of the system is the default one from now on.");
        if (!copies.Other.CanStart) _generationStore.ForgetOtherImages([]);
        else if (copies.Other.Image is { } other) _generationStore.ForgetOtherImages([other.Generation]);
    }

    /// <inheritdoc />
    public (bool Succeeded, string Message) OrderOtherCopy(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Copy is not { } copy) return (false, "The boot loader did not start this system, so there is no other copy.");
        char other = SystemDiskLayout.GetOtherCopy(copy.Letter);
        if (copy.Reason == BootCopyReason.Only) return (false, $"Copy {other} of the system, the default one, cannot be started: its files are missing or damaged.");

        // Without the disk, the boot loader finds out whether the other copy exists. It starts this one again when it does not.
        IReadOnlyList<BlockDeviceInfo> disks = BlockDeviceDiscovery.EnumerateDisks();
        if (SystemCopies.FindDisk(disks, copy.EspPartition) is null || !CrashReporter.IsMount("/melody", out _))
        {
            SystemCopies.OrderOnce(other, copy.EspPartition);
        }
        else
        {
            LoadFatDrivers();
            using SystemCopies copies = SystemCopies.Open(copy, disks, _generationStore);
            // The boot reason is a snapshot: a trial may already have changed the default, even if its final cleanup failed.
            if (copies.Default != copy.Letter) return (true, $"Copy {other} of the system is the default one.");
            if (!copies.Other.CanStart) return (false, $"There is no copy {other} of the system.");
            copies.StartOtherOnce();
        }

        return (true, $"Copy {other} of the system starts next.");
    }

    // The kernel cannot load the tables for the names by itself: CONFIG_FAT_DEFAULT_CODEPAGE and CONFIG_FAT_DEFAULT_IOCHARSET. System
    // also needs these drivers, for an update.
    private void LoadFatDrivers()
    {
        _ = _deviceManager.EnsureFileSystemModuleLoaded("vfat");
        foreach (string table in (ReadOnlySpan<string>)["nls_cp437", "nls_ascii"]) _ = _deviceManager.ModuleLoader.LoadByNameOrAlias(table);
    }

    /// <inheritdoc />
    public void MountStorageForLog(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || config.Copy is not { } copy || CrashReporter.IsMount("/melody", out _)) return;
        if (SystemCopies.FindDisk(BlockDeviceDiscovery.EnumerateDisks(), copy.EspPartition)?.DataDevicePath is not { } data || !MelodyInstaller.HasExt4Superblock(data)) return;
        _ = _deviceManager.EnsureFileSystemModuleLoaded("ext4");
        MountStepResult mount = EarlySystemInit.MountBlockDevice(data, "/melody");
        if (!mount.Succeeded) BootstrapLog.Error($"The log of this boot is lost: '{data}' cannot be mounted: {mount.Error}.");
    }

    /// <inheritdoc />
    public string? DescribeLog(bool warningsOnly)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return null;
        try
        {
            using OwnedFd device = KernelLog.OpenReader();
            using FdPin pin = device.Pin();
            return KernelLog.FormatLatest(pin.Fd, 100, warningsOnly);
        }
        catch (LinuxException ex)
        {
            BootstrapLog.Warn($"The kernel log cannot be shown: {ex.Message}");
            return null;
        }
    }

    /// <inheritdoc />
    public void CopyKernelLog()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || !CrashReporter.IsMount("/melody", out _)) return;
        try
        {
            _kernelLogCopy ??= CreateKernelLogCopy();
            _kernelLogCopy.Update();
            _kernelLogCopyError = null;
        }
        catch (Exception ex)
        {
            // PID 1 tries again every few seconds while it waits.
            if (ex.Message == _kernelLogCopyError) return;
            _kernelLogCopyError = ex.Message;
            BootstrapLog.Error($"The kernel log cannot be copied to /melody: {ex.Message}");
        }
    }

    private KernelLogCopy CreateKernelLogCopy()
    {
        long started = (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds - Environment.TickCount64;
        var header = new KernelLogCopyHeader(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(), _kernelRelease ?? "unknown", Math.Max(started, 0));
        // Open as long as PID 1 runs: it continues after the last record that was copied.
        OwnedFd log = KernelLog.OpenReader();
        return new KernelLogCopy(KernelLogCopyHeader.DirectoryPath, KernelLogCopyHeader.ReaderGroupId, header, (fromStart, onRecord) =>
        {
            using FdPin pin = log.Pin();
            if (fromStart) KernelLog.Rewind(pin.Fd);
            KernelLog.Read(pin.Fd, onRecord);
        });
    }

    private void StartCrashReporter(BootConfig config)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        var reporter = new CrashReporter(config.CrashDumpsEnabled);
        try
        {
            reporter.Start();
            _crashReporter = reporter;
        }
        catch (Exception ex)
        {
            // This includes failure to start the background thread. Reporting is never required to boot.
            reporter.Dispose();
            CrashLog.Error($"Cannot receive process dumps: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public string DescribeCrashes()
    {
        if (_crashReporter is not null) return _crashReporter.Describe();
        // Reading existing reports (including kernel panics) does not require the coredump socket.
        using var reader = new CrashReporter();
        return reader.Describe();
    }

    /// <inheritdoc />
    public DeviceManagerReport InitializeDeviceManager(string moduleListPath)
    {
        DeviceManagerReport report = _deviceManager.InitializeAndColdplug(modulesRootDirectory: null, bootModulesListPath: moduleListPath);
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget) _watchdog.Start(_watchdogTimeout);
        return report;
    }

    /// <inheritdoc />
    public int PollHotplugEvents() => _deviceManager.PollHotplugEvents();

    /// <inheritdoc />
    public bool EnterSystemRoot(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return true;
        }

        string? requested = config.OsImageDevice;
        bool initramfsIsSystem = File.Exists(_buildOptions.DotnetExecutable);
        string? osDev = null;
        if (!string.IsNullOrWhiteSpace(requested) || !initramfsIsSystem)
        {
            requested = string.IsNullOrWhiteSpace(requested) ? "auto" : requested;
            osDev = ResolveOsImageDevice(requested, config.Copy);
            if (osDev is null && !initramfsIsSystem)
            {
                BootstrapLog.Error($"Read-only EROFS OS image device '{requested}' not found.");
                return false;
            }
        }

        return osDev is null ? SealInitramfs() : SwitchToOsImage(osDev);
    }

    private bool SealInitramfs()
    {
        RootEntryResult root = RootFileSystem.SealInitramfs();
        if (!root.Succeeded)
        {
            BootstrapLog.Error($"Failed to make the initramfs read-only: {root.Error}.");
            return false;
        }

        BootstrapLog.Info("Root is the initramfs, now read-only: this image has no separate OS image.");
        return true;
    }

    private bool SwitchToOsImage(string osDev)
    {
        foreach (ModuleLoadItemResult item in _deviceManager.EnsureFileSystemModuleLoaded("erofs").Items)
        {
            if (!item.Loaded)
            {
                BootstrapLog.Warn($"Failed to load EROFS module '{item.ModulePath}': {item.Error}");
            }
        }

        MountStepResult osMount = EarlySystemInit.MountBlockDevice(
            osDev,
            RootFileSystem.ImagePath,
            fsType: "erofs",
            attrFlags: MountAttrFlags.ReadOnly | MountAttrFlags.NoSuid | MountAttrFlags.NoDev);
        if (!osMount.Succeeded)
        {
            BootstrapLog.Error($"Failed to mount EROFS OS image '{osDev}' on {RootFileSystem.ImagePath}: {osMount.Error}");
            return false;
        }

        // The builder emits modules.dep sorted by relative path from the same kernel package.
        // Read it in full before pivoting: a missing or unreadable database is not an expanded module set.
        bool moreModules;
        try
        {
            string modulesDep = $"/lib/modules/{_kernelRelease}/modules.dep";
            moreModules = !HaveSameContent(modulesDep, RootFileSystem.ImagePath + modulesDep);
        }
        catch
        {
            RootFileSystem.DetachImage();
            throw;
        }

        RootEntryResult root = RootFileSystem.SwitchToImage();
        if (!root.Succeeded)
        {
            BootstrapLog.Error($"Failed to switch to the OS image '{osDev}', staying in the initramfs: {root.Error}.");
            return false;
        }

        _osImageDevice = osDev;
        _reloadImageModules = moreModules;
        if (root.Error is not null)
        {
            BootstrapLog.Warn($"The initramfs still uses memory: {root.Error}.");
        }

        BootstrapLog.Info($"Root is the read-only OS image '{osDev}' (EROFS); released {root.ReleasedBytes / 1024} KiB of the initramfs.");

        return true;
    }

    private bool MountStatelessStorage()
    {
        return FinishStorageMount(EarlySystemInit.MountVirtualFs("/melody", "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev));
    }

    private bool FinishStorageMount(MountStepResult mount)
    {
        if (!mount.Succeeded)
        {
            BootstrapLog.Error($"Failed to mount {mount.FileSystemType} on {mount.TargetPath}: {mount.Error}");
            return false;
        }

        AddImageContent();
        return true;
    }

    // Nothing of the image is copied to /melody: its generation starts from the image, and its apps are only visible in /melody/apps.
    // So a copy of the system never finds there what another one left.
    private void AddImageContent()
    {
        try
        {
            foreach (string directory in (ReadOnlySpan<string>)["apps", "bin", "config", "shared", "state"]) Directory.CreateDirectory("/melody/" + directory);

            _generationStore.UseImage(ImageMelodyDirectory + "/bin");
            string apps = ImageMelodyDirectory + "/apps";
            foreach (string app in Directory.Exists(apps) ? Directory.GetDirectories(apps) : [])
            {
                BindImageDirectory(app, Path.Combine(MelodySharedFrameworkInfo.DefaultAppsDirectory, Path.GetFileName(app)));
            }

            // Last, because this one is outside of /melody.
            ShowAddedFrameworks();
        }
        catch
        {
            // A retry must not stack another filesystem over an incomplete /melody.
            LinuxFs.Umount2("/melody"u8, UmountFlags.Detach).ThrowIfError("detach /melody");
            throw;
        }
    }

    // A mount and not a link: the image view is hidden from the components.
    private static void BindImageDirectory(string source, string target)
    {
        MountStepResult mount = EarlySystemInit.BindMount(source, target, readOnly: true, recursive: false);
        if (!mount.Succeeded) throw new LinuxException(mount.Error, $"mount {source} on {target}");
    }

    internal static bool HaveSameContent(string first, string second) =>
        File.ReadAllBytes(first).AsSpan().SequenceEqual(File.ReadAllBytes(second));

    private string? ResolveOsImageDevice(string requested, BootCopy? copy)
    {
        if (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            // Allow up to 10s for slower bare-metal USB 2.0/3.0 storage enumeration (xhci -> usb-storage -> sd_mod).
            // Fast virtio-blk and NVMe drives match on the first poll with zero added latency.
            long deadline = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < deadline)
            {
                FeedWatchdog();
                _ = _deviceManager.PollHotplugEvents();
                var disks = BlockDeviceDiscovery.EnumerateDisks();
                string? match = SelectOsImageDevice(disks, copy);
                if (match is not null)
                {
                    if (copy is not null && SystemCopies.FindSameDisks(disks, copy.EspPartition).Count > 1)
                        BootstrapLog.Error($"Several disks have the identity {copy.EspPartition}, because one is a copy of another. Melody uses '{match}'.");
                    return match;
                }

                Thread.Sleep(25);
            }

            return null;
        }

        return WaitForBlockDeviceNode(requested, 3000) ? requested : null;
    }

    internal static string? SelectOsImageDevice(IReadOnlyList<BlockDeviceInfo> disks, BootCopy? copy)
    {
        if (copy is not null)
        {
            // The boot loader started one copy on one disk. Nothing replaces it, even when another disk also has Melody.
            string? partition = SystemCopies.FindDisk(disks, copy.EspPartition)?.GetOsDevicePath(copy.Letter);
            return partition is not null && HasErofsSuperblock(partition) ? partition : null;
        }

        // Direct boot explicitly tags its read-only raw OS drive.
        var tagged = disks.Where(static d => d.IsReadOnly &&
            string.Equals(d.Serial, OsDeviceSerial, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (tagged.Length != 0)
        {
            return tagged.Length == 1 && HasErofsSuperblock(tagged[0].DevicePath) ? tagged[0].DevicePath : null;
        }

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

        // The root switch is irreversible. Retry a failed database read here, not by pivoting again.
        if (_reloadImageModules)
        {
            DeviceManagerReport report = _deviceManager.ReloadModulesAndColdplug();
            _reloadImageModules = false;
            BootstrapLog.Info($"Coldplug with the modules of the OS image: waves={report.ColdplugWaves} modules_loaded={report.ModulesLoaded} modules_failed={report.ModulesFailed} dev_nodes={report.NodesConfigured}");
            foreach (string warning in report.Warnings)
            {
                DevicesLog.Warn(warning);
            }
        }

        if (config.Copy is not null) LoadFatDrivers();
        if (!string.IsNullOrWhiteSpace(config.InstallTarget))
        {
            return MountOrInstallTargetDisk(config);
        }

        if (string.IsNullOrWhiteSpace(config.RootDevice))
        {
            return !LinuxRuntimeInfo.IsSupportedLinuxTarget || MountStatelessStorage();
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
        if (!Directory.Exists(ImageMelodyDirectory))
        {
            return (false, "Refusing to install: no OS image is mounted, so there is nothing to install.");
        }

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
        }, cancellationToken).ConfigureAwait(false);

        if (result.Succeeded) AddImageContent();
        return (result.Succeeded, result.Message);
    }

    private MelodyInstaller CreateInstaller() => new(
        new LinuxInstallerCommandRunner(),
        new LinuxInstallerStoragePlatform(
            fs => _ = _deviceManager.EnsureFileSystemModuleLoaded(fs),
            () => _deviceManager.PollHotplugEvents()))
    {
        OnProgress = _installerProgress.Report,
    };

    // What the image has below the filesystem mounted on /melody: its generation and its apps.
    private const string ImageMelodyDirectory = RootFileSystem.ImagePath + "/melody";

    private bool MountOrInstallTargetDisk(BootConfig config)
    {
        var selected = ResolveInstallTargetDisk(config.InstallTarget!);
        if (selected is null)
        {
            InstallerLog.Error($"No unique writable whole disk for '{config.InstallTarget}'. Check 'disks' in recovery.");
            return false;
        }

        string targetDisk = selected.DevicePath;
        var inspection = selected.Inspection;
        // Never translate 'auto' into permission to erase a disk, or force into a whole-disk
        // reinstall of the standalone boot medium. A failed ext4 mount is never a format request.
        bool force = config.InstallForce && !inspection.HasStandaloneMelodyOsLayout &&
                     !string.Equals(config.InstallTarget, "auto", StringComparison.OrdinalIgnoreCase);
        if (inspection.HasMelodyLayout && selected.DataDevicePath is { } dataPart && !force)
        {
            if (!WaitForBlockDeviceNode(dataPart, 3000))
            {
                InstallerLog.Error($"Detected MelodyData partition '{dataPart}' on '{targetDisk}', but its device node did not appear.");
                return false;
            }

            if (MelodyInstaller.HasExt4Superblock(dataPart))
            {
                InstallerLog.Info($"Detected existing Melody GPT installation on '{targetDisk}'; mounting persistent '{dataPart}' on /melody.");
                return MountExistingPersistentPartition(dataPart);
            }

            InstallerLog.Info($"Checking MelodyData partition '{dataPart}' before first-boot formatting...");
            MelodyInstallResult result = WaitForInstaller(() => CreateInstaller().FormatExistingDataPartitionAsync(targetDisk, dataPart, mountPoint: "/melody"));
            if (result.Succeeded) AddImageContent();
            else InstallerLog.Error(result.Message);
            return result.Succeeded;
        }

        if (inspection.HasStandaloneMelodyOsLayout)
        {
            InstallerLog.Info($"Standalone Melody UEFI disk '{targetDisk}' has no MelodyData partition; continuing in stateless tmpfs mode.");
            return MountStatelessStorage();
        }

        if (inspection.Kind != DiskPartitionTableKind.Blank && !force)
        {
            InstallerLog.Error($"Target disk '{targetDisk}' is not blank ({inspection.Kind}); refusing automatic format. An overwrite requires an explicit disk and melody.install_force=1.");
            return false;
        }

        InstallerLog.Info($"Running Melody Installer on '{targetDisk}' (blank={inspection.Kind == DiskPartitionTableKind.Blank}, force={force})...");
        var (ok, message) = WaitForInstaller(() => InstallToDiskAsync(targetDisk, force, CancellationToken.None));
        if (!ok)
        {
            InstallerLog.Error(message);
        }

        return ok;
    }

    // The installer reads a whole partition to prove that it is blank, which takes longer than the watchdog waits. It reports each part.
    // After that, it only creates file systems, which takes seconds.
    private T WaitForInstaller<T>(Func<Task<T>> install)
    {
        Task<T> task = Task.Run(install);
        _installerProgress.Wait(task, limit: TimeSpan.FromMinutes(10), interval: TimeSpan.FromSeconds(1), FeedWatchdog);
        return task.GetAwaiter().GetResult();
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
            FeedWatchdog();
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
            FeedWatchdog();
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
                (d.GetOsDevicePath('A') == osDevice || d.GetOsDevicePath('B') == osDevice));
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

    private bool MountExistingPersistentPartition(string devicePath)
    {
        // Autoload the ext4 filesystem module and its softdeps (e.g. crc32c) via modules.alias + modules.softdep.
        ModuleLoadReport fsReport = _deviceManager.EnsureFileSystemModuleLoaded("ext4");
        foreach (ModuleLoadItemResult item in fsReport.Items)
        {
            if (!item.Loaded)
            {
                BootstrapLog.Warn($"Failed to load filesystem module '{item.ModulePath}': {item.Error}");
            }
        }

        if (!WaitForBlockDeviceNode(devicePath, 3000))
        {
            BootstrapLog.Error($"Timed out waiting for persistent device '{devicePath}'.");
            return false;
        }

        MountStepResult mount = EarlySystemInit.MountBlockDevice(devicePath, "/melody", fsType: "ext4");
        return FinishStorageMount(mount);
    }

    // A generation that was added to this image can have a framework of its own in /melody/shared. The folder of the runtime is
    // read-only, so a small overlay shows it beside those of the image.
    private static void ShowAddedFrameworks()
    {
        const string name = MelodySharedFrameworkInfo.DefaultFrameworkName;
        string runtime = Path.Combine(MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot, name);
        string image = RootFileSystem.ImagePath + runtime;
        string[] added = FindAddedFrameworks(Path.Combine(MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, name), image);
        if (added.Length == 0) return;

        var flags = MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec;
        MountStepResult overlay = EarlySystemInit.MountVirtualFs(runtime, "tmpfs", flags, sizeOption: "size=1m");
        if (!overlay.Succeeded)
        {
            throw new LinuxException(overlay.Error, $"mount the added frameworks on {runtime}");
        }

        try
        {
            foreach (string version in Directory.GetDirectories(image)) BindImageDirectory(version, Path.Combine(runtime, Path.GetFileName(version)));
            foreach (string version in added) Directory.CreateSymbolicLink(Path.Combine(runtime, Path.GetFileName(version)), version);

            var attr = new MountAttr { AttrSet = MountAttrFlags.ReadOnly };
            LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(runtime), 0, in attr).ThrowIfError("seal the added frameworks");
        }
        catch
        {
            LinuxFs.Umount2(Encoding.UTF8.GetBytes(runtime), UmountFlags.Detach).ThrowIfError("detach the added frameworks");
            throw;
        }
    }

    // A version of the image always wins over the same one in /melody/shared.
    internal static string[] FindAddedFrameworks(string added, string image) =>
        !Directory.Exists(added) ? [] : [.. Directory.EnumerateDirectories(added).Where(version =>
            !Path.GetFileName(version).Contains(".tmp.", StringComparison.Ordinal) &&
            !Directory.Exists(Path.Combine(image, Path.GetFileName(version))))];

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

    private OwnedFd? OpenSystemConsole()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return null;
        }

        var how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NoControllingTerminal);
        var console = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/console"u8, in how);
        if (console.IsError)
        {
            BootstrapLog.Warn($"Cannot open /dev/console for Stage 2: {console.Error}; using /dev/null.");
            return null;
        }

        return console.Value;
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
            requireLandlock: false,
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
            [SystemLink.EnvironmentVariable] = SystemLink.ChildFd.ToString(CultureInfo.InvariantCulture),
            ["MELODY_DEV_CHANNEL"] = config.DevChannelEnabled ? "1" : "0",
            ["MELODY_BOOT_MODE"] = config.Mode switch
            {
                MelodyBootMode.Dev => "dev",
                MelodyBootMode.SelfHost => "selfhost",
                _ => "standard",
            },
        };

        Directory.CreateDirectory("/run/melody-system");

        if (config.TestCrash is "managed" or "native" or "hang") CrashForTest(config.TestCrash);

        // Leave PID 1's recovery streams alone. Map a devtmpfs console directly to the child,
        // even if open returned 0, 1 or 2. ComponentSupervisor supplies /dev/null without a console.
        using OwnedFd? console = OpenSystemConsole();
        using FdPin? pin = console?.Pin();
        (SystemLink link, OwnedFd linkOfSystem) = SystemLink.Create();
        using OwnedFd _ = linkOfSystem;
        using FdPin linkPin = linkOfSystem.Pin();
        List<FdMapping> descriptors = [new(linkPin.Fd, SystemLink.ChildFd)];
        if (pin is not null) descriptors.AddRange([new(pin.Fd, 0), new(pin.Fd, 1), new(pin.Fd, 2)]);

        var spec = new ComponentLaunchSpec
        {
            Grant = grant,
            ExecutablePath = _buildOptions.DotnetExecutable,
            Arguments = [_buildOptions.DotnetExecutable, entryDll],
            Environment = env,
            Uid = 0,
            Gid = 0,
            ExtraFdMappings = descriptors,
        };

        // Every component of a generation ends before PID 1 launches the next one, so this is the generation of all of them.
        if (_crashReporter is not null) _crashReporter.GenerationId = generationId;
        try
        {
            return new SupervisedSystemProcessHandle(_supervisor.Launch(spec), link, _cgroupManager);
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    // Ends or stops PID 1 like a defect would, to check on a machine what follows.
    private static unsafe void CrashForTest(string kind)
    {
        BootstrapLog.Warn($"{(kind == "hang" ? "Stopping" : "Crashing")} PID 1 as melody.test_crash={kind} asks.");
        if (kind == "hang") Thread.Sleep(Timeout.Infinite);
        if (kind == "native") *(int*)0x123456789 = 1;
        // The controller catches the exceptions of this thread.
        var thread = new Thread(static () => throw new InvalidOperationException("Test crash of PID 1."));
        thread.Start();
        thread.Join();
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
    public void FeedWatchdog() => _watchdog.Feed();

    /// <inheritdoc />
    public void SyncFilesystems()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return;
        }

        _watchdog.ExpectShutdown();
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

        // The last messages of this boot. PID 1 tries again every second when the kernel refuses.
        if (!_rebootFailed) CopyKernelLog();
        SyncFilesystems();
        if (command is RebootCommand.PowerOff or RebootCommand.Halt) _watchdog.Stop();
        LinuxResult result = LinuxProcess.Reboot(command);
        if (result.IsError && !_rebootFailed)
        {
            _rebootFailed = true;
            BootstrapLog.Error($"The kernel refused {command.ToString()}: {result.Error}");
        }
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
        // Stage 2 stops all services within 10 s, and needs a moment for itself.
        private static readonly TimeSpan SystemTimeout = TimeSpan.FromSeconds(15);

        // What these services do last must not delay the next start for long.
        private static readonly TimeSpan LastServicesTimeout = TimeSpan.FromSeconds(2);

        // The services that end after Stage 2. PID 1 knows their group, and not which ones they are.
        private readonly CgroupManager _lastServices = new(CgroupManager.LastCgroupRoot);
        private readonly SupervisedProcess _process;
        private readonly SystemLink _link;
        private readonly CgroupManager _cgroupManager;

        public SupervisedSystemProcessHandle(SupervisedProcess process, SystemLink link, CgroupManager cgroupManager)
        {
            _process = process;
            _link = link;
            _cgroupManager = cgroupManager;
        }

        public int Pid => _process.Pid;

        public string GenerationId => _process.GenerationId;

        public bool TryReceive(out SystemMessage message) => _link.TryReceive(out message);

        public void Abort() => _process.Abort();

        public bool TryPollExit(out int exitCode)
        {
            bool exited = _process.TryPollExit(out ProcessExitStatus status);
            exitCode = status.ExitCode;
            return exited;
        }

        public void StopAndCleanup(SystemMessageKind reason)
        {
            try
            {
                // When Stage 2 has already exited, include its cgroup in the same drain budget.
                if (!_process.TryPollExit(out _))
                {
                    if (_link.TrySend(new SystemMessage(reason)) && !_process.WaitForExit(SystemTimeout)) SupervisorLog.Warn("Stage 2 did not end by itself, so it is killed.");
                    _process.StopAndReap(TimeSpan.Zero);
                }
            }
            finally
            {
                // Even if Stage 2's own group failed to drain, try every component it left behind.
                try
                {
                    _cgroupManager.KillAndRemoveAllCgroups(TimeSpan.FromSeconds(3));
                }
                finally
                {
                    if (!_lastServices.WaitUntilEmpty(LastServicesTimeout)) SupervisorLog.Warn("A service did not end after Stage 2, so it is killed.");
                    _lastServices.KillAndRemoveAllCgroups(TimeSpan.FromSeconds(1));
                }
            }
        }

        public void Dispose()
        {
            _process.Dispose();
            _link.Dispose();
        }
    }
}
