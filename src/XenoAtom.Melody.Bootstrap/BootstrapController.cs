// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Options controlling <see cref="BootstrapController"/> supervision loop behavior.
/// </summary>
public sealed class BootstrapControllerOptions
{
    /// <summary>Gets or sets the Stage 1 boot module list file path.</summary>
    public string BootModulesListPath { get; set; } = ModuleLoader.DefaultBootModulesListPath;

    /// <summary>Gets or sets the required relative files validated inside every generation directory.</summary>
    public IReadOnlyList<string> RequiredSystemFiles { get; set; } =
    [
        "XenoAtom.Melody.System.dll",
        "XenoAtom.Melody.System.runtimeconfig.json",
        "XenoAtom.Melody.System.deps.json",
    ];

    /// <summary>Gets or sets the polling interval while supervising a running Stage 2 process and reaping orphans.</summary>
    public TimeSpan SupervisionPollInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Gets or sets the shutdown command executed when <see cref="BootstrapController.RequestShutdown"/> is triggered
    /// without an explicit command (defaults to <see cref="RebootCommand.PowerOff"/>).
    /// </summary>
    public RebootCommand DefaultShutdownCommand { get; set; } = RebootCommand.PowerOff;
}

/// <summary>
/// Permanent Stage 1 PID 1 orchestration controller implementing early boot initialization,
/// module loading, storage mount, self-hosting source hash check and isolated build,
/// generation-bound readiness confirmation, automatic rollback, orphan reaping, clean shutdown,
/// and immutable serial recovery console fallback.
/// </summary>
public sealed class BootstrapController
{
    /// <summary>Exit code returned by Stage 2 (<c>XenoAtom.Melody.System</c>) to request an in-place live rebuild without crash rollback.</summary>
    public const int RebuildRequestedExitCode = 75;

    // Boots in a row that ended with a kernel panic before the recovery console replaces another attempt.
    private const int MaxFailedBoots = 2;

    private readonly BootConfig _config;
    private readonly GenerationStore _generationStore;
    private readonly IBootstrapPlatform _platform;
    private static readonly Logger BootstrapLog = LogManager.GetLogger("bootstrap");
    private static readonly Logger BuildLog = LogManager.GetLogger("build");
    private static readonly Logger DevicesLog = LogManager.GetLogger("devices");
    private static readonly Logger RecoveryLog = LogManager.GetLogger("recovery");
    private static readonly Logger SupervisorLog = LogManager.GetLogger("supervisor");
    private readonly TextReader _consoleInput;
    private readonly TextWriter _consoleOutput;
    private readonly BootstrapControllerOptions _options;

