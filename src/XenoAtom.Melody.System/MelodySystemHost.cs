// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Graphics.Vulkan;
using XenoAtom.Melody.Input;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Configuration options for <see cref="MelodySystemHost"/>.
/// </summary>
public sealed class MelodySystemHostOptions
{
    /// <summary>Gets or sets the boot configuration (defaults to parsing <c>/proc/cmdline</c> + environment overrides).</summary>
    public BootConfig? BootConfig { get; set; }

    /// <summary>Gets or sets the active OS generation ID (defaults to <c>MELODY_GENERATION</c> env var or <c>"gen-dev"</c>).</summary>
    public string? GenerationId { get; set; }

    /// <summary>Gets or sets what is called once, after the first frame, when the broker, the display and the input work. When it fails, the host does not start.</summary>
    public Action? OnReady { get; set; }

    /// <summary>Gets or sets the supervisor-owned policy catalog path (defaults to <c>/melody/config/policy.json</c>).</summary>
    public string? PolicyFilePath { get; set; } = DefaultPolicyFactory.DefaultPolicyPath;

    /// <summary>Gets or sets the guest source tree root directory for <c>guest_sync</c> (defaults to <c>/melody/src</c>).</summary>
    public string SourceRootDirectory { get; set; } = "/melody/src";

    /// <summary>Gets or sets the Linux virtio-serial device path for <see cref="GuestDevChannelHost"/>.</summary>
    public string DevChannelDevicePath { get; set; } = GuestDevChannelHostOptions.DefaultVirtioPortPath;

    /// <summary>Gets or sets an optional injected dev-channel stream (used for host integration testing).</summary>
    public Stream? DevChannelStream { get; set; }

    /// <summary>Gets or sets display swapchain creation options.</summary>
    public DisplaySwapchainOptions? SwapchainOptions { get; set; }

    /// <summary>Gets or sets an optional pre-created <see cref="IDisplaySwapchain"/> (overrides <see cref="DisplaySwapchainFactory"/>).</summary>
    public IDisplaySwapchain? SwapchainOverride { get; set; }

    /// <summary>Gets or sets whether to attach Linux <c>UeventMonitor</c> and <c>/dev/input/event*</c> readers (defaults to Linux runtime).</summary>
    public bool EnableLinuxInputDevices { get; set; } = LinuxRuntimeInfo.IsSupportedLinuxTarget;

    /// <summary>Gets or sets whether to log what Landlock refuses to confined components with <see cref="LandlockDenialLog"/> (requires root on Linux 7.3).</summary>
    public bool LogLandlockDenials { get; set; }

    /// <summary>Gets or sets whether to automatically run startup SDK self-test and confined demo verification in the background.</summary>
    public bool RunStartupVerification { get; set; }

    /// <summary>Gets or sets whether activating the REBUILD button or <c>guest_rebuild(restartAfterBuild: true)</c> initiates clean rebuild exit.</summary>
    public bool ExitOnRebuildRequest { get; set; } = true;

    /// <summary>Gets or sets the target interval between render/input loop frames (default 33 ms / ~30 FPS).</summary>
    public TimeSpan FrameInterval { get; set; } = TimeSpan.FromMilliseconds(33);

    /// <summary>Gets or sets an optional frame limit after which the run loop exits cleanly (useful in deterministic tests).</summary>
    public int? MaxFrames { get; set; }

    /// <summary>Gets or sets an optional custom <see cref="DotNetSelfTestService"/>.</summary>
    public DotNetSelfTestService? SelfTestService { get; set; }

    /// <summary>Gets or sets optional configuration for <see cref="DemoAppLauncher"/>.</summary>
    public DemoAppLauncherOptions? DemoAppOptions { get; set; }

    /// <summary>Gets or sets whether the demo app keeps running after its verification, to show its frames on the dashboard.</summary>
    public bool ShowDemoApp { get; set; }

    /// <summary>
    /// Gets or sets how <c>guest_logs</c> gets the messages of a boot: the boot (0 for this one, -1 for the one before), whether to leave
    /// out the messages below a warning, and the maximum number of messages.
    /// </summary>
    public Func<int, bool, int, CancellationToken, Task<string>>? LogQuery { get; set; }

    /// <summary>Gets or sets an optional custom <c>guest_rebuild</c> executor callback.</summary>
    public Func<string?, bool, CancellationToken, Task<GuestRebuildResult>>? RebuildExecutor { get; set; }

    /// <summary>
    /// Gets or sets how <c>update</c> writes the other copy of the system: the disk with the new version, and the kernel parameters to
    /// add. After a success, the host ends with <see cref="SystemEnd.Reboot"/>.
    /// </summary>
    public Func<string, string?, CancellationToken, Task<GuestUpdateResult>>? UpdateExecutor { get; set; }
}

/// <summary>
/// Stage 2 CoreCLR Melody OS host orchestrating the <see cref="CapabilityBroker"/>, display swapchain
/// (<see cref="DisplaySwapchainFactory"/> + <see cref="MelodyDiagnosticRenderer"/>), input hotplug
/// (<see cref="UeventMonitor"/> + <see cref="InputManager"/>),
/// <see cref="GuestDevChannelHost"/> telemetry/sync/rebuild server, <see cref="DotNetSelfTestService"/>,
/// confined <see cref="DemoAppLauncher"/>, and deterministic teardown (stopping children and dropping DRM master).
/// </summary>
public sealed class MelodySystemHost : IDisposable, IAsyncDisposable
{
    // The environment variable with the generation that PID 1 has started.
    private const string GenerationVariable = "MELODY_GENERATION";

    private const ushort KeyF5 = 63;

    private readonly MelodySystemHostOptions _options;
    private static readonly Logger DevChannelLog = LogManager.GetLogger("dev-channel");
    private static readonly Logger DisplayLog = LogManager.GetLogger("display");
    private static readonly Logger InputLog = LogManager.GetLogger("input");
    private static readonly Logger LandlockLog = LogManager.GetLogger("landlock");
    private static readonly Logger SelftestLog = LogManager.GetLogger("selftest");
    private static readonly Logger Log = LogManager.GetLogger("system");
    private readonly BootConfig _bootConfig;
    private readonly string _generationId;
    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<MelodyInputEvent> _injectedInput = new();
    private readonly List<MelodyInputEvent> _frameInputScratch = new(32);

    private readonly CapabilityBroker _broker;
    private readonly ComponentSupervisor _supervisor;
    private readonly CompositorSurfaceTable _surfaceTable;
    private readonly DotNetSelfTestService _selfTestService;
    private readonly DemoAppLauncher _demoAppLauncher;
    private readonly GuestDevChannelHost _devChannelHost;

    private MelodyDiagnosticRenderer? _renderer;
    private InputManager? _inputManager;
    private UeventMonitor? _ueventMonitor;
    private LandlockDenialLog? _landlockDenials;
    private KernelFeatures _kernelFeatures;
    private IReadOnlyList<string> _displayFallbackReasons = [];

