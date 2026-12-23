// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Options controlling <see cref="BootstrapController"/> supervision loop behavior.
/// </summary>
public sealed class BootstrapControllerOptions
{
    /// <summary>Gets or sets the Stage 1 boot module list file path.</summary>
    public string BootModulesListPath { get; set; } = ModuleLoader.DefaultBootModulesListPath;

    /// <summary>Gets or sets the required relative files validated inside every generation directory.</summary>
    public IReadOnlyList<string> RequiredSystemFiles { get; set; } = GenerationStore.SystemFiles;

    /// <summary>Gets or sets how long the console waits for the drivers of a USB keyboard and of the screen.</summary>
    internal TimeSpan ConsoleDriverTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the polling interval while supervising a running Stage 2 process and reaping orphans.</summary>
    public TimeSpan SupervisionPollInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Gets or sets how often the kernel log is copied while PID 1 waits and Stage 2 does not store it.</summary>
    public TimeSpan KernelLogCopyInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the clock of the supervision.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Gets or sets how long Stage 2 may say nothing after its first message. After that it hangs.</summary>
    public TimeSpan AliveTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets how long PID 1 waits for the end and the crash report of a Stage 2 that hangs, before it kills it.</summary>
    public TimeSpan AbortTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets how long Stage 2 has to run after its confirmation until its earlier failures do not count any more.</summary>
    public TimeSpan HealthyAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets or sets how long PID 1 feeds the watchdog while it stops Stage 2. All steps of a stop together take less, so after this
    /// time the kernel does not end a process, and only a reset of the machine helps.
    /// </summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets the shutdown command executed when <see cref="BootstrapController.RequestShutdown"/> is triggered
    /// without an explicit command (defaults to <see cref="RebootCommand.PowerOff"/>).
    /// </summary>
    public RebootCommand DefaultShutdownCommand { get; set; } = RebootCommand.PowerOff;
}

/// <summary>
/// Permanent Stage 1 PID 1 orchestration controller implementing early boot initialization,
/// module loading, storage mount,
/// generation-bound readiness confirmation, automatic rollback, orphan reaping, and clean shutdown.
/// What it cannot do itself, it leaves to the System of the image: preparing a disk (<c>setup</c>), and helping somebody to repair the machine (<c>rescue</c>). Only when that one fails too,
/// or when there is none, it opens its own <see cref="RescueConsole"/>.
/// </summary>
public sealed class BootstrapController
{
    // Stage 2 cannot keep PID 1 busy with its messages.
    private const int MaxMessages = 64;

    // The longest time that a round of the supervision counts.
    private static readonly TimeSpan MaxRound = TimeSpan.FromSeconds(1);

    // How often a wait of PID 1 tells the watchdog that it goes on.
    private static readonly TimeSpan WaitInterval = TimeSpan.FromSeconds(1);

    // Boots in a row that ended with a kernel panic or without a trace before the rescue mode replaces another attempt. After one more, it is the console.
    private const int MaxFailedBoots = 3;

    // Failures in a row of the System of the image, in the setup and the rescue mode, before the console replaces another attempt.
    private const int MaxImageFailures = 3;

    private const string AskedReason = "Asked on the kernel command line.";

    private readonly BootConfig _config;
    private readonly GenerationStore _generationStore;
    private readonly IBootstrapPlatform _platform;
    private static readonly Logger BootstrapLog = LogManager.GetLogger("bootstrap");
    private static readonly Logger DevicesLog = LogManager.GetLogger("devices");
    private static readonly Logger ConsoleLog = LogManager.GetLogger("console");
    private static readonly Logger SupervisorLog = LogManager.GetLogger("supervisor");
    private readonly TextReader _consoleInput;
    private readonly TextWriter _consoleOutput;
    private readonly BootstrapControllerOptions _options;

    private EarlySystemInitReport? _earlyInitReport;
    private DeviceManagerReport? _deviceManagerReport;
    private bool _rootEntered;
    private StorageUse _storage;
    // The earlier boots do not count any more in this one.
    private bool _failedBootsForgotten;
    // Those that ended before the system worked, as the boot record knows them. While this boot counts too, the record has one more.
    private int _unfinishedBoots;
    private bool _isCounted;
    // What loads drivers while the console is open: one after the other, and beside the console, because nothing ends a driver that hangs.
    private Task _driverWork = Task.CompletedTask;
    private string? _driverProblem;
    private bool _imageConfirmed;
    // The setup and the rescue mode go on, also with another System, until this one or somebody at the console asks for the normal system.
    private BootTarget _target = BootTarget.Normal;
    private RecoveryRequest _asked;
    // The setup mode has asked for the normal system once. When the disk is still not prepared, another round would not help.
    private bool _hasPrepared;
    // How somebody left the setup, the rescue mode or the console while the disk was not mounted. Its boot record does not know it yet.
    private NormalRequest? _request;
    private int _imageFailures;
    private string? _lastImageFailure;
    // The copy of the system has to prove that it works. Until then, any problem ends this boot, and the other copy starts.
    private bool _onTrial;
    private volatile int _shutdownRequested;
    private RebootCommand _requestedShutdownCommand;
    private string? _activeGenerationId;
    private long _totalReapedChildren;
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// Initializes a new <see cref="BootstrapController"/>.
    /// </summary>
    public BootstrapController(
        BootConfig config,
        GenerationStore generationStore,
        IBootstrapPlatform platform,
        TextReader consoleInput,
        TextWriter consoleOutput,
        BootstrapControllerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(consoleInput);
        ArgumentNullException.ThrowIfNull(consoleOutput);

        _config = config;
        _generationStore = generationStore;
        _platform = platform;
        _consoleInput = consoleInput;
        _consoleOutput = consoleOutput;
        _options = options ?? new BootstrapControllerOptions();
        _requestedShutdownCommand = _options.DefaultShutdownCommand;
        _onTrial = config.Copy?.Reason == BootCopyReason.Trial;
        _asked = config.Recovery;
    }

