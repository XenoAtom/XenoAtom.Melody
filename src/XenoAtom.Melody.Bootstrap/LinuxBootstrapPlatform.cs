// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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

    private readonly GenerationStore _generationStore;
    private readonly BuildWorkerOptions _buildOptions;
    private readonly ComponentSupervisor _supervisor;
    private readonly BoundedRingLogger _logger;
    private readonly DeviceManager _deviceManager;
    private ISystemProcessHandle? _activeSystem;

    /// <summary>
    /// Initializes a new <see cref="LinuxBootstrapPlatform"/>.
    /// </summary>
    public LinuxBootstrapPlatform(
        GenerationStore generationStore,
        BuildWorkerOptions buildOptions,
        BoundedRingLogger logger,
        ComponentSupervisor? supervisor = null,
        ModuleLoader? moduleLoader = null,
        DeviceManager? deviceManager = null)
    {
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(buildOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _generationStore = generationStore;
        _buildOptions = buildOptions;
        _logger = logger;
        _supervisor = supervisor ?? new ComponentSupervisor();
        _deviceManager = deviceManager ?? new DeviceManager(moduleLoader: moduleLoader, logger: logger);
    }

    /// <inheritdoc />
    public EarlySystemInitReport InitializeEarlySystem(BootConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return EarlySystemInit.Initialize(bringUpLoopback: true);
    }

    /// <inheritdoc />
    public DeviceManagerReport InitializeDeviceManager(string moduleListPath) =>
        _deviceManager.InitializeAndColdplug(modulesRootDirectory: null, bootModulesListPath: moduleListPath);

    /// <inheritdoc />
    public int PollHotplugEvents() => _deviceManager.PollHotplugEvents();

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
        var installer = new MelodyInstaller(
            new LinuxInstallerCommandRunner(),
            new LinuxInstallerStoragePlatform(
                fs => _ = _deviceManager.EnsureFileSystemModuleLoaded(fs),
                () => _deviceManager.PollHotplugEvents()),
            _logger);

        MelodyInstallResult result = await installer.InstallAsync(new MelodyInstallOptions
        {
            TargetDiskPath = targetDiskPath,
            AllowOverwriteExisting = allowOverwrite,
            MountPoint = "/melody",
            StageSourceDirectory = "/melody",
        }, cancellationToken).ConfigureAwait(false);

        return (result.Succeeded, result.Message);
    }

    private bool MountOrInstallTargetDisk(BootConfig config)
    {
        string? targetDisk = ResolveInstallTargetDisk(config.InstallTarget!);
        if (targetDisk is null)
        {
            _logger.Error("installer", $"Target install disk '{config.InstallTarget}' not found.");
            return false;
        }

        var storagePlatform = new LinuxInstallerStoragePlatform(
            fs => _ = _deviceManager.EnsureFileSystemModuleLoaded(fs),
            () => _deviceManager.PollHotplugEvents());
        long diskSize = storagePlatform.GetDiskSizeBytes(targetDisk);
        GptInspectionResult inspection;
        using (var probe = new FileStream(targetDisk, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            inspection = GptDiskFormatter.Inspect(probe, diskSize);
        }

        string dataPart = BlockDeviceDiscovery.GetPartitionDevicePath(targetDisk, 2);
        if (inspection.HasMelodyLayout && !config.InstallForce)
        {
            _logger.Info("installer", $"Detected existing Melody GPT installation on '{targetDisk}'; mounting persistent '{dataPart}' on /melody.");
            return MountExistingPersistentPartition(dataPart);
        }

        if (inspection.Kind != DiskPartitionTableKind.Blank && !config.InstallForce)
        {
            _logger.Error("installer", $"Target disk '{targetDisk}' is not blank ({inspection.Kind}); refusing automatic format without melody.install_force=1.");
            return false;
        }

        _logger.Info("installer", $"Running Melody Installer on '{targetDisk}' (blank={inspection.Kind == DiskPartitionTableKind.Blank}, force={config.InstallForce})...");
        var (ok, message) = InstallToDiskAsync(targetDisk, config.InstallForce, CancellationToken.None).GetAwaiter().GetResult();
        if (!ok)
        {
            _logger.Error("installer", message);
        }

        return ok;
    }

    private string? ResolveInstallTargetDisk(string requested)
    {
        if (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            long deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline)
            {
                _ = _deviceManager.PollHotplugEvents();
                var disks = BlockDeviceDiscovery.EnumerateDisks();
                var writable = disks.FirstOrDefault(static d => !d.IsReadOnly);
                if (writable is not null)
                {
                    return writable.DevicePath;
                }

                Thread.Sleep(50);
            }

            return null;
        }

        if (LinuxRuntimeInfo.IsSupportedLinuxTarget && !File.Exists(requested))
        {
            long deadline = Environment.TickCount64 + 3000;
            while (!File.Exists(requested) && Environment.TickCount64 < deadline)
            {
                _ = _deviceManager.PollHotplugEvents();
                Thread.Sleep(50);
            }
        }

        return File.Exists(requested) ? requested : null;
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

        // Wait briefly for devtmpfs to materialize the block device while pumping hotplug uevents.
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget && !File.Exists(devicePath))
        {
            long deadline = Environment.TickCount64 + 3000;
            while (!File.Exists(devicePath) && Environment.TickCount64 < deadline)
            {
                _ = _deviceManager.PollHotplugEvents();
                Thread.Sleep(50);
            }
        }

        MountStepResult res = EarlySystemInit.MountBlockDevice(devicePath, "/melody", fsType: "ext4");
        if (!res.Succeeded)
        {
            _logger.Error("bootstrap", $"Failed to mount persistent storage '{devicePath}' on /melody: {res.Error}");
            return false;
        }

        _ = MelodyInstaller.SyncPersistentSharedFrameworks();
        return true;
    }

    private bool MountExistingPersistentPartition(string devicePath)
    {
        // Preserve any prebuilt generation staged in the booted initramfs before mounting /melody over it,
        // so booting a newer OS image against an existing persistent disk activates it safely as a pending
        // generation while preserving the previous confirmed generation and its exact shared framework for rollback.
        string? stagedInitramfsBin = null;
        string? stagedInitramfsGenId = null;
        try
        {
            if (Directory.Exists("/melody/bin"))
            {
                var initramfsStore = new GenerationStore("/melody/bin");
                BootRecord initramfsRecord = initramfsStore.LoadBootRecord(out bool corrupted);
                if (!corrupted && !string.IsNullOrWhiteSpace(initramfsRecord.ConfirmedGenerationId))
                {
                    string srcGenDir = initramfsStore.GetGenerationDirectory(initramfsRecord.ConfirmedGenerationId);
                    if (Directory.Exists(srcGenDir))
                    {
                        stagedInitramfsGenId = initramfsRecord.ConfirmedGenerationId;
                        stagedInitramfsBin = Path.Combine("/run", "melody-upgrade-stage-" + Guid.NewGuid().ToString("N")[..8]);
                        CopyDirectorySimple(srcGenDir, stagedInitramfsBin);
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

            return true;
        }
        finally
        {
            if (stagedInitramfsBin is not null && Directory.Exists(stagedInitramfsBin))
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

        SupervisedProcess process = _supervisor.Launch(spec);
        _activeSystem = new SupervisedSystemProcessHandle(process, () => _activeSystem = null);
        return _activeSystem;
    }

    /// <inheritdoc />
    public int ReapOrphanedChildren()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return 0;
        }

        return ReapUnownedChildren(PeekExitedChild, ReapChild, _activeSystem?.Pid);
    }

    internal static int ReapUnownedChildren(Func<int> peek, Func<int, bool> reap, int? managedPid)
    {
        int reaped = 0;
        while (reaped < 1024)
        {
            int pid = peek();
            if (pid <= 0 || pid == managedPid || !reap(pid)) break;
            reaped++;
        }
        return reaped;
    }

    private static unsafe int PeekExitedChild()
    {
        while (true)
        {
            SigInfo info = default;
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.WaitId,
                PAll,
                0,
                (nint)(&info),
                (int)(WaitIdOptions.Exited | WaitIdOptions.NoHang | WaitIdOptions.NoWait),
                0);

            if (LinuxError.TryGetError(raw, out LinuxError err))
            {
                if (err == LinuxError.Interrupted)
                {
                    continue;
                }

                // ECHILD or any terminal error stops reaping loop.
                return 0;
            }

            if (info.Pid <= 0)
            {
                return 0;
            }

            return info.Pid;
        }
    }

    private static unsafe bool ReapChild(int pid)
    {
        SigInfo info = default;
        nint reap = LinuxSyscall.Syscall5(LinuxSyscallId.WaitId, 1 /* P_PID */, pid,
            (nint)(&info), (int)(WaitIdOptions.Exited | WaitIdOptions.NoHang), 0);
        return !LinuxError.TryGetError(reap, out _) && info.Pid > 0;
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
        private readonly Action _onDispose;

        public SupervisedSystemProcessHandle(SupervisedProcess process, Action onDispose)
        {
            _process = process;
            _onDispose = onDispose;
        }

        public int Pid => _process.Pid;

        public string GenerationId => _process.GenerationId;

        public Task<bool> WaitForReadinessAsync(TimeSpan gracePeriod, CancellationToken cancellationToken) =>
            Task.Run(() => _process.WaitForReadiness(gracePeriod, cancellationToken), cancellationToken);

        public bool TryPollExit(out int exitCode)
        {
            if (_process.TryPollExit(out SigInfo info))
            {
                exitCode = info.ChildCode == ChildWaitCode.Exited ? info.Status : 128 + info.Status;
                return true;
            }

            exitCode = 0;
            return false;
        }

        public void StopAndCleanup() => _process.StopAndReap();

        public void Dispose()
        {
            _process.Dispose();
            _onDispose();
        }
    }
}