    private string _selfTestStatus = "READY (offline SDK)";
    private string _demoAppStatus = "READY (confined V1b)";
    private uint _demoClientId; // 0 when the demo app has no surface to show
    private bool _initialized;
    private int _disposed;
    private int _shutdownRequested;
    private volatile bool _isReady;
    private volatile SystemEnd _end;
    // The frame that shows the reason comes first.
    private SystemEnd? _endAfterRender;
    private int _devChannelActive;

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _devChannelCts;
    private FlushTrackingStream? _activeDevChannelStream;
    private Task? _devChannelTask;
    private Task<DotNetSelfTestResult>? _backgroundSelfTestTask;
    private Task<DemoAppRunResult>? _backgroundDemoTask;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private Task<SystemEnd>? _runTask;
    private Task? _teardownTask;

    /// <summary>
    /// Initializes a new <see cref="MelodySystemHost"/>. Call <see cref="Initialize"/> or <see cref="RunAsync"/> to start subsystems.
    /// </summary>
    /// <param name="options">Optional host configuration.</param>
    public MelodySystemHost(MelodySystemHostOptions? options = null)
    {
        _options = SnapshotOptions(options ?? new MelodySystemHostOptions());
        _bootConfig = ResolveBootConfig(_options.BootConfig);
        _generationId = !string.IsNullOrWhiteSpace(_options.GenerationId)
            ? _options.GenerationId.Trim()
            : ReadGenerationIdFromEnvironment();
        ShutdownToken = _lifetimeCts.Token;

        PolicyCatalog catalog = DefaultPolicyFactory.LoadOrCreateDefault(_generationId, _options.PolicyFilePath);
        _broker = new CapabilityBroker(catalog);
        _supervisor = new ComponentSupervisor();
        _surfaceTable = new CompositorSurfaceTable();
        _selfTestService = _options.SelfTestService ?? new DotNetSelfTestService(broker: _broker);
        _demoAppLauncher = new DemoAppLauncher(_broker, _supervisor, _surfaceTable, _options.DemoAppOptions);

        _devChannelHost = new GuestDevChannelHost(
            new GuestDevChannelHostOptions
            {
                DevChannelEnabled = _bootConfig.DevChannelEnabled,
                SourceRootDirectory = _options.SourceRootDirectory,
                VirtioPortPath = _options.DevChannelDevicePath,
                InspectHandler = HandleGuestInspectAsync,
                LogsHandler = _options.LogQuery is { } query
                    ? async (boot, warningsOnly, count, cancellationToken) => new GuestLogsResult(await query(boot, warningsOnly, count, cancellationToken).ConfigureAwait(false))
                    : null,
                RebuildHandler = HandleGuestRebuildAsync,
                UpdateHandler = _options.UpdateExecutor is null ? null : HandleGuestUpdateAsync,
            });
    }

    /// <summary>Gets the resolved boot configuration.</summary>
    public BootConfig BootConfig => _bootConfig;

    /// <summary>Gets the active OS generation ID.</summary>
    public string GenerationId => _generationId;

    /// <summary>Gets the active <see cref="CapabilityBroker"/>.</summary>
    public CapabilityBroker Broker => _broker;

    /// <summary>Gets the active <see cref="CompositorSurfaceTable"/>.</summary>
    public CompositorSurfaceTable SurfaceTable => _surfaceTable;

    /// <summary>Gets the <see cref="GuestDevChannelHost"/> serving <c>inspect</c>, <c>logs</c>, <c>sync</c>, and <c>rebuild</c>.</summary>
    public GuestDevChannelHost DevChannelHost => _devChannelHost;

    /// <summary>Gets the active <see cref="MelodyDiagnosticRenderer"/> after initialization.</summary>
    public MelodyDiagnosticRenderer? Renderer => _renderer;

    /// <summary>Gets the active <see cref="InputManager"/> after initialization.</summary>
    public InputManager? InputManager => _inputManager;

    /// <summary>Gets a value indicating whether the host has shown its first frame, and <see cref="MelodySystemHostOptions.OnReady"/> was called.</summary>
    public bool IsReady => _isReady;

    /// <summary>Gets a value indicating whether the host has been initialized.</summary>
    public bool IsInitialized { get { lock (_stateLock) return _initialized; } }

    /// <summary>Gets any display qualification fallback reasons recorded during swapchain startup.</summary>
    public IReadOnlyList<string> DisplayFallbackReasons => _displayFallbackReasons;

    /// <summary>Gets why the host ends. Before it was asked to, this is <see cref="SystemEnd.Stop"/>.</summary>
    public SystemEnd End => _end;

    /// <summary>Gets a token that is canceled when the host was asked to end.</summary>
    public CancellationToken ShutdownToken { get; }

    /// <summary>Gets the latest .NET SDK self-test status summary.</summary>
    public string SelfTestStatus
    {
        get
        {
            lock (_stateLock)
            {
                return _selfTestStatus;
            }
        }
    }

    /// <summary>Gets the latest confined demo app status summary.</summary>
    public string DemoAppStatus
    {
        get
        {
            lock (_stateLock)
            {
                return _demoAppStatus;
            }
        }
    }

    /// <summary>
    /// Enqueues a synthetic <see cref="MelodyInputEvent"/> to be processed on the next render/event loop tick.
    /// Useful for host tests and automated verification.
    /// </summary>
    public void EnqueueInputEvent(in MelodyInputEvent inputEvent) =>
        _injectedInput.Enqueue(inputEvent);