    /// <summary>Gets the currently running Stage 2 generation ID, if any.</summary>
    public string? ActiveGenerationId => Volatile.Read(ref _activeGenerationId);

    /// <summary>Gets the total number of orphaned child processes reaped by this controller.</summary>
    public long TotalReapedChildren => Volatile.Read(ref _totalReapedChildren);

    /// <summary>Gets the final shutdown command requested, if shutdown was initiated.</summary>
    public RebootCommand? RequestedShutdownCommand =>
        _shutdownRequested != 0 ? _requestedShutdownCommand : null;

    /// <summary>
    /// Requests a clean PID 1 shutdown (for example on <c>SIGTERM</c> or power-button signal).
    /// </summary>
    public void RequestShutdown(RebootCommand command = RebootCommand.PowerOff)
    {
        _requestedShutdownCommand = command;
        _shutdownRequested = 1;
        _shutdown.Cancel();
    }

    /// <summary>
    /// Runs the full PID 1 bootstrap lifecycle until shutdown is requested or nobody can type in the console any more.
    /// </summary>
    /// <returns>The exit code (0 on clean shutdown).</returns>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try { return await RunCoreAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return 0; }
        catch (Exception ex) when (_onTrial)
        {
            // Without a restart, PID 1 would wait for somebody for ever.
            BootstrapLog.Error(BootEvents.Fatal, ex, "PID 1 cannot continue.");
            LeaveTrial(ex.Message);
            return 1;
        }
        finally
        {
            ReapOrphans();
            _platform.SyncFilesystems();
            if (_shutdownRequested != 0)
            {
                EndBoot();
                _platform.ExecuteReboot(_requestedShutdownCommand);
            }
        }
    }

    private async Task<int> RunCoreAsync(CancellationToken cancellationToken)
    {
        BootstrapLog.Info(BootEvents.Starting, $"Melody OS Stage 1 PID 1 starting (mode={_config.Mode}, prebuilt={_config.Prebuilt}, grace={_config.GraceSeconds}s, dev_channel={_config.DevChannelEnabled}).");
        while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
        {
            _platform.FeedWatchdog();
            ReapOrphans();

            // Nothing comes next after a trial that has failed: the machine restarts.
            if (SelectStep() is not { } step) break;
            if (step.Launch is { } launch) await SuperviseAsync(launch, cancellationToken).ConfigureAwait(false);
            else if (!await OpenConsoleAsync(step.ConsoleReason!, cancellationToken).ConfigureAwait(false)) break;
        }

        return 0;
    }

    // Decides what comes next: at the start of the machine, and each time after System or the console has ended. What has worked is never done again. From the new root, PID 1 could not read the
    // devices or mount the image a second time.
    private BootStep? SelectStep()
    {
        if (!InitializeKernel()) return OpenConsole("The first file systems are not available.");

        // Before the devices: a driver may be what brings the kernel down, and the rescue mode needs them too.
        if (HasFailed(MaxFailedBoots + 1)) return OpenConsoleAfterFailures();
        if (!EnterRoot()) return OpenConsole("The system root is not available, so PID 1 stays in the initramfs.");
        if (!_target.IsNormal) return LaunchImage();

        StorageResult storage = MountStorage();
        if (storage.State == StorageState.Mounted) BeginBoot();
        if (HasFailed(MaxFailedBoots + 1)) return OpenConsoleAfterFailures();
        RecoveryRequest asked = _asked;
        _asked = RecoveryRequest.None;
        if (asked == RecoveryRequest.Console) return new BootStep(null, AskedReason);
        if (asked == RecoveryRequest.Rescue) _target = BootTarget.Rescue(AskedReason);
        else if (HasFailed(MaxFailedBoots)) _target = BootTarget.Rescue(DescribeFailedBoots());
        else if (storage.State != StorageState.Mounted)
        {
            _target = storage.State == StorageState.Failed ? BootTarget.Rescue(storage.Reason!)
                : _hasPrepared ? BootTarget.Rescue($"The disk '{storage.Disk}' was prepared, but it still has no file system of Melody.")
                : BootTarget.Setup(storage.Disk!);
            if (LeaveTrial(_target.Reason ?? $"The disk '{storage.Disk}' has no file system of Melody.")) return null;
        }
        else
        {
            if (_request is { } request)
            {
                _request = null;
                if (request.Generation is not { } wanted) ForgetFailures();
                else if (!TryStartNext(wanted)) SupervisorLog.Warn($"Generation '{wanted}' cannot start, so PID 1 chooses one: it is not on the disk, or not complete.");
            }

            // Selecting a pending generation spends one of its launch attempts, even if we never launch it.
            GenerationLaunchDecision decision = SelectGeneration();
            BootstrapLog.Info(decision.Reason);
            if (decision is { EnterRecovery: false, GenerationId: { } id, GenerationDirectory: { } directory }) return new BootStep(new SystemLaunch(id, directory, BootTarget.Normal), null);
            _target = BootTarget.Rescue(decision.Reason);
            if (LeaveTrial(decision.Reason)) return null;
        }
        return LaunchImage();
    }

    private BootStep? OpenConsole(string reason) => LeaveTrial(reason) ? null : new BootStep(null, reason);

    private BootStep? OpenConsoleAfterFailures() => OpenConsole($"{DescribeFailedBoots()} They count until a system works. 'retry' tries one, with all drivers.");

    // Setup and rescue always use the generation inside the read-only image. Nothing on the machine can change it.
    private BootStep? LaunchImage()
    {
        if (_imageFailures >= MaxImageFailures) return OpenConsole($"The System of the image has failed {_imageFailures} times in a row in the {_target.Name} mode. {_lastImageFailure}{DescribeTarget()}");
        try
        {
            if (_storage == StorageUse.Broken) DetachStorage();
            if (_storage == StorageUse.None)
            {
                _platform.MountTemporaryStorage();
                _storage = StorageUse.Memory;
            }
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "There is no /melody in the memory.");
            return OpenConsole($"The {_target.Name} mode has no /melody: {ex.Message}{DescribeTarget()}");
        }

        if (_generationStore.ImageGenerationId is not { } id || !_generationStore.IsGenerationDirectoryValid(id, _options.RequiredSystemFiles))
            return OpenConsole($"The image has no System for the {_target.Name} mode.{DescribeTarget()}");
        if (_target.Disk is { } disk) SupervisorLog.Info(BootEvents.SetupStarted, $"Starting the setup mode, because '{disk}' has no file system of Melody.");
        else SupervisorLog.Warn(BootEvents.RescueStarted, $"Starting the rescue mode: {_target.Reason}");
        return new BootStep(new SystemLaunch(id, _generationStore.GetGenerationDirectory(id), _target), null);
    }

    private string DescribeTarget() => _target.Disk is { } disk ? $" The disk '{disk}' is not prepared." : $" Before that: {_target.Reason}";

    private GenerationLaunchDecision SelectGeneration()
    {
        try
        {
            return _generationStore.SelectGenerationToLaunch(_options.RequiredSystemFiles);
        }
        catch (Exception ex)
        {
            return new GenerationLaunchDecision(null, null, false, false, EnterRecovery: true, SetStorageBroken(ex));
        }
    }

    // The rescue mode then has its files in the memory.
    private string SetStorageBroken(Exception exception)
    {
        BootstrapLog.Error(exception, "The boot record cannot be read or written.");
        _storage = StorageUse.Broken;
        return $"The disk does not work: {exception.Message}";
    }

    // A copy on trial neither tries again nor waits for somebody: the boot loader starts the other one after any reset.
    private bool LeaveTrial(string reason)
    {
        if (!_onTrial) return false;
        _onTrial = false;
        SupervisorLog.Error(BootEvents.TrialFailed, $"Copy {_config.Copy!.Letter} of the system failed its trial: {reason} Restarting with the other copy.");
        try
        {
            _platform.MountStorageForLog(_config);
        }
        catch (Exception ex)
        {
            SupervisorLog.Error(ex, "The log of this boot cannot be stored.");
        }

        RequestShutdown(RebootCommand.Restart);
        return true;
    }

    // Tells in the log why this copy of the system runs, and how the last trial ended.
    private void ReviewCopy()
    {
        if (_config.Copy is not { } copy) return;
        char other = SystemDiskLayout.GetOtherCopy(copy.Letter);
        switch (copy.Reason)
        {
            case BootCopyReason.Trial:
                BootstrapLog.Info($"Copy {copy.Letter} of the system is on trial.");
                return;
            case BootCopyReason.Fallback:
                BootstrapLog.Error($"Copy {other} of the system was ordered, but it cannot be started: its files are missing or damaged. Copy {copy.Letter} runs.");
                break;
            case BootCopyReason.Only:
                BootstrapLog.Error($"Copy {other} of the system, the default one, cannot be started: its files are missing or damaged. Copy {copy.Letter} runs.");
                break;
            default:
                BootstrapLog.Info($"Copy {copy.Letter} of the system runs.");
                break;
        }

        string folder = _generationStore.RootDirectory;
        if (SystemTrial.Load(folder) is not { Failed: false } trial) return;
        if (trial.Copy == copy.Letter)
        {
            // It was confirmed, and the power went before the file was deleted.
            if (copy.Reason == BootCopyReason.Default) SystemTrial.Delete(folder);
            return;
        }

        SupervisorLog.Error(BootEvents.TrialFailed, $"Copy {trial.Copy} of the system, with generation '{trial.Generation ?? "unknown"}', did not pass its trial of {trial.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC. Copy {copy.Letter} runs again.");
        (trial with { Failed = true }).Save(folder);
    }

    // A machine that restarts by itself after each failure would never show what is wrong. A trial restarts only once, and it can be
    // the way out: the failures before it are those of the other copy.
    private bool HasFailed(int boots) => !_failedBootsForgotten && !_onTrial && Math.Max(_platform.PreviousPanics, _unfinishedBoots) >= boots;

    private string DescribeFailedBoots() => _platform.PreviousPanics >= _unfinishedBoots
        ? $"The last {_platform.PreviousPanics} boots ended with a kernel panic."
        : $"The last {_unfinishedBoots} boots ended before the system worked: the kernel or PID 1 did not go on, or the power was cut.";

    // The next boot has to know when this one ends by a hang, or by a panic that the firmware cannot store.
    private void BeginBoot()
    {
        if (_isCounted) return;
        try
        {
            _unfinishedBoots = _generationStore.BeginBoot();
            _isCounted = true;
        }
        catch (Exception ex)
        {
            // It can start, and that matters more.
            BootstrapLog.Error(ex, "This boot is not counted. If the kernel hangs in each one, the machine restarts for ever.");
        }
    }

    // Somebody can use the machine now, or ends it, so it can be switched off at any time.
    private void EndBoot()
    {
        if (!_isCounted) return;
        _isCounted = false;
        try
        {
            _generationStore.EndBoot(_unfinishedBoots);
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "This boot counts as one that has failed.");
        }
    }

    private bool InitializeKernel()
    {
        if (_earlyInitReport is not null) return true;
        try
        {
            EarlySystemInitReport early = _platform.InitializeEarlySystem(_config);
            BootstrapLog.Info(BootEvents.EarlySystemReady, $"Kernel release='{early.KernelFeatures.KernelRelease}' landlock_abi={early.KernelFeatures.LandlockAbiVersion} seccomp={early.KernelFeatures.SeccompSupported} io_uring={early.KernelFeatures.IoUringSupported} entropy={early.EntropyReady} lo={early.LoopbackUp}");
            foreach (string warning in early.Warnings)
            {
                BootstrapLog.Warn(warning);
            }

            if (early.Mounts.Any(static m => !m.Succeeded))
            {
                // open_tree would otherwise clone an ordinary directory backed by the initramfs.
                BootstrapLog.Error("Required early filesystems are unavailable.");
                return false;
            }

            _earlyInitReport = early;
            return true;
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "The kernel cannot be set up.");
            return false;
        }
    }

    private bool EnterRoot()
    {
        if (_rootEntered) return true;
        try
        {
            if (_deviceManagerReport is null)
            {
                _deviceManagerReport = _platform.InitializeDeviceManager(_options.BootModulesListPath);
                BootstrapLog.Info(BootEvents.DevicesReady, $"DeviceManager ready: waves={_deviceManagerReport.ColdplugWaves} modaliases={_deviceManagerReport.ModaliasScanned} modules_loaded={_deviceManagerReport.ModulesLoaded} modules_failed={_deviceManagerReport.ModulesFailed} dev_nodes={_deviceManagerReport.NodesConfigured} symlinks={_deviceManagerReport.SymlinksEnsured} hotplug={_deviceManagerReport.UeventSubscribed}");
                foreach (string warning in _deviceManagerReport.Warnings)
                {
                    DevicesLog.Warn(warning);
                }
            }

            _rootEntered = _platform.EnterSystemRoot(_config);
            if (_rootEntered) BootstrapLog.Info(BootEvents.RootEntered, "Entered the read-only system root.");
            else BootstrapLog.Error("The read-only system root is unavailable.");
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "The system root cannot be entered.");
        }

        return _rootEntered;
    }

    private StorageResult MountStorage()
    {
        if (_storage == StorageUse.Disk) return StorageResult.Mounted;
        try
        {
            if (_storage != StorageUse.None) DetachStorage();
            StorageResult result = _platform.MountPersistentStorage(_config);
            if (result.State != StorageState.Mounted) return result;
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "Mounting /melody failed.");
            return StorageResult.Failed($"/melody cannot be mounted: {ex.Message}");
        }

        _storage = StorageUse.Disk;
        BootstrapLog.Info(BootEvents.StorageMounted, "Mounted /melody.");
        try
        {
            ReviewCopy();
        }
        catch (Exception ex)
        {
            // Only the log is poorer. The storage works.
            BootstrapLog.Error(ex, "The last trial of a copy of the system cannot be read or closed.");
        }

        _platform.CopyKernelLog();
        return StorageResult.Mounted;
    }

    private void DetachStorage()
    {
        _platform.DetachStorage();
        _storage = StorageUse.None;
        _isCounted = false;
    }

    private async Task SuperviseAsync(SystemLaunch launch, CancellationToken cancellationToken)
    {
        string generationId = launch.GenerationId;
        bool isNormal = launch.Target.IsNormal, endsMachine = false;
        ISystemProcessHandle? process = null;

        // How long PID 1 has watched. When the whole machine stands still, such as a VM whose PC sleeps, PID 1 can go on before Stage 2,
        // which had no time either.
        TimeSpan now = TimeSpan.Zero;
        TimeSpan? confirmed = null;
        try
        {
            process = _platform.LaunchSystem(launch, _config);
            Volatile.Write(ref _activeGenerationId, generationId);
            SupervisorLog.Info(BootEvents.SystemStarted, $"Spawned Stage 2 generation '{generationId}' (pid={process.Pid}); awaiting readiness within {_config.GraceSeconds}s.");

            TimeSpan lastCopy = now;
            TimeSpan? lastMessage = null;
            bool ranWell = false;
            long round = _options.TimeProvider.GetTimestamp();
            while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
            {
                _platform.FeedWatchdog();
                ReapOrphans();

                // First whether it has ended: all that it said before is then in the socket.
                bool hasEnded = process.TryPollExit(out int exitCode);
                long lastRound = round;
                round = _options.TimeProvider.GetTimestamp();
                TimeSpan elapsed = _options.TimeProvider.GetElapsedTime(lastRound, round);
                now += elapsed < MaxRound ? elapsed : MaxRound;
                for (int i = 0; i < MaxMessages && process.TryReceive(out SystemMessage message); i++)
                {
                    lastMessage = now;
                    switch (message.Kind)
                    {
                        case SystemMessageKind.Ready:
                            Confirm(message);
                            break;

                        case SystemMessageKind.Restart:
                            SupervisorLog.Info($"Stage 2 generation '{generationId}' has stopped everything and asks for {(message.Generation is { } wanted ? $"generation '{wanted}'" : "the normal system")}.");
                            await StopAndCleanupAsync().ConfigureAwait(false);
                            if (isNormal) PrepareNext(generationId, message.Generation ?? generationId);
                            else LeaveTarget(message.Generation);
                            return;

                        case SystemMessageKind.Reboot or SystemMessageKind.PowerOff:
                            SupervisorLog.Info($"Stage 2 generation '{generationId}' has stopped everything and asks for: {message.ToString()}.");
                            if (EndsRow()) ForgetFailures();
                            RequestShutdown(message.Kind == SystemMessageKind.Reboot ? RebootCommand.Restart : RebootCommand.PowerOff);
                            return;
                    }
                }

                bool isHanging = !hasEnded && lastMessage is { } last && now - last >= _options.AliveTimeout;
                string? failure =
                    hasEnded ? $"Generation '{generationId}' {(confirmed is null ? "exited before readiness" : "exited unexpectedly")} (exitCode={exitCode})."
                    : isHanging ? $"Generation '{generationId}' has said nothing for {_options.AliveTimeout.TotalSeconds:0} s."
                    : confirmed is null && now >= _config.GracePeriod ? $"Generation '{generationId}' was not ready within {_config.GraceSeconds} s."
                    : null;
                if (failure is not null)
                {
                    SupervisorLog.Error(BootEvents.SystemFailed, failure);
                    if (isHanging) await AbortAsync(process).ConfigureAwait(false);
                    RecordFailure(launch, failure);
                    return;
                }

                if (confirmed is { } since && !ranWell && now - since >= _options.HealthyAfter)
                {
                    ranWell = true;
                    if (isNormal) ForgetFailures();
                    else _imageFailures = 0;
                }

                // Until then, nobody knows whether something stores the log.
                if (confirmed is null && now - lastCopy >= _options.KernelLogCopyInterval)
                {
                    _platform.CopyKernelLog();
                    lastCopy = now;
                }

                await Task.Delay(_options.SupervisionPollInterval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            // Clean shutdown requested while Stage 2 was healthy.
            if (EndsRow() && !process.TryPollExit(out _)) ForgetFailures();
            SupervisorLog.Info($"Stopping Stage 2 generation '{generationId}' for shutdown...");
            endsMachine = true;

            // Somebody who ends the rescue mode has seen what is wrong, and gets the normal system at the next start.
            bool EndsRow() => !isNormal || (confirmed is not null && !ranWell);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            string reason = $"Failed to launch generation '{generationId}': {ex.Message}";
            SupervisorLog.Error(BootEvents.SystemFailed, ex, reason);
            RecordFailure(launch, reason);
        }
        finally
        {
            await StopAndCleanupAsync().ConfigureAwait(false);
        }

        void Confirm(SystemMessage ready)
        {
            if (confirmed is not null || ready.Generation != generationId) return;
            confirmed = now;
            if (!isNormal)
            {
                // That it can help says nothing about the normal system.
                EndBoot();
                SupervisorLog.Info(BootEvents.SystemReady, $"The {launch.Target.Name} mode works.");
                return;
            }

            _generationStore.ConfirmActiveGeneration(generationId);
            // The earlier panics no longer count, although the crash service has not erased their logs yet.
            _failedBootsForgotten = true;
            _unfinishedBoots = 0;
            _isCounted = false;
            ConfirmImage();
            SupervisorLog.Info(BootEvents.SystemReady, $"Confirmed active generation '{generationId}' durably.");
        }

        async Task StopAndCleanupAsync()
        {
            if (process is null) return;
            using ISystemProcessHandle handle = process;
            process = null; // Stop exactly once.
            Volatile.Write(ref _activeGenerationId, null);
            try
            {
                // Stage 2 tells its services whether the machine ends, or only itself.
                SystemMessageKind reason = _shutdownRequested == 0 ? SystemMessageKind.Stop : _requestedShutdownCommand == RebootCommand.Restart ? SystemMessageKind.Reboot : SystemMessageKind.PowerOff;
                await WaitAsync(Task.Run(() => handle.StopAndCleanup(reason)), feedFor: _options.StopTimeout).ConfigureAwait(false);

                // When a person ends the machine before Stage 2 could confirm this boot, it says at its end whether everything worked.
                while (endsMachine && isNormal && confirmed is null && handle.TryReceive(out SystemMessage message))
                {
                    if (message.Kind == SystemMessageKind.Ready) Confirm(message);
                    if (confirmed is not null) ForgetFailures();
                }
            }
            catch (Exception ex)
            {
                // A cleanup fault is not a launch failure and must never escape PID 1's supervision loop.
                SupervisorLog.Warn($"Incomplete cleanup of generation '{generationId}': {ex.Message}");
            }

            _platform.CopyKernelLog();
            ReapOrphans();
        }
    }

    private void RecordFailure(SystemLaunch launch, string reason)
    {
        if (LeaveTrial(reason)) return;
        if (!launch.Target.IsNormal)
        {
            _imageFailures++;
            _lastImageFailure = reason;
            return;
        }

        try
        {
            _generationStore.RecordLaunchFailure(launch.GenerationId, reason);
        }
        catch (Exception ex)
        {
            // Without the record, the same generation would start for ever.
            _target = BootTarget.Rescue($"{reason} {SetStorageBroken(ex)}");
        }
    }

    // The setup or the rescue mode has ended because it was asked to. Without a generation, PID 1 chooses again as at the start of the machine.
    private void LeaveTarget(string? next)
    {
        if (next is null)
        {
            ForgetFailures();
        }
        else
        {
            if (!TryStartNext(next))
            {
                SupervisorLog.Warn($"Generation '{next}' cannot start, so the {_target.Name} mode goes on: it is not there, or not complete.");
                return;
            }
        }

        _hasPrepared = _target.Disk is not null;
        ReturnToNormal(next);
    }

    // Without a generation, PID 1 chooses one, and the earlier failures do not count.
    private void ReturnToNormal(string? generation)
    {
        _target = BootTarget.Normal;
        _imageFailures = 0;
        _failedBootsForgotten = true;
        EndBoot();
        if (_storage == StorageUse.Disk) return;

        // The next step looks at the disk again.
        if (_storage == StorageUse.Memory) _storage = StorageUse.Broken;
        _request = new NormalRequest(generation);
    }

    private bool TryStartNext(string generation)
    {
        try
        {
            // It may have been added just now, together with its framework.
            _platform.ShowAddedFrameworks();
            return _generationStore.TryStartNext(generation, _options.RequiredSystemFiles);
        }
        catch (Exception ex)
        {
            SupervisorLog.Error(ex, $"Generation '{generation}' cannot be chosen.");
            return false;
        }
    }

    // Stage 2 has ended because it was asked to. Whatever goes wrong here is no failure of its generation, which can start again.
    private void PrepareNext(string current, string next)
    {
        if (!TryStartNext(next)) SupervisorLog.Warn($"Generation '{next}' cannot start, so generation '{current}' starts again: it is not there, or not complete.");
    }

    // It writes a crash report meanwhile.
    private async Task AbortAsync(ISystemProcessHandle process)
    {
        process.Abort();
        for (long start = Environment.TickCount64; !process.TryPollExit(out _) && Environment.TickCount64 - start < _options.AbortTimeout.TotalMilliseconds;)
        {
            _platform.FeedWatchdog();
            await Task.Delay(_options.SupervisionPollInterval).ConfigureAwait(false);
        }
    }

    // Only failures in a row count. Otherwise a machine that runs for years would stop in the rescue mode one day.
    private void ForgetFailures()
    {
        try
        {
            if (_generationStore.ForgetFailures()) SupervisorLog.Info("The earlier failures of this generation do not count any more.");
        }
        catch (Exception ex)
        {
            // It can start, and that matters more.
            SupervisorLog.Error(ex, "The earlier failures of this generation still count.");
        }
    }

    // After the generation: a power cut between both leaves the other copy as the default one, and it works.
    private void ConfirmImage()
    {
        _onTrial = false;
        if (_imageConfirmed) return;
        try
        {
            _platform.ConfirmImage(_config);
            _imageConfirmed = true;
        }
        catch (Exception ex)
        {
            // System runs, so the machine is useful. The next start uses the default copy.
            BootstrapLog.Error(ex, "The image of this boot works, but this cannot be stored.");
        }
    }

    // First to the previous generation of this image, then to the other copy of the system.
    private (RescueAction? Next, string Message) RollBack()
    {
        if (_storage == StorageUse.Disk && _generationStore.TryForceRollback(_options.RequiredSystemFiles)) return (RescueAction.GenerationSelected, "The previous generation starts.");
        // Until confirmation is attempted, a reset alone leaves the trial, even without the disk or the firmware variables.
        if (_onTrial) return (RescueAction.Reboot, $"Copy {SystemDiskLayout.GetOtherCopy(_config.Copy!.Letter)} of the system is the default one. Restarting the machine.");
        (bool ordered, string message) = _platform.OrderOtherCopy(_config);
        return ordered ? (RescueAction.Reboot, $"{message} Restarting the machine.") : (null, $"There is no previous generation. {message}");
    }

    /// <returns><see langword="false"/> when the machine ends, or when nobody can type any more.</returns>
    private async Task<bool> OpenConsoleAsync(string reason, CancellationToken cancellationToken)
    {
        ConsoleLog.Warn(BootEvents.ConsoleOpened, $"Opening the console of PID 1: {reason}");
        await LoadConsoleDriversAsync().ConfigureAwait(false);
        var console = new RescueConsole(_consoleInput, _consoleOutput, BuildStatusReport, RollBack, _platform.DescribeLog)
        {
            // Somebody may switch the machine off here.
            BeforeInput = () =>
            {
                EndBoot();
                _platform.CopyKernelLog();
            },
            // A keyboard can be plugged in now. After panics, the drivers may be what brings the kernel down.
            WaitForInput = read => WaitAsync(read, whileWaiting: _deviceManagerReport is null ? null : PollDevices),
        };
        RescueAction action;
        try
        {
            action = await console.RunAsync(reason, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            ConsoleLog.Error(ex, "The console of PID 1 cannot be read or written.");
            return false;
        }

        if (action == RescueAction.Exit) return false;

        // Whoever leaves the console has seen what is wrong.
        if (action != RescueAction.GenerationSelected) ForgetFailures();
        if (action is RescueAction.Reboot or RescueAction.PowerOff)
        {
            RequestShutdown(action == RescueAction.Reboot ? RebootCommand.Restart : RebootCommand.PowerOff);
            return false;
        }

        // The boot loads drivers too.
        await WaitAsync(Task.WhenAny(_driverWork, Task.Delay(_options.ConsoleDriverTimeout, CancellationToken.None))).ConfigureAwait(false);
        _hasPrepared = false;
        ReturnToNormal(null);
        return true;
    }

    private void PollDevices()
    {
        if (_driverWork.IsCompleted) _driverWork = Task.Run(Poll);

        void Poll()
        {
            try
            {
                _platform.PollHotplugEvents();
            }
            catch (Exception ex)
            {
                if (ex.Message == _driverProblem) return;
                _driverProblem = ex.Message;
                DevicesLog.Warn($"The console does not find new devices: {ex.Message}");
            }
        }
    }

    private async Task LoadConsoleDriversAsync()
    {
        // The console of the last boot had them, and that boot has failed too.
        if (HasFailed(MaxFailedBoots + 2))
        {
            ConsoleLog.Warn("One of the drivers for the console may be what brings the kernel down, so none is loaded: only a serial port or a built-in keyboard works.");
            return;
        }

        try
        {
            // One that hangs costs the keyboard or the screen, not the console.
            _driverWork = Task.Run(_platform.LoadConsoleDrivers);
            await WaitAsync(_driverWork.WaitAsync(_options.ConsoleDriverTimeout)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConsoleLog.Warn($"The drivers for the console are not loaded: {ex.Message}");
        }
    }

    // Every wait of PID 1 for something that can take long. It feeds the watchdog and copies the kernel log on this same control flow,
    // so the copies never run concurrently with a shutdown.
    private async Task<T> WaitAsync<T>(Task<T> operation, Action? whileWaiting = null)
    {
        await WaitAsync((Task)operation, whileWaiting: whileWaiting).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    // With feedFor, an operation that never ends leads to a reset by the watchdog.
    private async Task WaitAsync(Task operation, TimeSpan? feedFor = null, Action? whileWaiting = null)
    {
        TimeSpan copyInterval = _options.KernelLogCopyInterval;
        TimeSpan interval = copyInterval < WaitInterval ? copyInterval : WaitInterval;
        long start = Environment.TickCount64, lastCopy = start;
        _platform.FeedWatchdog();
        while (await Task.WhenAny(operation, Task.Delay(interval)).ConfigureAwait(false) != operation)
        {
            if (feedFor is { } limit && Environment.TickCount64 - start >= limit.TotalMilliseconds)
            {
                SupervisorLog.Error($"Stage 2 does not end within {limit.TotalSeconds:0} s. PID 1 does not feed the watchdog any more, so that it resets the machine.");
                _platform.CopyKernelLog();
                break;
            }

            _platform.FeedWatchdog();
            whileWaiting?.Invoke();
            if (Environment.TickCount64 - lastCopy < copyInterval.TotalMilliseconds) continue;
            _platform.CopyKernelLog();
            lastCopy = Environment.TickCount64;
        }

        await operation.ConfigureAwait(false);
    }

    private string BuildStatusReport()
    {
        BootRecord record = _generationStore.LoadBootRecord(out bool corrupted);
        var sb = new StringBuilder();
        sb.AppendLine($"Mode: {_config.Mode} (prebuilt={_config.Prebuilt}, dev_channel={_config.DevChannelEnabled}, grace={_config.GraceSeconds}s)");
        if (_config.Copy is { } copy) sb.AppendLine($"Copy of the system:   {copy.Letter} ({copy.Reason})");
        sb.AppendLine($"Target:               {_target.Name ?? "normal"} (failures={_imageFailures}/{MaxImageFailures})");
        if (_target.Reason is { } reason) sb.AppendLine($"Reason:               {reason}");
        sb.AppendLine($"/melody:              {_storage switch { StorageUse.Disk => "mounted", StorageUse.Memory => "in the memory", _ => "not mounted" }}");
        sb.AppendLine($"BootRecord corrupted: {corrupted}");
        sb.AppendLine($"Confirmed generation: {record.ConfirmedGenerationId ?? "(none)"} (failures={record.ConfirmedFailures})");
        sb.AppendLine($"Pending generation:   {record.PendingGenerationId ?? "(none)"} (attempts={record.PendingAttempts}/{_generationStore.MaxAttempts})");
        sb.AppendLine($"Previous generation:  {record.PreviousGenerationId ?? "(none)"}");
        sb.AppendLine($"Image generation:     {_generationStore.ImageGenerationId ?? "(none)"}");
        sb.AppendLine($"Last failure:         {record.LastFailureReason ?? "(none)"}");
        sb.AppendLine($"Reaped orphans:       {TotalReapedChildren}");
        if (_deviceManagerReport is not null)
        {
            sb.AppendLine($"DeviceManager:        waves={_deviceManagerReport.ColdplugWaves} loaded={_deviceManagerReport.ModulesLoaded} failed={_deviceManagerReport.ModulesFailed} dev_nodes={_deviceManagerReport.NodesConfigured} hotplug={_deviceManagerReport.UeventSubscribed}");
        }
        if (_earlyInitReport is not null)
        {
            sb.AppendLine($"Kernel: {_earlyInitReport.KernelFeatures.KernelRelease} (landlock_abi={_earlyInitReport.KernelFeatures.LandlockAbiVersion}, seccomp={_earlyInitReport.KernelFeatures.SeccompSupported})");
        }

        return sb.ToString().TrimEnd();
    }

    private void ReapOrphans()
    {
        int count = _platform.ReapOrphanedChildren();
        if (count > 0)
        {
            Interlocked.Add(ref _totalReapedChildren, count);
        }
    }

    /// <summary>What starts next: System, or the console with its reason.</summary>
    private sealed record BootStep(SystemLaunch? Launch, string? ConsoleReason);

    private readonly record struct NormalRequest(string? Generation);

    private enum StorageUse
    {
        /// <summary>Nothing is mounted on <c>/melody</c>.</summary>
        None,

        /// <summary>What the configuration asks for: a disk, or a tmpfs without one.</summary>
        Disk,

        /// <summary>An empty tmpfs, because the disk cannot be used.</summary>
        Memory,

        /// <summary>Something is mounted that has to go, before anything uses <c>/melody</c> again.</summary>
        Broken,
    }
}