    private EarlySystemInitReport? _earlyInitReport;
    private DeviceManagerReport? _deviceManagerReport;
    private bool _rootEntered;
    private bool _crashLoopReported;
    private volatile int _shutdownRequested;
    private RebootCommand _requestedShutdownCommand;
    private string? _activeGenerationId;
    private long _totalReapedChildren;
    private long _totalHotplugEvents;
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
    }

    /// <summary>Gets the currently running Stage 2 generation ID, if any.</summary>
    public string? ActiveGenerationId => Volatile.Read(ref _activeGenerationId);

    /// <summary>Gets the total number of orphaned child processes reaped by this controller.</summary>
    public long TotalReapedChildren => Volatile.Read(ref _totalReapedChildren);

    /// <summary>Gets the total number of runtime hotplug uevents processed by this controller.</summary>
    public long TotalHotplugEvents => Volatile.Read(ref _totalHotplugEvents);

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
    /// Runs the full PID 1 bootstrap lifecycle until shutdown is requested or recovery exits.
    /// </summary>
    /// <returns>The exit code (0 on clean shutdown).</returns>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try { return await RunCoreAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return 0; }
        finally
        {
            ReapOrphans();
            _platform.SyncFilesystems();
            if (_shutdownRequested != 0) _platform.ExecuteReboot(_requestedShutdownCommand);
        }
    }

    private async Task<int> RunCoreAsync(CancellationToken cancellationToken)
    {
        BootstrapLog.Info(BootEvents.Starting, $"Melody OS Stage 1 PID 1 starting (mode={_config.Mode}, prebuilt={_config.Prebuilt}, grace={_config.GraceSeconds}s, dev_channel={_config.DevChannelEnabled}).");

        // Mount and prepare the generation once, including after a retry from the recovery console.
        bool storageOk = false, prepareGeneration = false;
        bool recoveryAsked = _config.StartInRecovery;
        while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
        {
            if (!storageOk)
            {
                storageOk = MountSystem();
                prepareGeneration = storageOk;
            }

            ReapOrphans();
            if (_deviceManagerReport is not null) PollServices();

            // Selecting a pending generation spends one of its launch attempts, even if we never launch it.
            GenerationLaunchDecision decision;
            if (IsCrashLoop(MaxFailedBoots))
            {
                _crashLoopReported = true;
                decision = new GenerationLaunchDecision(null, null, false, false, true,
                    $"The last {_platform.PreviousCrashes.Count(static c => c.IsPanic)} boots failed: {_platform.PreviousCrashes.Last(static c => c.IsPanic).Cause}");
            }
            else if (!storageOk)
            {
                decision = new GenerationLaunchDecision(null, null, false, false, true, _rootEntered
                    ? "Storage is unavailable; refusing to launch from an unmounted tree."
                    : "The system root is unavailable; staying in the initramfs.");
            }
            else if (recoveryAsked)
            {
                decision = new GenerationLaunchDecision(null, null, false, false, true, "Asked on the kernel command line.");
            }
            else
            {
                if (prepareGeneration)
                {
                    prepareGeneration = false;
                    if (_config.CanSelfHostRebuild) await EnsureSourceGenerationBuiltAsync(cancellationToken).ConfigureAwait(false);
                    else BootstrapLog.Info($"Booting prebuilt managed OS generation (mode={_config.Mode}).");
                }

                decision = _generationStore.SelectGenerationToLaunch(_options.RequiredSystemFiles);
            }

            BootstrapLog.Info(decision.Reason);

            if (decision.EnterRecovery || decision.GenerationId is null || decision.GenerationDirectory is null)
            {
                // Whatever opened the console, who asked for it has seen it.
                recoveryAsked = false;
                RecoveryAction action = await EnterRecoveryConsoleAsync(decision.Reason, cancellationToken).ConfigureAwait(false);
                if (action == RecoveryAction.Reboot)
                {
                    RequestShutdown(RebootCommand.Restart);
                    break;
                }

                if (action == RecoveryAction.PowerOff)
                {
                    RequestShutdown(RebootCommand.PowerOff);
                    break;
                }

                if (action == RecoveryAction.Exit)
                {
                    break;
                }

                // A successful installation already mounted the operator's disk. Do not mount the
                // configured (possibly missing) device or another tmpfs over it.
                if (action == RecoveryAction.Installed)
                {
                    storageOk = true;
                    SuperviseLogService(start: true);
                }

                if (action is RecoveryAction.Installed or RecoveryAction.GenerationSelected) prepareGeneration = false;

                continue;
            }

            await SuperviseGenerationOnceAsync(decision.GenerationId, decision.GenerationDirectory, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    // A machine that restarts by itself after each failure would never show what is wrong.
    private bool IsCrashLoop(int failedBoots) =>
        !_crashLoopReported && _platform.PreviousCrashes.Count(static c => c.IsPanic) >= failedBoots;

    // Only advance after each step succeeds. In particular a retry after the pivot must never
    // initialize devices or mount the OS image again from the new root.
    private bool MountSystem()
    {
        try
        {
            if (_earlyInitReport is null)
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
            }

            // The boot after two failures stops below, with all devices. That one failed too, so stop before the devices.
            if (IsCrashLoop(MaxFailedBoots + 1)) return false;

            if (_deviceManagerReport is null)
            {
                _deviceManagerReport = _platform.InitializeDeviceManager(_options.BootModulesListPath);
                BootstrapLog.Info(BootEvents.DevicesReady, $"DeviceManager ready: waves={_deviceManagerReport.ColdplugWaves} modaliases={_deviceManagerReport.ModaliasScanned} modules_loaded={_deviceManagerReport.ModulesLoaded} modules_failed={_deviceManagerReport.ModulesFailed} dev_nodes={_deviceManagerReport.NodesConfigured} symlinks={_deviceManagerReport.SymlinksEnsured} hotplug={_deviceManagerReport.UeventSubscribed}");
                foreach (string warning in _deviceManagerReport.Warnings)
                {
                    DevicesLog.Warn(warning);
                }
            }

            bool wasEntered = _rootEntered;
            _rootEntered = _rootEntered || _platform.EnterSystemRoot(_config);
            if (!_rootEntered)
            {
                BootstrapLog.Error("The read-only system root is unavailable.");
                return false;
            }

            if (!wasEntered) BootstrapLog.Info(BootEvents.RootEntered, "Entered the read-only system root.");
            if (!_platform.MountPersistentStorage(_config)) return false;
            BootstrapLog.Info(BootEvents.StorageMounted, "Mounted /melody.");
            SuperviseLogService(start: true);
            return true;
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "Mounting the system failed.");
            return false;
        }
    }

    private async Task<bool> EnsureSourceGenerationBuiltAsync(CancellationToken cancellationToken)
    {
        string? sourceIdentity;
        try
        {
            sourceIdentity = _platform.ComputeSourceIdentity(_config);
        }
        catch (Exception ex)
        {
            BuildLog.Error(ex, "Failed to compute source identity.");
            return false;
        }

        if (string.IsNullOrEmpty(sourceIdentity))
        {
            BuildLog.Warn("No guest source tree found; skipping self-host build.");
            return false;
        }

        BootRecord record = _generationStore.LoadBootRecord(out bool corrupted);
        if (corrupted)
        {
            BootstrapLog.Warn($"Boot record was corrupted ({record.LastFailureReason}); rebuilding from source.");
        }

        bool matchesConfirmed = string.Equals(record.ConfirmedGenerationId, sourceIdentity, StringComparison.Ordinal) &&
                                _generationStore.IsGenerationDirectoryValid(sourceIdentity, _options.RequiredSystemFiles);
        if (matchesConfirmed)
        {
            BuildLog.Info($"Warm boot: confirmed generation '{sourceIdentity}' matches source identity; skipping build.");
            return true;
        }

        bool matchesPending = string.Equals(record.PendingGenerationId, sourceIdentity, StringComparison.Ordinal) &&
                              _generationStore.IsGenerationDirectoryValid(sourceIdentity, _options.RequiredSystemFiles);
        if (matchesPending)
        {
            BuildLog.Info($"Pending generation '{sourceIdentity}' is already staged; proceeding to activation.");
            return true;
        }

        BuildLog.Info($"Building managed OS generation '{sourceIdentity}' via isolated worker...");
        BuildWorkerResult result = await WaitWithLogServiceAsync(_platform.RunBuildAsync(sourceIdentity, cancellationToken)).ConfigureAwait(false);
        ReapOrphans();

        if (!result.Succeeded)
        {
            BuildLog.Error($"Build of generation '{sourceIdentity}' failed in {result.DurationMs}ms: {SummarizeDiagnostics(result.Diagnostics)}");
            return false;
        }

        _generationStore.RecordPendingGeneration(sourceIdentity);
        BuildLog.Info($"Generation '{sourceIdentity}' built and staged durably in {result.DurationMs}ms.");
        return true;
    }

    private async Task SuperviseGenerationOnceAsync(string generationId, string generationDirectory, CancellationToken cancellationToken)
    {
        ISystemProcessHandle? process = null;
        try
        {
            process = _platform.LaunchSystem(generationId, generationDirectory, _config);
            Volatile.Write(ref _activeGenerationId, generationId);
            SupervisorLog.Info(BootEvents.SystemStarted, $"Spawned Stage 2 generation '{generationId}' (pid={process.Pid}); awaiting readiness within {_config.GraceSeconds}s.");

            bool ready = await WaitWithLogServiceAsync(process.WaitForReadinessAsync(_config.GracePeriod, cancellationToken)).ConfigureAwait(false);
            ReapOrphans();

            if (!ready || process.TryPollExit(out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string reason = process.TryPollExit(out int earlyCode)
                    ? $"Generation '{generationId}' exited before readiness (exitCode={earlyCode})."
                    : $"Generation '{generationId}' timed out waiting for readiness heartbeat ({_config.GraceSeconds}s).";

                SupervisorLog.Error(BootEvents.SystemFailed, reason);
                _generationStore.RecordLaunchFailure(generationId, reason);
                return;
            }

            _generationStore.ConfirmActiveGeneration(generationId);
            _platform.ConfirmBoot();
            SupervisorLog.Info(BootEvents.SystemReady, $"Confirmed active generation '{generationId}' durably.");

            // Monitor liveness, reap orphaned children, and pump plug-and-play hotplug uevents until exit or shutdown.
            while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
            {
                ReapOrphans();
                PollServices();

                if (process.TryPollExit(out int exitCode))
                {
                    if (exitCode == RebuildRequestedExitCode)
                    {
                        SupervisorLog.Info($"Stage 2 generation '{generationId}' requested live rebuild (exitCode={exitCode}); cleaning up and rebuilding.");
                        StopAndCleanup();
                        if (_config.CanSelfHostRebuild)
                        {
                            await EnsureSourceGenerationBuiltAsync(cancellationToken).ConfigureAwait(false);
                        }

                        return;
                    }

                    string crashReason = $"Stage 2 generation '{generationId}' exited unexpectedly (exitCode={exitCode}).";
                    SupervisorLog.Error(BootEvents.SystemFailed, crashReason);
                    _generationStore.RecordLaunchFailure(generationId, crashReason);
                    return;
                }

                await Task.Delay(_options.SupervisionPollInterval, cancellationToken).ConfigureAwait(false);
            }

            // Clean shutdown requested while Stage 2 was healthy.
            SupervisorLog.Info($"Stopping Stage 2 generation '{generationId}' for shutdown...");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            string reason = $"Failed to launch generation '{generationId}': {ex.Message}";
            SupervisorLog.Error(BootEvents.SystemFailed, ex, reason);
            _generationStore.RecordLaunchFailure(generationId, reason);
        }
        finally
        {
            StopAndCleanup();
        }

        void StopAndCleanup()
        {
            if (process is null) return;
            var handle = process;
            process = null; // Stop exactly once, including before a rebuild starts a worker.
            Volatile.Write(ref _activeGenerationId, null);
            try
            {
                using (handle) handle.StopAndCleanup();
            }
            catch (Exception ex)
            {
                // A cleanup fault is not a launch failure and must never escape PID 1's supervision loop.
                SupervisorLog.Warn($"Incomplete cleanup of generation '{generationId}': {ex.Message}");
            }
            ReapOrphans();
        }
    }

    private async Task<RecoveryAction> EnterRecoveryConsoleAsync(string reason, CancellationToken cancellationToken)
    {
        RecoveryLog.Warn(BootEvents.RecoveryEntered, $"Entering Stage 1 serial recovery console: {reason}");
        var console = new RecoveryConsole(
            _consoleInput,
            _consoleOutput,
            BuildStatusReport,
            async ct =>
            {
                string? id = _platform.ComputeSourceIdentity(_config);
                if (string.IsNullOrEmpty(id))
                {
                    return (false, "Source directory is missing or empty.");
                }

                BuildWorkerResult res = await WaitWithLogServiceAsync(_platform.RunBuildAsync(id, ct)).ConfigureAwait(false);
                if (!res.Succeeded)
                {
                    return (false, $"Rebuild failed ({res.DurationMs}ms): {SummarizeDiagnostics(res.Diagnostics)}");
                }

                _generationStore.RecordPendingGeneration(id);
                return (true, $"Built and staged generation '{id}' in {res.DurationMs}ms.");
            },
            () =>
            {
                bool ok = _generationStore.TryForceRollback(_options.RequiredSystemFiles);
                return ok
                    ? (true, "Rolled back boot record to previous known-good generation.")
                    : (false, "No valid previous generation is available for rollback.");
            },
            _platform.DescribeBlockDevices,
            _platform.InstallToDiskAsync,
            _platform.DescribeCrashes,
            _platform.DescribeLog)
        {
            WaitForInput = WaitWithLogServiceAsync,
        };

        return await console.RunAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    // Poll on this same control flow, never concurrently with a query, installation or shutdown.
    private async Task<T> WaitWithLogServiceAsync<T>(Task<T> operation)
    {
        while (!operation.IsCompleted)
        {
            if (await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false) == operation) break;
            SuperviseLogService();
        }

        return await operation.ConfigureAwait(false);
    }

    private string BuildStatusReport()
    {
        BootRecord record = _generationStore.LoadBootRecord(out bool corrupted);
        var sb = new StringBuilder();
        sb.AppendLine($"Mode: {_config.Mode} (prebuilt={_config.Prebuilt}, dev_channel={_config.DevChannelEnabled}, grace={_config.GraceSeconds}s)");
        sb.AppendLine($"BootRecord corrupted: {corrupted}");
        sb.AppendLine($"Confirmed generation: {record.ConfirmedGenerationId ?? "(none)"} (failures={record.ConfirmedFailures})");
        sb.AppendLine($"Pending generation:   {record.PendingGenerationId ?? "(none)"} (attempts={record.PendingAttempts}/{record.MaxAttempts})");
        sb.AppendLine($"Previous generation:  {record.PreviousGenerationId ?? "(none)"}");
        sb.AppendLine($"Last failure:         {record.LastFailureReason ?? "(none)"}");
        sb.AppendLine($"Reaped orphans:       {TotalReapedChildren}");
        sb.AppendLine($"Hotplug uevents:      {TotalHotplugEvents}");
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

    // A failure here is neither a failed mount nor a failed launch of Stage 2.
    internal void SuperviseLogService(bool start = false)
    {
        try
        {
            if (start) _platform.StartLogService();
            else _platform.PollLogService();
        }
        catch (Exception ex)
        {
            BootstrapLog.Error(ex, "Cannot supervise the log service.");
        }
    }

    private void PollServices()
    {
        SuperviseLogService();
        int count = _platform.PollHotplugEvents();
        if (count > 0)
        {
            Interlocked.Add(ref _totalHotplugEvents, count);
        }
    }

    private static string SummarizeDiagnostics(string diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics))
        {
            return "(no output)";
        }

        string trimmed = diagnostics.Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[^512..];
    }
}