    /// <summary>
    /// Computes the pixel bounding rectangle for the interactive <c>SELF-TEST</c> button rendered by
    /// <see cref="DiagnosticSurfaceCanvas"/>.
    /// </summary>
    public static DiagnosticRect GetSelfTestButtonRect(int width, int height) =>
        DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.SelfTest);

    /// <summary>
    /// Initializes broker, kernel feature probe, display swapchain, diagnostic renderer, input hotplug,
    /// renders the first frame, and calls <see cref="MelodySystemHostOptions.OnReady"/> ONLY AFTER all core subsystems are up.
    /// </summary>
    public void Initialize()
    {
        bool attempted = false;
        try
        {
            lock (_stateLock)
            {
                ThrowIfStopping();
                attempted = true;
                InitializeCore(_lifetimeCts.Token);
            }
        }
        catch when (attempted)
        {
            RequestShutdown(SystemEnd.Failure);
            Task? run;
            lock (_stateLock) run = _runTask;
            // Workers may have been started before standalone initialization.
            // Join outside the state lock, just as RunAsync does on startup failure.
            if (run is null) EnsureTeardownAsync().GetAwaiter().GetResult();
            throw;
        }
    }

    private void InitializeCore(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_initialized)
        {
            return;
        }

        Log.Info($"Melody OS Stage 2 starting (generation='{_generationId}', mode={_bootConfig.Mode}, dev_channel={_bootConfig.DevChannelEnabled}).");

        // 1. Probe kernel features.
        _kernelFeatures = KernelFeatureProbe.Probe();
        string kernelSummary = FormatKernelSummary(in _kernelFeatures);
        Log.Info($"Kernel probe: {kernelSummary}");

        // 2. Initialize display swapchain (qualified GBM/Venus -> Lavapipe DRM -> headless diagnostic fallback).
        (IDisplaySwapchain swapchain, IReadOnlyList<string> fallbacks) = InitializeDisplaySwapchain();
        _displayFallbackReasons = fallbacks;
        foreach (string reason in fallbacks)
        {
            DisplayLog.Warn(reason);
        }

        var state = new DiagnosticDashboardState
        {
            GenerationId = _generationId,
            KernelSummary = kernelSummary,
            RuntimeVersion = $".NET {Environment.Version}",
            DrmModeDescription = FormatDrmModeDescription(swapchain),
            DisplayDiagnosticNote = FormatDisplayDiagnosticNote(swapchain, fallbacks),
            SelfBuildStatus = BuildCombinedStatusLine(_selfTestStatus, _demoAppStatus),
        };

        try
        {
            _renderer = new MelodyDiagnosticRenderer(swapchain, state, ownsSwapchain: true);
        }
        catch
        {
            swapchain.Dispose();
            throw;
        }
        DisplayLog.Info($"Display ready: {swapchain.Width}x{swapchain.Height} backend='{swapchain.Metrics.BackendName}' device='{swapchain.Metrics.DeviceName}'.");

        // 3. Initialize input subsystem (subscribe uevents BEFORE sysfs coldplug to eliminate hotplug races).
        _inputManager = new InputManager(swapchain.Width, swapchain.Height);
        if (_options.EnableLinuxInputDevices && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            InitializeLinuxInput();
        }

        if (_options.LogLandlockDenials)
        {
            LinuxResult<LandlockDenialLog> denials = LandlockDenialLog.TryStart();
            if (!denials.TryGetValue(out _landlockDenials))
            {
                // The confinement does not depend on it
                LandlockLog.Warn($"The Landlock denials are not logged: {denials.Error}.");
            }
        }

        // 4. Render initial frame #1 so pixels are present before the host is ready.
        lock (_stateLock)
        {
            _renderer.RenderFrame();
        }

        // 5. The host is ready ONLY AFTER broker + display/console + input are initialized!
        cancellationToken.ThrowIfCancellationRequested();
        _options.OnReady?.Invoke();
        _isReady = true;
        _initialized = true;
    }

    /// <summary>
    /// Requests a clean host shutdown. Only the first request counts.
    /// </summary>
    /// <param name="end">Why the host ends.</param>
    public void RequestShutdown(SystemEnd end = SystemEnd.Stop)
    {
        lock (_stateLock)
        {
            if (_shutdownRequested == 0)
            {
                _end = end;
                Volatile.Write(ref _shutdownRequested, 1);
                Log.Info($"Stage 2 ends: {end}.");
            }
        }

        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException ex)
        {
            // A cancellation callback must not bypass the join/dispose path.
            Log.Error($"Cancellation callback failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs the complete Stage 2 lifecycle: initializes subsystems, serves the optional
    /// dev channel, executes the input/render loop until shutdown or <see cref="MelodySystemHostOptions.MaxFrames"/>,
    /// and tears down all children and DRM master cleanly. When the shutdown was requested before, it only does the last step.
    /// </summary>
    /// <param name="cancellationToken">Ends the host.</param>
    /// <returns>Why the host has ended.</returns>
    public Task<SystemEnd> RunAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0 || _teardownTask is not null, this);
            if (_runTask is not null)
            {
                throw new InvalidOperationException("The host lifecycle can only run once.");
            }
            _runTask = Task.Run(() => RunCoreAsync(cancellationToken), CancellationToken.None);
            return _runTask;
        }
    }

    private async Task<SystemEnd> RunCoreAsync(CancellationToken cancellationToken)
    {
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
        using var devChannelCts = new CancellationTokenSource();
        _loopCts = loopCts;
        _devChannelCts = devChannelCts;

        try
        {
            loopCts.Token.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                loopCts.Token.ThrowIfCancellationRequested();
                InitializeCore(loopCts.Token);
            }
            // Start GuestDevChannelHost if an injected stream is provided OR dev_channel=1 on Linux.
            StartDevChannelIfConfigured(devChannelCts.Token);

            // Optionally launch non-blocking startup verification checks (optional SDK self-test & confined DemoApp).
            if (_options.RunStartupVerification)
            {
                lock (_stateLock)
                {
                    if (_shutdownRequested == 0)
                    {
                        if (_options.SelfTestService is not null ||
                            DotNetSelfTestService.IsSdkInstalled(_selfTestService.Options.DotnetRoot))
                        {
                            _ = TriggerSelfTestAsync(loopCts.Token);
                        }
                        else
                        {
                            _selfTestStatus = "RUNTIME-ONLY (no optional SDK)";
                            if (_renderer is not null)
                            {
                                _renderer.State.SelfBuildStatus = BuildCombinedStatusLine(_selfTestStatus, _demoAppStatus);
                            }
                            SelftestLog.Info("Optional .NET SDK not installed; running in runtime-only OS mode.");
                        }

                        _ = RunDemoAppVerificationAsync(loopCts.Token);
                    }
                }
            }

            int renderedInLoop = 0;
            while (!loopCts.Token.IsCancellationRequested && Volatile.Read(ref _shutdownRequested) == 0)
            {
                if (_options.MaxFrames is { } limit && renderedInLoop >= limit)
                {
                    break;
                }

                StepOnce();
                renderedInLoop++;

                if (_endAfterRender is { } end)
                {
                    RequestShutdown(end);
                    break;
                }

                if (_options.MaxFrames is { } postLimit && renderedInLoop >= postLimit)
                {
                    break;
                }

                if (_options.FrameInterval > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(_options.FrameInterval, loopCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                else
                {
                    await Task.Yield();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _shutdownRequested) != 0)
        {
            // Clean shutdown.
        }
        finally
        {
            await EnsureTeardownAsync().ConfigureAwait(false);
            _loopCts = null;
            _devChannelCts = null;
        }

        return _end;
    }

    /// <summary>
    /// Executes a single deterministic tick of the input + render loop (polls uevents, polls evdev and
    /// injected input events, dispatches pointer/button/key interactions, and renders one frame).
    /// </summary>
    public DisplayMetrics StepOnce()
    {
        lock (_stateLock)
        {
            return StepOnceCore();
        }
    }

    private DisplayMetrics StepOnceCore()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_initialized || _renderer is null || _inputManager is null)
        {
            throw new InvalidOperationException("MelodySystemHost.Initialize() must be called before StepOnce().");
        }

        _frameInputScratch.Clear();
        _ueventMonitor?.PollPendingEvents();
        _landlockDenials?.Poll();
        if (_options.EnableLinuxInputDevices && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            _inputManager.PollAll(_frameInputScratch);
        }

        while (_injectedInput.TryDequeue(out MelodyInputEvent injected))
        {
            _frameInputScratch.Add(injected);
        }

        bool triggerSelfTest = false;
        bool triggerRebuild = false;

        lock (_stateLock)
        {
            for (int i = 0; i < _frameInputScratch.Count; i++)
            {
                ProcessInputEventLocked(_frameInputScratch[i], ref triggerSelfTest, ref triggerRebuild);
            }

            _renderer.State.SelfBuildStatus = BuildCombinedStatusLine(_selfTestStatus, _demoAppStatus);
            _renderer.State.AppFrame?.Update(_surfaceTable, Volatile.Read(ref _demoClientId), DemoAppLauncher.SurfaceId);
            DisplayMetrics metrics = _renderer.RenderFrame();

            if (triggerRebuild && _options.ExitOnRebuildRequest)
            {
                _endAfterRender ??= SystemEnd.Restart;
            }

            if (triggerSelfTest && _shutdownRequested == 0)
            {
                _ = TriggerSelfTestAsync(_loopCts?.Token ?? CancellationToken.None);
            }

            return metrics;
        }
    }

    /// <summary>
    /// Triggers the offline <see cref="DotNetSelfTestService"/> and updates dashboard/telemetry state.
    /// Concurrent requests share the active task and its original caller's cancellation token.
    /// </summary>
    public Task<DotNetSelfTestResult> TriggerSelfTestAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            ThrowIfStopping();
            cancellationToken.ThrowIfCancellationRequested();
            return _backgroundSelfTestTask is { IsCompleted: false } ? _backgroundSelfTestTask :
                _backgroundSelfTestTask = Task.Run(async () =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
                    return await TriggerSelfTestCoreAsync(linked.Token).ConfigureAwait(false);
                });
        }
    }

    /// <summary>
    /// Launches and verifies the confined V1b <c>XenoAtom.Melody.DemoApp</c> and updates dashboard/telemetry state.
    /// Concurrent requests share the active task and its original caller's cancellation token.
    /// With <see cref="MelodySystemHostOptions.ShowDemoApp"/>, the task completes only when the app stops.
    /// </summary>
    public Task<DemoAppRunResult> RunDemoAppVerificationAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            ThrowIfStopping();
            cancellationToken.ThrowIfCancellationRequested();
            return _backgroundDemoTask is { IsCompleted: false } ? _backgroundDemoTask :
                _backgroundDemoTask = Task.Run(async () =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
                    return await TriggerDemoAppCoreAsync(linked.Token).ConfigureAwait(false);
                });
        }
    }

    /// <summary>
    /// Builds a live <see cref="GuestInspectResult"/> snapshot matching <c>MelodyGuestChannelClient</c>.
    /// </summary>
    public GuestInspectResult BuildInspectSnapshot(bool includeUiTree)
    {
        lock (_stateLock)
        {
            GuestDisplayInfo? displayInfo = null;
            JsonElement? uiTree = null;

            if (_renderer is not null)
            {
                DisplayMetrics m = _renderer.Swapchain.Metrics;
                displayInfo = new GuestDisplayInfo(m.Width, m.Height, m.BackendName);

                if (includeUiTree)
                {
                    DiagnosticDashboardState s = _renderer.State;
                    int w = m.Width;
                    int h = m.Height;
                    DiagnosticRect pingRect = DiagnosticSurfaceCanvas.GetButtonRect(w, h, DiagnosticButtonId.Ping);
                    DiagnosticRect themeRect = DiagnosticSurfaceCanvas.GetButtonRect(w, h, DiagnosticButtonId.CycleTheme);
                    DiagnosticRect selfTestRect = GetSelfTestButtonRect(w, h);
                    DiagnosticRect rebuildRect = DiagnosticSurfaceCanvas.GetButtonRect(w, h, DiagnosticButtonId.Rebuild);

                    var buttons = new List<UiButtonBoundsSnapshot>(4)
                    {
                        new("ping", "PING", pingRect.X, pingRect.Y, pingRect.Width, pingRect.Height),
                        new("cycle-theme", "CYCLE THEME", themeRect.X, themeRect.Y, themeRect.Width, themeRect.Height),
                        new("self-test", "SELF-TEST", selfTestRect.X, selfTestRect.Y, selfTestRect.Width, selfTestRect.Height),
                        new("rebuild", "REBUILD", rebuildRect.X, rebuildRect.Y, rebuildRect.Width, rebuildRect.Height),
                    };

                    var snapshot = new SystemUiTreeSnapshot(
                        Root: "melody-diagnostic-dashboard",
                        Width: w,
                        Height: h,
                        Theme: DiagnosticDashboardState.GetThemeDisplayName(s.Theme),
                        FrameCount: s.FrameIndex,
                        Fps: Math.Round(s.Fps, 2),
                        LastFrameTimeMs: Math.Round(s.LastFrameTimeMs, 3),
                        VulkanBackend: s.VulkanBackendName,
                        GpuDevice: s.GpuDeviceName,
                        DrmMode: s.DrmModeDescription,
                        RuntimeVersion: s.RuntimeVersion,
                        KernelSummary: s.KernelSummary,
                        SelfTestStatus: _selfTestStatus,
                        DemoAppStatus: _demoAppStatus,
                        PingCount: s.PingCount,
                        RebuildRequestCount: s.RebuildRequestCount,
                        TypedText: s.TypedTextString,
                        LastActionMessage: s.LastActionMessage,
                        Pointer: new UiPointerSnapshot(
                            s.PointerX,
                            s.PointerY,
                            s.PointerDown,
                            FormatHoveredButton(s.HoveredButton)),
                        Buttons: buttons);

                    uiTree = JsonSerializer.SerializeToElement(snapshot, SystemJsonContext.Default.SystemUiTreeSnapshot);
                }
            }

            var services = new List<GuestServiceInfo>
            {
                new("melody.system", "running", Environment.ProcessId),
                new("melody.broker", $"active ({_broker.ActiveCatalog.Rules.Count} rules)", Environment.ProcessId),
                new("melody.display", _renderer is not null ? _renderer.Swapchain.Metrics.BackendName : "stopped", Environment.ProcessId),
                new("melody.input", _inputManager is not null ? $"active ({_inputManager.DeviceCount} devices)" : "stopped", Environment.ProcessId),
                new("melody.selftest", _selfTestStatus, null),
                new("melody.demo", _demoAppStatus, null),
                new("melody.dev-channel", Volatile.Read(ref _devChannelActive) != 0 ? "listening" : (_bootConfig.DevChannelEnabled ? "enabled" : "disabled"), Environment.ProcessId),
            };

            return new GuestInspectResult(
                ProtocolVersion: GuestDevChannelHost.ProtocolVersion,
                Generation: _generationId,
                Display: displayInfo,
                Services: services,
                UiTree: uiTree);
        }
    }

    private void ProcessInputEventLocked(in MelodyInputEvent ev, ref bool triggerSelfTest, ref bool triggerRebuild)
    {
        if (_renderer is null)
        {
            return;
        }

        switch (ev.Kind)
        {
            case MelodyInputEventKind.PointerMoveAbsolute:
                _renderer.HandlePointerMove(ev.X, ev.Y);
                break;

            case MelodyInputEventKind.PointerMoveRelative:
                _renderer.HandlePointerMove(_renderer.State.PointerX + ev.X, _renderer.State.PointerY + ev.Y);
                break;

            case MelodyInputEventKind.PointerButton when ev.Code == UsKeyMap.BtnLeft:
                bool pressed = ev.Transition == KeyTransition.Press;
                DiagnosticButtonId? clicked = _renderer.HandlePointerButton(pressed);
                if (clicked is { } buttonId)
                {
                    InputLog.Info($"Dashboard button activated: {buttonId}");
                    if (buttonId == DiagnosticButtonId.Rebuild)
                    {
                        if (_bootConfig.CanSelfHostRebuild || _options.RebuildExecutor is not null)
                        {
                            triggerRebuild = true;
                        }
                        else
                        {
                            Log.Warn("Rebuild button ignored: OS is running in prebuilt runtime mode (requires melody.mode=selfhost).");
                        }
                    }
                    else if (buttonId == DiagnosticButtonId.SelfTest)
                    {
                        triggerSelfTest = true;
                    }
                }

                break;

            case MelodyInputEventKind.Key when ev.Transition is KeyTransition.Press or KeyTransition.Repeat:
                string keyName = FormatKeyName(ev.Code, ev.Character);
                _renderer.HandleKeyInput(keyName, ev.Character);
                if (ev.Code == UsKeyMap.KeyPower && ev.Transition == KeyTransition.Press)
                {
                    InputLog.Info("The power button was pressed.");
                    _endAfterRender ??= SystemEnd.PowerOff;
                }
                else if (ev.Code == KeyF5 && ev.Transition == KeyTransition.Press)
                {
                    InputLog.Info("F5 pressed; triggering .NET SDK self-test.");
                    triggerSelfTest = true;
                }

                break;
        }
    }

    private async Task<DotNetSelfTestResult> TriggerSelfTestCoreAsync(CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            _selfTestStatus = "RUNNING...";
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PolicyEvaluationResult policy = CapabilityPolicyEvaluator.Evaluate(_broker.ActiveCatalog, DotNetSelfTestService.CreateManifest());
            if (!policy.IsAllowed || policy.Grant?.GenerationId != _generationId)
            {
                throw new UnauthorizedAccessException("The active policy does not authorize melody.selftest for this generation.");
            }
            DotNetSelfTestResult result = await _selfTestService.RunAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                _selfTestStatus = result.Summary;
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_stateLock)
            {
                _selfTestStatus = "CANCELED";
            }

            throw;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                _selfTestStatus = $"FAIL: {ex.Message}";
            }

            return new DotNetSelfTestResult(false, -1, 0, ex.Message, $"FAIL: {ex.Message}");
        }
    }

    private async Task<DemoAppRunResult> TriggerDemoAppCoreAsync(CancellationToken cancellationToken)
    {
        DemoAppLiveSession? live = null;
        lock (_stateLock)
        {
            _demoAppStatus = "RUNNING...";
            if (_options.ShowDemoApp && _renderer is not null)
            {
                DiagnosticRect rect = DiagnosticSurfaceCanvas.GetAppSurfaceRect(_renderer.Swapchain.Width, _renderer.Swapchain.Height);
                if (rect.Width > 0)
                {
                    _renderer.State.AppFrame ??= new ClientSurfaceFrame(rect.Width, rect.Height);
                    live = new DemoAppLiveSession(rect.Width, rect.Height, _options.FrameInterval, (clientId, verified) =>
                    {
                        // Without the lock: the thread that stops this session can own it while it waits for the end of the session
                        Volatile.Write(ref _demoClientId, clientId);
                        Volatile.Write(ref _demoAppStatus, verified.Summary);
                    });
                }
            }
        }

        try
        {
            DemoAppRunResult result = await _demoAppLauncher.LaunchAndVerifyAsync(live, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                _demoAppStatus = result.Summary;
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_stateLock)
            {
                _demoAppStatus = "CANCELED";
            }

            throw;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                _demoAppStatus = $"FAIL: {ex.Message}";
            }

            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, $"FAIL: {ex.Message}");
        }
    }

    private Task<GuestInspectResult> HandleGuestInspectAsync(bool includeUiTree, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(BuildInspectSnapshot(includeUiTree));
    }

    internal async Task<GuestRebuildResult> HandleGuestRebuildAsync(string? target, bool restartAfterBuild, CancellationToken cancellationToken)
    {
        DevChannelLog.Info($"Received guest_rebuild (target='{target ?? "(default)"}', restartAfterBuild={restartAfterBuild}).");

        GuestRebuildResult result;
        if (_options.RebuildExecutor is not null)
        {
            result = await _options.RebuildExecutor(target, restartAfterBuild, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (!_bootConfig.CanSelfHostRebuild)
            {
                return new GuestRebuildResult(
                    Succeeded: false,
                    Generation: _generationId,
                    DurationMs: 0,
                    Output: $"On-device OS rebuild is unavailable in mode='{_bootConfig.Mode}' (prebuilt={_bootConfig.Prebuilt}). Boot with melody.mode=selfhost and an optional .NET SDK, or supply a custom rebuild executor.");
            }

            if (!restartAfterBuild || !_options.ExitOnRebuildRequest ||
                (target is not null && target != "XenoAtom.Melody.System"))
            {
                return new GuestRebuildResult(false, _generationId, 0,
                    "No build executor is configured. Only a restart request for the default System target can be queued; no build was performed.");
            }

            lock (_stateLock)
            {
                _renderer?.State.ActivateButton(DiagnosticButtonId.Rebuild);
            }

            result = new GuestRebuildResult(
                Succeeded: true,
                Generation: _generationId,
                DurationMs: 0,
                Output: $"Rebuild request queued for '{target ?? "default"}'. Stage 2 ends, and PID 1 builds the new generation.");
        }

        if (result.Succeeded && restartAfterBuild && _options.ExitOnRebuildRequest)
        {
            // Schedule shutdown AFTER GuestDevChannelHost flushes this response frame so the client
            // always receives the complete GuestRebuildResult before the stream closes.
            FlushTrackingStream? trackingStream = _activeDevChannelStream;
            trackingStream?.AfterSuccessfulResponseFlush(() => RequestShutdown(SystemEnd.Restart));
        }

        return result;
    }

    private async Task<GuestUpdateResult> HandleGuestUpdateAsync(string disk, string? extraArguments, CancellationToken cancellationToken)
    {
        GuestUpdateResult result = await _options.UpdateExecutor!(disk, extraArguments, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded) _activeDevChannelStream?.AfterSuccessfulResponseFlush(() => RequestShutdown(SystemEnd.Reboot));
        return result;
    }

    private void StartDevChannelIfConfigured(CancellationToken devChannelToken)
    {
        if (_options.DevChannelStream is not null)
        {
            var tracking = new FlushTrackingStream(_options.DevChannelStream);
            _activeDevChannelStream = tracking;
            Volatile.Write(ref _devChannelActive, 1);
            _devChannelTask = RunDevChannelStreamAsync(tracking, devChannelToken);
            return;
        }

        // Strict gating: ONLY open the Linux virtio-serial device when melody.dev_channel=1.
        if (!_bootConfig.DevChannelEnabled)
        {
            DevChannelLog.Info("Dev channel disabled (melody.dev_channel != 1); virtio-serial port will not be opened.");
            return;
        }

        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            DevChannelLog.Info($"Dev channel enabled, but virtio-serial port '{_options.DevChannelDevicePath}' is not present.");
            return;
        }

        string? resolvedPath = ResolveVirtioSerialDevicePath(_options.DevChannelDevicePath);
        if (resolvedPath is null)
        {
            DevChannelLog.Info($"Dev channel enabled, but virtio-serial port '{_options.DevChannelDevicePath}' is not present.");
            return;
        }

        DevChannelLog.Info($"Dev channel enabled; listening on virtio-serial device '{resolvedPath}'.");
        Volatile.Write(ref _devChannelActive, 1);
        _devChannelTask = RunDevChannelOnLinuxDeviceAsync(resolvedPath, devChannelToken);
    }

    internal static string? ResolveVirtioSerialDevicePath(string configuredPath, string sysClassRoot = "/sys/class/virtio-ports", string devRoot = "/dev")
    {
        if (File.Exists(configuredPath))
        {
            return configuredPath;
        }

        // Without udev, devtmpfs exposes /dev/vport*p* directly while /sys/class/virtio-ports/<node>/name holds the port name.
        string expectedPortName = Path.GetFileName(configuredPath);
        if (string.IsNullOrWhiteSpace(expectedPortName) || !Directory.Exists(sysClassRoot))
        {
            return null;
        }

        try
        {
            foreach (string entryDir in Directory.EnumerateDirectories(sysClassRoot))
            {
                string nameFile = Path.Combine(entryDir, "name");
                if (!File.Exists(nameFile))
                {
                    continue;
                }

                string actualName = File.ReadAllText(nameFile).Trim();
                if (string.Equals(actualName, expectedPortName, StringComparison.Ordinal))
                {
                    string nodeName = Path.GetFileName(entryDir);
                    string candidate = Path.Combine(devRoot, nodeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private async Task RunDevChannelStreamAsync(FlushTrackingStream stream, CancellationToken cancellationToken)
    {
        try
        {
            await _devChannelHost.ServeStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DevChannelLog.Warn($"Dev channel stream terminated: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _devChannelActive, 0);
        }
    }

    private Task RunDevChannelOnLinuxDeviceAsync(string devicePath, CancellationToken cancellationToken) =>
        RunDevChannelDeviceLoopAsync(
            devicePath,
            static path => LinuxDevChannelStream.Open(path),
            TimeSpan.FromMilliseconds(50),
            cancellationToken);

    internal async Task RunDevChannelDeviceLoopAsync(
        string devicePath,
        Func<string, Stream> openDevice,
        TimeSpan idleRetryDelay,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await using Stream rawStream = openDevice(devicePath);
                    var tracking = new FlushTrackingStream(rawStream);
                    _activeDevChannelStream = tracking;
                    DevChannelLog.Info($"Listening on virtio-serial dev channel '{devicePath}'.");

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        await _devChannelHost.ServeStreamAsync(tracking, cancellationToken).ConfigureAwait(false);
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        // On Linux virtio_console, read() returns 0 (EOF) whenever no host peer is attached
                        // or after a host client disconnects. Wait briefly and keep listening for the next peer.
                        await Task.Delay(idleRetryDelay, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or LinuxException)
                {
                    DevChannelLog.Warn($"Virtio-serial dev channel reset ({ex.Message}); reopening...");
                    await Task.Delay(idleRetryDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DevChannelLog.Warn($"Virtio-serial dev channel stopped: {ex.Message}");
        }
        finally
        {
            _activeDevChannelStream = null;
            Volatile.Write(ref _devChannelActive, 0);
        }
    }

    private (IDisplaySwapchain Swapchain, IReadOnlyList<string> FallbackReasons) InitializeDisplaySwapchain()
    {
        if (_options.SwapchainOverride is not null)
        {
            return (_options.SwapchainOverride, []);
        }

        DisplaySwapchainOptions opts = _options.SwapchainOptions ?? new DisplaySwapchainOptions();
        try
        {
            DisplaySwapchainCreationResult created = DisplaySwapchainFactory.Create(opts);
            return (created.Swapchain, created.FallbackReasons);
        }
        catch (Exception ex) when (!opts.Headless)
        {
            // Graceful headless diagnostic fallback when DRM/KMS is unavailable (for example serial-only VM).
            var reasons = new List<string>
            {
                $"DRM/KMS initialization failed ({ex.Message}); falling back to headless diagnostic swapchain.",
            };

            var headlessOpts = new DisplaySwapchainOptions
            {
                PreferredWidth = opts.PreferredWidth,
                PreferredHeight = opts.PreferredHeight,
                PreferredFormat = opts.PreferredFormat,
                Headless = true,
                AllowSoftwareHeadlessFallback = true,
                BufferCount = opts.BufferCount,
            };

            DisplaySwapchainCreationResult fallback = DisplaySwapchainFactory.Create(headlessOpts);
            reasons.AddRange(fallback.FallbackReasons);
            return (fallback.Swapchain, reasons);
        }
    }

    private void InitializeLinuxInput()
    {
        if (_inputManager is null)
        {
            return;
        }

        // The loop that polls it also draws the frames.
        _ueventMonitor = new UeventMonitor { SubsystemFilter = "input", DrainTimeLimit = TimeSpan.FromMilliseconds(4) };
        _ueventMonitor.DeviceChanged += change => _inputManager.HandleUeventChange(change, _frameInputScratch);
        _ueventMonitor.EventsLost += ReconcileInputAfterLoss;

        LinuxResult subRes = _ueventMonitor.Subscribe();
        if (subRes.IsError)
        {
            InputLog.Warn($"NETLINK_KOBJECT_UEVENT subscribe failed ({subRes.Error}); falling back to static coldplug.");
        }

        // Subscribe-before-coldplug guarantees no missed hotplug devices.
        _ueventMonitor.EnumerateSysfsColdplug(["input"]);

        // Also attach any /dev/input/event* nodes not yet attached via sysfs coldplug.
        if (Directory.Exists("/dev/input"))
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles("/dev/input", "event*"))
                {
                    _inputManager.TryAttachDeviceNode(path);
                }
            }
            catch (IOException)
            {
            }
        }

        InputLog.Info($"Input subsystem initialized ({_inputManager.DeviceCount} evdev device(s) attached).");
    }

    private void ReconcileInputAfterLoss(LinuxError cause)
    {
        DeviceInventoryChanges changes = _ueventMonitor!.EnumerateSysfsColdplug(["input"]);
        InputLog.Warn($"Hotplug events were lost ({cause}). Read the input devices again from sysfs: {changes.Added} added, {changes.Changed} changed, {changes.Removed} removed, {_inputManager!.DeviceCount} evdev device(s) attached.");
    }

    private Task EnsureTeardownAsync()
    {
        lock (_stateLock)
        {
            // Block new work before publishing the teardown task. Its asynchronous body
            // runs outside the state lock so worker status continuations can finish.
            Volatile.Write(ref _shutdownRequested, 1);
            return _teardownTask ??= Task.Run(TeardownAsync);
        }
    }

    private async Task TeardownAsync()
    {
        Log.Info($"Beginning Stage 2 teardown ({_end})...");

        // Cancel every worker, including a verification started before RunAsync.
        try { await _lifetimeCts.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException ex) { Log.Error($"Cancellation callback failed: {ex.Message}"); }

        // 1. Stop dev-channel listener cleanly; do not dispose resources under its handlers.
        try
        {
            if (_devChannelCts is not null) await _devChannelCts.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            DevChannelLog.Error($"Cancellation callback failed: {ex.Message}");
        }
        try
        {
            if (_devChannelTask is not null)
            {
                await _devChannelTask.ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _devChannelTask = null;
            _activeDevChannelStream = null;
            Volatile.Write(ref _devChannelActive, 0);
        }

        // 2. Join workers fully. Their finally blocks stop/reap children before revoking
        // leases and releasing client surfaces; a timeout must not abandon live users.
        await ObserveWorkerAsync(_backgroundDemoTask).ConfigureAwait(false);
        await ObserveWorkerAsync(_backgroundSelfTestTask).ConfigureAwait(false);

        // 3. Revoke all broker capability leases and dispose compositor surfaces + input + display (dropping DRM master).
        try { DisposeResources(); }
        finally { _lifetimeCts.Dispose(); }
    }

    private async Task ObserveWorkerAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error($"Worker teardown failed: {ex.Message}");
        }
    }

    private void DisposeResources()
    {
        lock (_stateLock)
        {
            DisposeResourcesCore();
        }
    }

    private void DisposeResourcesCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var failures = new List<Exception>();
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception ex) { failures.Add(ex); }
        }

        // Keep cleanup ordered, and attempt every stage even if one disposer fails.
        // 1. Stop any remaining supervised child and revoke all broker leases.
        Cleanup(_demoAppLauncher.StopActiveProcess);
        Cleanup(() =>
        {
            foreach (CapabilityLease lease in _broker.GetActiveLeases())
                _broker.RevokeLease(lease.LeaseId);
        });

        // 2. Clean up all client surfaces before releasing display resources.
        Cleanup(_surfaceTable.Dispose);

        // 3. Close input device FDs, Netlink uevent socket and Landlock trace.
        Cleanup(() => _inputManager?.Dispose());
        _inputManager = null;
        Cleanup(() => _ueventMonitor?.Dispose());
        _ueventMonitor = null;
        Cleanup(() => _landlockDenials?.Poll());
        Cleanup(() => _landlockDenials?.Dispose());
        _landlockDenials = null;

        // 4. Dispose renderer -> swapchain -> KMS output -> DRM device (restores CRTC & drops DRM master).
        lock (_stateLock)
        {
            Cleanup(() => _renderer?.Dispose());
            _renderer = null;
        }

        _initialized = false;

        if (failures.Count != 0)
        {
            _end = SystemEnd.Failure;
            Log.Error($"Stage 2 teardown failed in {failures.Count} stage(s); all cleanup stages attempted.");
            throw new AggregateException("Stage 2 teardown failed.", failures);
        }
        Log.Info("Stage 2 teardown complete (DRM master released, leases revoked, logs flushed).");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Cancels and joins the run loop and workers before releasing any shared resources.</summary>
    public async ValueTask DisposeAsync()
    {
        RequestShutdown();
        Task? run;
        lock (_stateLock) run = _runTask;
        try
        {
            if (run is not null) await run.ConfigureAwait(false);
        }
        catch
        {
            // RunAsync reports its own failure to its caller; disposal still completes.
        }
        await EnsureTeardownAsync().ConfigureAwait(false);
    }

    private void ThrowIfStopping()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0 || _teardownTask is not null, this);
        if (_shutdownRequested != 0) throw new InvalidOperationException("Host shutdown has already been requested.");
    }

    /// <summary>Gets the generation that PID 1 has started.</summary>
    /// <returns>The generation, or <c>gen-dev</c> without PID 1.</returns>
    internal static string ReadGenerationIdFromEnvironment() => Environment.GetEnvironmentVariable(GenerationVariable) is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : "gen-dev";

    private static BootConfig ResolveBootConfig(BootConfig? explicitConfig)
    {
        if (explicitConfig is not null)
        {
            return explicitConfig;
        }

        BootConfig parsed = BootConfig.LoadFromProcCmdline();

        return ApplyBootEnvironment(parsed, Environment.GetEnvironmentVariable("MELODY_DEV_CHANNEL"),
            Environment.GetEnvironmentVariable("MELODY_BOOT_MODE"));
    }

    internal static BootConfig ApplyBootEnvironment(BootConfig parsed, string? envDevChannel, string? envBootMode)
    {
        // The supervisor hands down numeric 1/0, never permissive truthy values.
        bool devChannel = parsed.DevChannelEnabled;
        if (envDevChannel is not null)
        {
            devChannel = envDevChannel == "1";
        }

        MelodyBootMode mode = parsed.Mode;
        if (string.Equals(envBootMode, "dev", StringComparison.OrdinalIgnoreCase))
        {
            mode = MelodyBootMode.Dev;
        }
        else if (string.Equals(envBootMode, "selfhost", StringComparison.OrdinalIgnoreCase))
        {
            mode = MelodyBootMode.SelfHost;
        }
        else if (string.Equals(envBootMode, "standard", StringComparison.OrdinalIgnoreCase))
        {
            mode = MelodyBootMode.Standard;
        }

        bool? effectivePrebuilt = parsed.RawParameters.ContainsKey("melody.prebuilt")
            ? parsed.Prebuilt
            : null;

        return new BootConfig(
            mode: mode,
            prebuilt: effectivePrebuilt,
            consoleDevice: parsed.ConsoleDevice,
            graceSeconds: parsed.GraceSeconds,
            devChannelEnabled: devChannel,
            maxAttempts: parsed.MaxAttempts,
            rootDevice: parsed.RootDevice,
            rawParameters: parsed.RawParameters,
            installTarget: parsed.InstallTarget,
            installForce: parsed.InstallForce,
            osImageDevice: parsed.OsImageDevice,
            crashDumpsEnabled: parsed.CrashDumpsEnabled);
    }

    private static string FormatKernelSummary(in KernelFeatures f)
    {
        if (string.IsNullOrWhiteSpace(f.KernelRelease))
        {
            return $"{Environment.OSVersion.Platform} (Host/Headless)";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Linux {f.KernelRelease} (LLv{f.LandlockAbiVersion} seccomp={(f.SeccompSupported ? "Y" : "N")} uring={(f.IoUringSupported ? "Y" : "N")})");
    }

    internal static string FormatDrmModeDescription(IDisplaySwapchain swapchain)
    {
        ArgumentNullException.ThrowIfNull(swapchain);
        DisplayMetrics m = swapchain.Metrics;
        string? driverName = swapchain switch
        {
            GbmVulkanSwapchain gbm => gbm.KmsOutput.Device.NodeInfo.DriverName,
            LavapipeDrmSwapchain { KmsOutput: { } kms } => kms.Device.NodeInfo.DriverName,
            _ => null,
        };

        string backendPart = !string.IsNullOrWhiteSpace(driverName)
            ? $"{driverName} / {m.BackendName}"
            : m.BackendName;

        return m.RefreshHz > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{m.Width}x{m.Height}@{m.RefreshHz}Hz ({backendPart})")
            : string.Create(CultureInfo.InvariantCulture, $"{m.Width}x{m.Height} ({backendPart})");
    }

    internal static string FormatDisplayDiagnosticNote(IDisplaySwapchain swapchain, IReadOnlyList<string> fallbacks)
    {
        ArgumentNullException.ThrowIfNull(swapchain);
        if (fallbacks.Count == 0)
        {
            return swapchain.BackendKind == DisplayBackendKind.GbmVulkanDrm
                ? "HW zero-copy active"
                : string.Empty;
        }

        // Prefer a specific non-CPU/hardware rejection reason over generic llvmpipe messages when multiple ICDs exist.
        foreach (string reason in fallbacks)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                continue;
            }

            if (!reason.StartsWith("[llvmpipe", StringComparison.OrdinalIgnoreCase) &&
                !reason.StartsWith("No Vulkan physical device qualified", StringComparison.OrdinalIgnoreCase))
            {
                return reason;
            }
        }

        return fallbacks[0];
    }

    private static string BuildCombinedStatusLine(string selfTestStatus, string demoStatus) =>
        $"SDK:{selfTestStatus} | DEMO:{demoStatus}";

    private static string? FormatHoveredButton(DiagnosticButtonId? button) => button switch
    {
        DiagnosticButtonId.Ping => "ping",
        DiagnosticButtonId.CycleTheme => "cycle-theme",
        DiagnosticButtonId.Rebuild => "rebuild",
        _ => null,
    };

    private static string FormatKeyName(ushort code, char? character) => code switch
    {
        UsKeyMap.KeyEsc => "KEY_ESC",
        UsKeyMap.KeyBackspace => "KEY_BACKSPACE",
        UsKeyMap.KeyTab => "KEY_TAB",
        UsKeyMap.KeyEnter or UsKeyMap.KeyKpEnter => "KEY_ENTER",
        UsKeyMap.KeySpace => "KEY_SPACE",
        UsKeyMap.KeyPower => "KEY_POWER",
        KeyF5 => "KEY_F5",
        _ when character is >= 'a' and <= 'z' => $"KEY_{char.ToUpperInvariant(character.Value)}",
        _ when character is >= 'A' and <= 'Z' or >= '0' and <= '9' => $"KEY_{character.Value}",
        _ => string.Create(CultureInfo.InvariantCulture, $"KEY_{code}"),
    };

    /// <summary>
    /// Delegating stream wrapper tracking completed <see cref="FlushAsync(CancellationToken)"/> calls so
    /// <c>guest_rebuild(restartAfterBuild: true)</c> and <c>update</c> wait deterministically until their response frame is flushed
    /// before canceling the dev-channel server and exiting.
    /// </summary>
    private sealed class FlushTrackingStream : Stream
    {
        private readonly Stream _inner;
        private Action? _afterResponseFlush;
        private bool _successfulResponseWritten;

        public FlushTrackingStream(Stream inner)
        {
            _inner = inner;
        }

        public void AfterSuccessfulResponseFlush(Action callback)
        {
            _afterResponseFlush = callback;
            _successfulResponseWritten = false;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush()
        {
            _inner.Flush();
            NotifyFlushed();
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            NotifyFlushed();
        }

        private void NotifyFlushed()
        {
            Action? callback = _afterResponseFlush;
            _afterResponseFlush = null;
            if (_successfulResponseWritten) callback?.Invoke();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            // GuestDevChannelHost writes a 4-byte prefix followed by one JSON body.
            // An oversized result may be replaced by an error envelope: never exit for it.
            if (_afterResponseFlush is not null && buffer.Length != 4)
            {
                using var document = JsonDocument.Parse(buffer);
                JsonElement root = document.RootElement;
                _successfulResponseWritten = root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
                    root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("succeeded", out var succeeded) && succeeded.ValueKind == JsonValueKind.True;
            }
        }
    }

    private static MelodySystemHostOptions SnapshotOptions(MelodySystemHostOptions source) => new()
    {
        BootConfig = source.BootConfig,
        GenerationId = source.GenerationId,
        OnReady = source.OnReady,
        PolicyFilePath = source.PolicyFilePath,
        SourceRootDirectory = source.SourceRootDirectory,
        DevChannelDevicePath = source.DevChannelDevicePath,
        DevChannelStream = source.DevChannelStream,
        SwapchainOptions = source.SwapchainOptions,
        SwapchainOverride = source.SwapchainOverride,
        EnableLinuxInputDevices = source.EnableLinuxInputDevices,
        LogLandlockDenials = source.LogLandlockDenials,
        RunStartupVerification = source.RunStartupVerification,
        ExitOnRebuildRequest = source.ExitOnRebuildRequest,
        FrameInterval = source.FrameInterval,
        MaxFrames = source.MaxFrames,
        SelfTestService = source.SelfTestService,
        DemoAppOptions = source.DemoAppOptions,
        ShowDemoApp = source.ShowDemoApp,
        LogQuery = source.LogQuery,
        RebuildExecutor = source.RebuildExecutor,
        UpdateExecutor = source.UpdateExecutor,
    };
}
