// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux.Process;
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

    private readonly BootConfig _config;
    private readonly GenerationStore _generationStore;
    private readonly IBootstrapPlatform _platform;
    private readonly BoundedRingLogger _logger;
    private readonly TextReader _consoleInput;
    private readonly TextWriter _consoleOutput;
    private readonly BootstrapControllerOptions _options;

    private EarlySystemInitReport? _earlyInitReport;
    private DeviceManagerReport? _deviceManagerReport;
    private bool _rootEntered;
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
        BoundedRingLogger logger,
        TextReader consoleInput,
        TextWriter consoleOutput,
        BootstrapControllerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(generationStore);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(consoleInput);
        ArgumentNullException.ThrowIfNull(consoleOutput);

        _config = config;
        _generationStore = generationStore;
        _platform = platform;
        _logger = logger;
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
        _logger.Info("bootstrap", $"Melody OS Stage 1 PID 1 starting (mode={_config.Mode}, prebuilt={_config.Prebuilt}, grace={_config.GraceSeconds}s, dev_channel={_config.DevChannelEnabled}).");

        // Mount and prepare the generation once, including after a retry from the recovery console.
        bool storageOk = false;
        while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
        {
            if (!storageOk)
            {
                storageOk = MountSystem();
                if (storageOk && _config.CanSelfHostRebuild)
                {
                    await EnsureSourceGenerationBuiltAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (storageOk)
                {
                    _logger.Info("bootstrap", $"Booting prebuilt managed OS generation (mode={_config.Mode}).");
                }
            }

            ReapOrphans();
            if (_deviceManagerReport is not null) PumpHotplugEvents();

            GenerationLaunchDecision decision = storageOk
                ? _generationStore.SelectGenerationToLaunch(_options.RequiredSystemFiles)
                : new GenerationLaunchDecision(null, null, false, false, true, _rootEntered
                    ? "Storage is unavailable; refusing to launch from an unmounted tree."
                    : "The system root is unavailable; staying in the initramfs.");
            _logger.Info("bootstrap", decision.Reason);

            if (decision.EnterRecovery || decision.GenerationId is null || decision.GenerationDirectory is null)
            {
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
                }

                continue;
            }

            await SuperviseGenerationOnceAsync(decision.GenerationId, decision.GenerationDirectory, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    // Only advance after each step succeeds. In particular a retry after the pivot must never
    // initialize devices or mount the OS image again from the new root.
    private bool MountSystem()
    {
        try
        {
            if (_earlyInitReport is null)
            {
                EarlySystemInitReport early = _platform.InitializeEarlySystem(_config);
                _logger.Info(
                    "bootstrap",
                    $"Kernel release='{early.KernelFeatures.KernelRelease}' landlock_abi={early.KernelFeatures.LandlockAbiVersion} seccomp={early.KernelFeatures.SeccompSupported} io_uring={early.KernelFeatures.IoUringSupported} entropy={early.EntropyReady} lo={early.LoopbackUp}");
                foreach (string warning in early.Warnings)
                {
                    _logger.Warn("bootstrap", warning);
                }

                if (early.Mounts.Any(static m => !m.Succeeded))
                {
                    // open_tree would otherwise clone an ordinary directory backed by the initramfs.
                    _logger.Error("bootstrap", "Required early filesystems are unavailable.");
                    return false;
                }

                _earlyInitReport = early;
            }

            if (_deviceManagerReport is null)
            {
                _deviceManagerReport = _platform.InitializeDeviceManager(_options.BootModulesListPath);
                _logger.Info(
                    "bootstrap",
                    $"DeviceManager ready: waves={_deviceManagerReport.ColdplugWaves} modaliases={_deviceManagerReport.ModaliasScanned} modules_loaded={_deviceManagerReport.ModulesLoaded} modules_failed={_deviceManagerReport.ModulesFailed} dev_nodes={_deviceManagerReport.NodesConfigured} symlinks={_deviceManagerReport.SymlinksEnsured} hotplug={_deviceManagerReport.UeventSubscribed}");
                foreach (string warning in _deviceManagerReport.Warnings)
                {
                    _logger.Warn("devices", warning);
                }
            }

            _rootEntered = _rootEntered || _platform.EnterSystemRoot(_config);
            if (!_rootEntered)
            {
                _logger.Error("bootstrap", "The read-only system root is unavailable.");
                return false;
            }

            return _platform.MountPersistentStorage(_config);
        }
        catch (Exception ex)
        {
            _logger.Error("bootstrap", $"Mounting the system failed: {ex.Message}");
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
            _logger.Error("build", $"Failed to compute source identity: {ex.Message}");
            return false;
        }

        if (string.IsNullOrEmpty(sourceIdentity))
        {
            _logger.Warn("build", "No guest source tree found; skipping self-host build.");
            return false;
        }

        BootRecord record = _generationStore.LoadBootRecord(out bool corrupted);
        if (corrupted)
        {
            _logger.Warn("bootstrap", $"Boot record was corrupted ({record.LastFailureReason}); rebuilding from source.");
        }

        bool matchesConfirmed = string.Equals(record.ConfirmedGenerationId, sourceIdentity, StringComparison.Ordinal) &&
                                _generationStore.IsGenerationDirectoryValid(sourceIdentity, _options.RequiredSystemFiles);
        if (matchesConfirmed)
        {
            _logger.Info("build", $"Warm boot: confirmed generation '{sourceIdentity}' matches source identity; skipping build.");
            return true;
        }

        bool matchesPending = string.Equals(record.PendingGenerationId, sourceIdentity, StringComparison.Ordinal) &&
                              _generationStore.IsGenerationDirectoryValid(sourceIdentity, _options.RequiredSystemFiles);
        if (matchesPending)
        {
            _logger.Info("build", $"Pending generation '{sourceIdentity}' is already staged; proceeding to activation.");
            return true;
        }

        _logger.Info("build", $"Building managed OS generation '{sourceIdentity}' via isolated worker...");
        BuildWorkerResult result = await _platform.RunBuildAsync(sourceIdentity, cancellationToken).ConfigureAwait(false);
        ReapOrphans();

        if (!result.Succeeded)
        {
            _logger.Error("build", $"Build of generation '{sourceIdentity}' failed in {result.DurationMs}ms: {SummarizeDiagnostics(result.Diagnostics)}");
            return false;
        }

        _generationStore.RecordPendingGeneration(sourceIdentity);
        _logger.Info("build", $"Generation '{sourceIdentity}' built and staged durably in {result.DurationMs}ms.");
        return true;
    }

    private async Task SuperviseGenerationOnceAsync(string generationId, string generationDirectory, CancellationToken cancellationToken)
    {
        ISystemProcessHandle? process = null;
        try
        {
            process = _platform.LaunchSystem(generationId, generationDirectory, _config);
            Volatile.Write(ref _activeGenerationId, generationId);
            _logger.Info("supervisor", $"Spawned Stage 2 generation '{generationId}' (pid={process.Pid}); awaiting readiness within {_config.GraceSeconds}s.");

            bool ready = await process.WaitForReadinessAsync(_config.GracePeriod, cancellationToken).ConfigureAwait(false);
            ReapOrphans();

            if (!ready || process.TryPollExit(out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string reason = process.TryPollExit(out int earlyCode)
                    ? $"Generation '{generationId}' exited before readiness (exitCode={earlyCode})."
                    : $"Generation '{generationId}' timed out waiting for readiness heartbeat ({_config.GraceSeconds}s).";

                _logger.Error("supervisor", reason);
                _generationStore.RecordLaunchFailure(generationId, reason);
                return;
            }

            _generationStore.ConfirmActiveGeneration(generationId);
            _logger.Info("supervisor", $"Confirmed active generation '{generationId}' durably.");

            // Monitor liveness, reap orphaned children, and pump plug-and-play hotplug uevents until exit or shutdown.
            while (!cancellationToken.IsCancellationRequested && _shutdownRequested == 0)
            {
                ReapOrphans();
                PumpHotplugEvents();

                if (process.TryPollExit(out int exitCode))
                {
                    if (exitCode == RebuildRequestedExitCode)
                    {
                        _logger.Info("supervisor", $"Stage 2 generation '{generationId}' requested live rebuild (exitCode={exitCode}); cleaning up and rebuilding.");
                        StopAndCleanup();
                        if (_config.CanSelfHostRebuild)
                        {
                            await EnsureSourceGenerationBuiltAsync(cancellationToken).ConfigureAwait(false);
                        }

                        return;
                    }

                    string crashReason = $"Stage 2 generation '{generationId}' exited unexpectedly (exitCode={exitCode}).";
                    _logger.Error("supervisor", crashReason);
                    _generationStore.RecordLaunchFailure(generationId, crashReason);
                    return;
                }

                await Task.Delay(_options.SupervisionPollInterval, cancellationToken).ConfigureAwait(false);
            }

            // Clean shutdown requested while Stage 2 was healthy.
            _logger.Info("supervisor", $"Stopping Stage 2 generation '{generationId}' for shutdown...");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            string reason = $"Failed to launch generation '{generationId}': {ex.Message}";
            _logger.Error("supervisor", reason);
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
                _logger.Warn("supervisor", $"Incomplete cleanup of generation '{generationId}': {ex.Message}");
            }
            ReapOrphans();
        }
    }

    private async Task<RecoveryAction> EnterRecoveryConsoleAsync(string reason, CancellationToken cancellationToken)
    {
        _logger.Warn("recovery", $"Entering Stage 1 serial recovery console: {reason}");
        var console = new RecoveryConsole(
            _consoleInput,
            _consoleOutput,
            _logger,
            BuildStatusReport,
            async ct =>
            {
                string? id = _platform.ComputeSourceIdentity(_config);
                if (string.IsNullOrEmpty(id))
                {
                    return (false, "Source directory is missing or empty.");
                }

                BuildWorkerResult res = await _platform.RunBuildAsync(id, ct).ConfigureAwait(false);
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
            _platform.DescribeCrashes);

        return await console.RunAsync(reason, cancellationToken).ConfigureAwait(false);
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

    private void PumpHotplugEvents()
    {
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
