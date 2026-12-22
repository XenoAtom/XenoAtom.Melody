// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Captured PNG screenshot bytes paired with validated dimensions and capture metadata.
/// </summary>
/// <param name="PngBytes">The encoded PNG image bytes.</param>
/// <param name="Metadata">Structured metadata describing the capture.</param>
public sealed record ScreenshotCaptureResult(byte[] PngBytes, ScreenshotMetadata Metadata);

/// <summary>
/// Manages a QEMU VM session lifecycle, QMP connection, serial console ring buffer,
/// Melody virtio-serial guest channel, and private runner-owned screenshot temp directory.
/// </summary>
public sealed class QemuSessionManager : IAsyncDisposable
{
    private readonly McpServerConfig _config;
    private readonly ILogger<QemuSessionManager> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly string _screenshotDirectory;
    private readonly SerialConsoleBuffer _serialBuffer;

    private QmpClient? _qmpClient;
    private MelodyGuestChannelClient? _guestChannel;
    private Process? _qemuProcess;
    private int _displayWidth;
    private int _displayHeight;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="QemuSessionManager"/> class.
    /// </summary>
    /// <param name="config">The server configuration.</param>
    /// <param name="logger">Optional logger (must log to stderr only when running under stdio MCP).</param>
    public QemuSessionManager(McpServerConfig config, ILogger<QemuSessionManager>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _lifetimeToken = _lifetimeCts.Token;
        _logger = logger ?? NullLogger<QemuSessionManager>.Instance;
        _displayWidth = Math.Max(1, config.DefaultDisplayWidth);
        _displayHeight = Math.Max(1, config.DefaultDisplayHeight);
        _serialBuffer = new SerialConsoleBuffer(Math.Max(256, config.SerialBufferCapacityBytes));

        if (!string.IsNullOrWhiteSpace(config.ScreenshotDirectory))
        {
            string parent = Path.GetFullPath(config.ScreenshotDirectory);
            Directory.CreateDirectory(parent);
            SafePathValidator.ValidateDirectoryPath(parent);
            _screenshotDirectory = Path.Combine(parent, $"qmp-{Guid.NewGuid():N}");
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_screenshotDirectory);
            else
                Directory.CreateDirectory(_screenshotDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            _screenshotDirectory = Directory.CreateTempSubdirectory("xenoatom-qmp-mcp-").FullName;
        }

        SafePathValidator.ValidateDirectoryPath(_screenshotDirectory);
    }

    /// <summary>
    /// Gets the private runner-owned directory where temporary QMP <c>screendump</c> files are created.
    /// </summary>
    public string ScreenshotDirectory => _screenshotDirectory;

    /// <summary>
    /// Gets the underlying bounded serial console buffer.
    /// </summary>
    public SerialConsoleBuffer SerialBuffer => _serialBuffer;

    /// <summary>
    /// Gets the server configuration.
    /// </summary>
    public McpServerConfig Config => _config;

    /// <summary>
    /// Gets the last known display width in pixels.
    /// </summary>
    public int DisplayWidth => Volatile.Read(ref _displayWidth);

    /// <summary>
    /// Gets the last known display height in pixels.
    /// </summary>
    public int DisplayHeight => Volatile.Read(ref _displayHeight);

    /// <summary>
    /// Attaches pre-connected QMP and optional guest channel clients directly to this session manager.
    /// Primarily intended for unit tests and custom transport integration.
    /// </summary>
    /// <param name="qmpClient">The QMP client to attach, or <see langword="null"/> to keep unchanged.</param>
    /// <param name="guestChannel">The guest channel client to attach, or <see langword="null"/> to keep unchanged.</param>
    public async Task AttachClientsAsync(QmpClient? qmpClient = null, MelodyGuestChannelClient? guestChannel = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (qmpClient is not null && !ReferenceEquals(qmpClient, _qmpClient))
            {
                if (_qmpClient is not null)
                {
                    await _qmpClient.DisposeAsync().ConfigureAwait(false);
                }

                _qmpClient = qmpClient;
            }

            if (guestChannel is not null && !ReferenceEquals(guestChannel, _guestChannel))
            {
                if (_guestChannel is not null)
                {
                    await _guestChannel.DisposeAsync().ConfigureAwait(false);
                }

                _guestChannel = guestChannel;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Queries QMP VM status and connection health. If an external QMP endpoint was configured and not yet connected,
    /// attempts to attach lazily.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The current <see cref="VmStatusSnapshot"/>.</returns>
    public async Task<VmStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        return await GetStatusLockedAsync(lease.Token).ConfigureAwait(false);
    }

    private async Task<VmStatusSnapshot> GetStatusLockedAsync(CancellationToken cancellationToken)
    {
        await TryAutoAttachConfiguredEndpointsLockedAsync(cancellationToken).ConfigureAwait(false);

        QmpClient? qmp = _qmpClient;
        QmpVmStatus? vmStatus = null;
        string? qemuVersion = null;
        bool qmpConnected = qmp?.IsConnected == true;

        if (qmpConnected && qmp is not null)
        {
            try
            {
                vmStatus = await qmp.QueryStatusAsync(cancellationToken).ConfigureAwait(false);
                QmpVersion v = qmp.Greeting.Version;
                qemuVersion = string.IsNullOrEmpty(v.Package)
                    ? $"{v.Major}.{v.Minor}.{v.Micro}"
                    : $"{v.Major}.{v.Minor}.{v.Micro} ({v.Package})";
            }
            catch (QmpProtocolException)
            {
                qmpConnected = false;
            }
        }

        bool processRunning = IsManagedProcessRunning();

        return new VmStatusSnapshot(
            QmpConnected: qmpConnected,
            SerialConnected: _serialBuffer.IsConnected,
            GuestChannelConnected: _guestChannel?.IsConnected == true,
            DevChannelEnabled: _config.EnableDevChannel,
            ManagedProcessRunning: processRunning,
            DisplayWidth: DisplayWidth,
            DisplayHeight: DisplayHeight,
            Running: vmStatus?.Running,
            Status: vmStatus?.Status,
            Singlestep: vmStatus?.Singlestep,
            QemuVersion: qemuVersion);
    }

    /// <summary>
    /// Starts a QEMU VM with a typed profile or attaches to pre-configured endpoints.
    /// </summary>
    /// <param name="request">Optional typed launch request. When <see langword="null"/> and <see cref="McpServerConfig.QmpEndpoint"/> is configured, connects to the existing endpoint.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The resulting <see cref="VmStatusSnapshot"/>.</returns>
    public async Task<VmStatusSnapshot> StartAsync(QemuLaunchRequest? request = null, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        if (_qmpClient?.IsConnected == true || IsManagedProcessRunning())
        {
            throw new InvalidOperationException("A VM session is already active. Call vm_stop before starting a new VM.");
        }
        try
        {
            await CleanupDeadHandlesLockedAsync().ConfigureAwait(false);

            // Attach mode when no explicit launch request was given and an external QMP endpoint is configured.
            if (request is null && !string.IsNullOrWhiteSpace(_config.QmpEndpoint))
            {
                await ConnectConfiguredEndpointsLockedAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                QemuLaunchRequest effectiveRequest = request ?? new QemuLaunchRequest
                {
                    Profile = _config.DefaultProfile,
                    MemoryMb = _config.DefaultMemoryMb,
                    CpuCount = _config.DefaultCpuCount,
                    KernelPath = _config.DefaultKernelPath,
                    InitrdPath = _config.DefaultInitrdPath,
                    DiskImagePath = _config.DefaultDiskImagePath,
                    KernelAppend = _config.DefaultKernelAppend,
                    UseAccelerator = _config.DefaultUseAccelerator,
                    AttachGuestChannel = _config.EnableDevChannel,
                    DisplayWidth = _config.DefaultDisplayWidth,
                    DisplayHeight = _config.DefaultDisplayHeight,
                };

                // Only attach the virtio-serial dev channel when explicitly enabled at server startup.
                if (effectiveRequest.AttachGuestChannel && !_config.EnableDevChannel)
                {
                    throw new UnauthorizedAccessException("Cannot attach the dev guest channel unless the MCP server was started with --enable-dev-channel.");
                }

                await LaunchManagedQemuLockedAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
            }
            return await GetStatusLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (_qemuProcess is not null)
            {
                await TerminateProcessAsync(_qemuProcess, CancellationToken.None).ConfigureAwait(false);
                _qemuProcess.Dispose();
                _qemuProcess = null;
            }
            await DisposeClientsLockedAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Cleanly stops the active VM via QMP <c>quit</c> and safely tears down any managed QEMU process and transport connections.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        try
        {
            if (_qmpClient?.IsConnected == true)
            {
                try
                {
                    using var quitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    quitCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await _qmpClient.QuitAsync(quitCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "QMP quit command failed during vm_stop; proceeding with teardown.");
                }
            }

            if (_qemuProcess is not null)
            {
                await TerminateProcessAsync(_qemuProcess, cancellationToken).ConfigureAwait(false);
                _qemuProcess.Dispose();
                _qemuProcess = null;
            }
        }
        finally
        {
            await DisposeClientsLockedAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Performs a hard reset of the running VM via QMP <c>system_reset</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        QmpClient qmp = await RequireQmpClientAsync(cancellationToken).ConfigureAwait(false);
        await qmp.SystemResetAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures a VM screenshot into a private runner-owned temp file (native PNG with automatic PPM P6 -> PNG fallback)
    /// and returns the validated PNG bytes and dimensions.
    /// </summary>
    /// <param name="device">Optional QOM display device ID.</param>
    /// <param name="head">Optional multi-head display index.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The captured <see cref="ScreenshotCaptureResult"/>.</returns>
    public async Task<ScreenshotCaptureResult> CaptureScreenshotAsync(
        string? device = null,
        int? head = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        QmpClient qmp = await RequireQmpClientAsync(cancellationToken).ConfigureAwait(false);

        SafePathValidator.ValidateDirectoryPath(_screenshotDirectory);
        string id = Guid.NewGuid().ToString("N");
        string pngPath = SafePathValidator.CombineOwnedFilePath(_screenshotDirectory, $"shot-{id}.png");
        string ppmPath = SafePathValidator.CombineOwnedFilePath(_screenshotDirectory, $"shot-{id}.ppm");

        try
        {
            byte[]? pngBytes = null;
            bool convertedFromPpm = false;

            try
            {
                await qmp.ScreendumpAsync(pngPath, QmpImageFormat.Png, device, head, cancellationToken).ConfigureAwait(false);
                if (File.Exists(pngPath))
                {
                    byte[] candidate = await ReadScreenshotAsync(pngPath, cancellationToken).ConfigureAwait(false);
                    if (PpmToPngConverter.TryReadPngDimensions(candidate, out _, out _))
                    {
                        pngBytes = candidate;
                    }
                }
            }
            catch (QmpCommandException ex)
            {
                _logger.LogDebug(ex, "QMP native PNG screendump unavailable ({ErrorClass}); falling back to PPM conversion.", ex.ErrorClass);
            }

            if (pngBytes is null)
            {
                await qmp.ScreendumpAsync(ppmPath, format: null, device, head, cancellationToken).ConfigureAwait(false);
                if (!File.Exists(ppmPath))
                {
                    throw new IOException("QMP screendump succeeded but no screenshot file was created.");
                }

                byte[] ppmBytes = await ReadScreenshotAsync(ppmPath, cancellationToken).ConfigureAwait(false);
                pngBytes = PpmToPngConverter.Convert(ppmBytes);
                convertedFromPpm = true;
            }

            if (!PpmToPngConverter.TryReadPngDimensions(pngBytes, out int width, out int height) ||
                width > PpmToPngConverter.MaxDimension || height > PpmToPngConverter.MaxDimension ||
                (long)width * height > PpmToPngConverter.MaxPixelCount)
            {
                throw new InvalidDataException("Captured screenshot is not a valid PNG image.");
            }

            Volatile.Write(ref _displayWidth, width);
            Volatile.Write(ref _displayHeight, height);

            var metadata = new ScreenshotMetadata(
                Width: width,
                Height: height,
                MimeType: "image/png",
                ByteLength: pngBytes.Length,
                ConvertedFromPpm: convertedFromPpm);

            return new ScreenshotCaptureResult(pngBytes, metadata);
        }
        finally
        {
            TryDeleteFile(pngPath);
            TryDeleteFile(ppmPath);
        }
    }

    /// <summary>
    /// Sends a single key or key combination (<c>tap</c>, <c>down</c>, or <c>up</c>) via QMP <c>input-send-event</c>.
    /// </summary>
    /// <param name="keys">Key names or aliases (for example <c>["ctrl", "alt", "delete"]</c> or <c>["ret"]</c>).</param>
    /// <param name="action">Action kind: <c>tap</c> (default), <c>down</c>, or <c>up</c>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task SendKeysAsync(IReadOnlyList<string> keys, string action = "tap", CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            throw new ArgumentException("At least one key must be provided.", nameof(keys));
        }

        QmpClient qmp = await RequireQmpClientAsync(cancellationToken).ConfigureAwait(false);

        string normalizedAction = string.IsNullOrWhiteSpace(action) ? "tap" : action.Trim().ToLowerInvariant();
        QmpInputEvent[] events = normalizedAction switch
        {
            "tap" => QmpKeyMapper.CreateKeyCombo(keys),
            "down" => keys.Select(k => (QmpInputEvent)QmpKeyEvent.FromQCode(QmpKeyMapper.NormalizeKeyName(k), down: true)).ToArray(),
            "up" => keys.Select(k => (QmpInputEvent)QmpKeyEvent.FromQCode(QmpKeyMapper.NormalizeKeyName(k), down: false)).ToArray(),
            _ => throw new ArgumentException($"Unsupported key action '{action}'. Expected 'tap', 'down', or 'up'.", nameof(action)),
        };

        await qmp.SendInputEventsAsync(events, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Types US ASCII text into the guest via QMP <c>input-send-event</c>.
    /// </summary>
    /// <param name="text">The US ASCII text to type.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task TypeTextAsync(string text, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (text.Length > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(text), text.Length, "Text length must not exceed 4096 characters per call.");
        }

        QmpClient qmp = await RequireQmpClientAsync(cancellationToken).ConfigureAwait(false);
        QmpInputEvent[] events = QmpKeyMapper.FromAsciiText(text.AsSpan());

        // End each bounded chunk at a complete character, with all keys released.
        // Otherwise cancellation between commands can leave Shift held in the guest.
        const int batchSize = 64;
        for (int offset = 0; offset < events.Length;)
        {
            int limit = Math.Min(batchSize, events.Length - offset);
            int count = 0;
            int pressed = 0;
            for (int i = 0; i < limit; i++)
            {
                pressed += ((QmpKeyEvent)events[offset + i]).Down ? 1 : -1;
                if (pressed == 0) count = i + 1;
            }
            await qmp.SendInputEventsAsync(events.AsMemory(offset, count), cancellationToken: cancellationToken).ConfigureAwait(false);
            offset += count;
        }
    }

    /// <summary>
    /// Sends display-aware absolute pointer actions (<c>move</c>, <c>click</c>, <c>double_click</c>, <c>down</c>, <c>up</c>, <c>drag</c>, <c>scroll</c>).
    /// </summary>
    /// <param name="action">Pointer action name.</param>
    /// <param name="x">Target X pixel coordinate.</param>
    /// <param name="y">Target Y pixel coordinate.</param>
    /// <param name="button">Pointer button name (<c>left</c>, <c>right</c>, <c>middle</c>, <c>wheel-up</c>, <c>wheel-down</c>).</param>
    /// <param name="toX">Destination X pixel coordinate for <c>drag</c>.</param>
    /// <param name="toY">Destination Y pixel coordinate for <c>drag</c>.</param>
    /// <param name="displayWidth">Optional explicit display width override in pixels.</param>
    /// <param name="displayHeight">Optional explicit display height override in pixels.</param>
    /// <param name="scrollSteps">Number of scroll wheel ticks for <c>scroll</c> (1..50).</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task SendPointerAsync(
        string action,
        int x,
        int y,
        string button = "left",
        int? toX = null,
        int? toY = null,
        int? displayWidth = null,
        int? displayHeight = null,
        int scrollSteps = 1,
        CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        ArgumentException.ThrowIfNullOrWhiteSpace(action);

        int width = displayWidth ?? DisplayWidth;
        int height = displayHeight ?? DisplayHeight;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(displayWidth), "Display dimensions must be positive.");
        }

        if (displayWidth is not null) Volatile.Write(ref _displayWidth, width);
        if (displayHeight is not null) Volatile.Write(ref _displayHeight, height);

        QmpClient qmp = await RequireQmpClientAsync(cancellationToken).ConfigureAwait(false);

        (QmpAbsEvent absX, QmpAbsEvent absY) = QmpAbsEvent.FromPixelCoordinates(x, y, width, height);
        string normalizedAction = action.Trim().ToLowerInvariant();
        QmpInputButton parsedButton = ParseButton(button);

        switch (normalizedAction)
        {
            case "move":
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY }, cancellationToken: cancellationToken).ConfigureAwait(false);
                break;

            case "down":
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY, new QmpButtonEvent(parsedButton, down: true) }, cancellationToken: cancellationToken).ConfigureAwait(false);
                break;

            case "up":
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY, new QmpButtonEvent(parsedButton, down: false) }, cancellationToken: cancellationToken).ConfigureAwait(false);
                break;

            case "click":
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await SendButtonGestureAsync(qmp, parsedButton, null, cancellationToken).ConfigureAwait(false);
                break;

            case "double_click":
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY }, cancellationToken: cancellationToken).ConfigureAwait(false);
                for (int i = 0; i < 2; i++)
                {
                    await SendButtonGestureAsync(qmp, parsedButton, null, cancellationToken).ConfigureAwait(false);
                }
                break;

            case "drag":
                if (toX is null || toY is null)
                {
                    throw new ArgumentException("Pointer 'drag' action requires both 'toX' and 'toY' coordinates.", nameof(toX));
                }

                (QmpAbsEvent endX, QmpAbsEvent endY) = QmpAbsEvent.FromPixelCoordinates(toX.Value, toY.Value, width, height);
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await SendButtonGestureAsync(qmp, parsedButton, [endX, endY], cancellationToken).ConfigureAwait(false);
                break;

            case "scroll":
                if (scrollSteps is < 1 or > 50)
                {
                    throw new ArgumentOutOfRangeException(nameof(scrollSteps), scrollSteps, "scrollSteps must be between 1 and 50.");
                }

                if (parsedButton is not (QmpInputButton.WheelUp or QmpInputButton.WheelDown))
                {
                    throw new ArgumentException("Pointer 'scroll' action requires button 'wheel-up' or 'wheel-down'.", nameof(button));
                }

                await qmp.SendInputEventsAsync(new QmpInputEvent[] { absX, absY }, cancellationToken: cancellationToken).ConfigureAwait(false);
                for (int i = 0; i < scrollSteps; i++)
                {
                    await SendButtonGestureAsync(qmp, parsedButton, null, cancellationToken).ConfigureAwait(false);
                }
                break;

            default:
                throw new ArgumentException(
                    $"Unsupported pointer action '{action}'. Expected 'move', 'click', 'double_click', 'down', 'up', 'drag', or 'scroll'.",
                    nameof(action));
        }
    }

    /// <summary>
    /// Reads bounded serial console output starting from <paramref name="cursor"/>.
    /// </summary>
    /// <param name="cursor">Byte offset cursor.</param>
    /// <param name="maxBytes">Maximum bytes to return (clamped to <c>[1, 65536]</c>).</param>
    /// <returns>The <see cref="SerialConsoleReadResult"/>.</returns>
    public SerialConsoleReadResult ReadConsole(long cursor = 0, int maxBytes = 16384)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        int clampedMax = Math.Clamp(maxBytes, 1, 65536);
        return _serialBuffer.Read(cursor, clampedMax);
    }

    /// <summary>
    /// Queries Melody guest telemetry over the <c>virtio-serial</c> channel.
    /// </summary>
    /// <param name="includeUiTree">Whether to include the guest UI tree.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The <see cref="GuestInspectResult"/>.</returns>
    public async Task<GuestInspectResult> InspectGuestAsync(bool includeUiTree = false, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        MelodyGuestChannelClient guest = await RequireGuestChannelAsync(cancellationToken).ConfigureAwait(false);
        GuestInspectResult result = await guest.InspectAsync(includeUiTree, cancellationToken).ConfigureAwait(false);
        if (result.Display is { Width: > 0, Height: > 0 } display)
        {
            Volatile.Write(ref _displayWidth, display.Width);
            Volatile.Write(ref _displayHeight, display.Height);
        }

        return result;
    }

    /// <summary>
    /// Reads the messages that the Melody guest stored for a boot, over the <c>virtio-serial</c> channel.
    /// </summary>
    /// <param name="boot">0 for the running boot, -1 for the one before.</param>
    /// <param name="warningsOnly">Whether to leave out the messages below a warning.</param>
    /// <param name="count">The maximum number of messages. The guest returns at most 1000.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The <see cref="GuestLogsResult"/>.</returns>
    public async Task<GuestLogsResult> ReadGuestLogsAsync(int boot = 0, bool warningsOnly = false, int count = 100, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        MelodyGuestChannelClient guest = await RequireGuestChannelAsync(cancellationToken).ConfigureAwait(false);
        return await guest.LogsAsync(boot, warningsOnly, count, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronizes a bounded list of workspace files over the dev channel with path/symlink escape rejection and SHA-256 verification.
    /// Disabled unless <see cref="McpServerConfig.EnableDevChannel"/> is explicitly enabled.
    /// </summary>
    /// <param name="relativePaths">Relative file paths within <see cref="McpServerConfig.WorkspaceRoot"/>.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The verified <see cref="GuestSyncResult"/>.</returns>
    /// <exception cref="UnauthorizedAccessException">Thrown when the dev channel is disabled or a path escapes the workspace root.</exception>
    public async Task<GuestSyncResult> SyncGuestFilesAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        EnsureDevChannelEnabled("guest_sync");
        MelodyGuestChannelClient guest = await RequireGuestChannelAsync(cancellationToken).ConfigureAwait(false);
        return await guest.SyncFilesAsync(_config.WorkspaceRoot, relativePaths, _config.MaxSyncTotalBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Triggers an incremental rebuild inside the Melody guest over the dev channel.
    /// Disabled unless <see cref="McpServerConfig.EnableDevChannel"/> is explicitly enabled.
    /// </summary>
    /// <param name="target">Optional build target.</param>
    /// <param name="restartAfterBuild">Whether to activate/restart the built generation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The <see cref="GuestRebuildResult"/>.</returns>
    /// <exception cref="UnauthorizedAccessException">Thrown when the dev channel is disabled.</exception>
    public async Task<GuestRebuildResult> RebuildGuestAsync(string? target = null, bool restartAfterBuild = true, CancellationToken cancellationToken = default)
    {
        using var lease = await EnterSessionAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken = lease.Token;
        EnsureDevChannelEnabled("guest_rebuild");
        MelodyGuestChannelClient guest = await RequireGuestChannelAsync(cancellationToken).ConfigureAwait(false);
        return await guest.RebuildAsync(target, restartAfterBuild, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops any managed QEMU process, disposes all transports, and deletes the private screenshot temp directory if owned.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_qemuProcess is not null)
            {
                await TerminateProcessAsync(_qemuProcess, CancellationToken.None).ConfigureAwait(false);
                _qemuProcess.Dispose();
                _qemuProcess = null;
            }

            await DisposeClientsLockedAsync().ConfigureAwait(false);
            await _serialBuffer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
            _lifetimeCts.Dispose();
        }

        try
        {
            if (Directory.Exists(_screenshotDirectory))
            {
                SafePathValidator.ValidateDirectoryPath(_screenshotDirectory);
                Directory.Delete(_screenshotDirectory, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup; never follow a replaced screenshot directory.
        }
    }

    private void EnsureDevChannelEnabled(string operationName)
    {
        if (!_config.EnableDevChannel)
        {
            throw new UnauthorizedAccessException(
                $"Operation '{operationName}' is disabled because the dev channel is not enabled. Start XenoAtom.Qmp.McpServer with --enable-dev-channel to allow dev-only guest sync and rebuild.");
        }
    }

    private async Task<QmpClient> RequireQmpClientAsync(CancellationToken cancellationToken)
    {
        await TryAutoAttachConfiguredEndpointsLockedAsync(cancellationToken).ConfigureAwait(false);

        QmpClient? qmp = _qmpClient;
        if (qmp is null || !qmp.IsConnected)
        {
            throw new InvalidOperationException("No active QMP connection. Start a VM with vm_start or configure --qmp.");
        }

        return qmp;
    }

    private async Task<MelodyGuestChannelClient> RequireGuestChannelAsync(CancellationToken cancellationToken)
    {
        await TryAutoAttachConfiguredEndpointsLockedAsync(cancellationToken).ConfigureAwait(false);

        MelodyGuestChannelClient? guest = _guestChannel;
        if (guest is null || !guest.IsConnected)
        {
            throw new InvalidOperationException("No active Melody guest channel connection. Configure --guest-channel or launch a VM with --enable-dev-channel.");
        }

        return guest;
    }

    private async Task TryAutoAttachConfiguredEndpointsLockedAsync(CancellationToken cancellationToken)
    {
        bool needsQmp = _qmpClient is not { IsConnected: true } && !string.IsNullOrWhiteSpace(_config.QmpEndpoint);
        bool needsSerial = !_serialBuffer.IsConnected && !string.IsNullOrWhiteSpace(_config.SerialEndpoint);
        bool needsGuest = _guestChannel is not { IsConnected: true } && !string.IsNullOrWhiteSpace(_config.GuestChannelEndpoint);

        if (!needsQmp && !needsSerial && !needsGuest)
        {
            return;
        }

        await ConnectConfiguredEndpointsLockedAsync(cancellationToken, bestEffort: true).ConfigureAwait(false);
    }

    private async Task ConnectConfiguredEndpointsLockedAsync(CancellationToken cancellationToken, bool bestEffort = false)
    {
        if (_qmpClient is not { IsConnected: true } && !string.IsNullOrWhiteSpace(_config.QmpEndpoint))
        {
            try
            {
                EndPoint ep = EndpointParser.Parse(_config.QmpEndpoint);
                if (_qmpClient is not null)
                {
                    await _qmpClient.DisposeAsync().ConfigureAwait(false);
                    _qmpClient = null;
                }

                _qmpClient = await QmpClient.ConnectAsync(ep, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (bestEffort && ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Configured QMP endpoint '{Endpoint}' is not yet reachable.", _config.QmpEndpoint);
            }
        }

        if (!_serialBuffer.IsConnected && !string.IsNullOrWhiteSpace(_config.SerialEndpoint))
        {
            try
            {
                EndPoint ep = EndpointParser.Parse(_config.SerialEndpoint);
                await _serialBuffer.ConnectAsync(ep, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (bestEffort && ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Configured serial endpoint '{Endpoint}' is not yet reachable.", _config.SerialEndpoint);
            }
        }

        if (_guestChannel is not { IsConnected: true } && !string.IsNullOrWhiteSpace(_config.GuestChannelEndpoint))
        {
            try
            {
                EndPoint ep = EndpointParser.Parse(_config.GuestChannelEndpoint);
                if (_guestChannel is not null)
                {
                    await _guestChannel.DisposeAsync().ConfigureAwait(false);
                    _guestChannel = null;
                }

                _guestChannel = await MelodyGuestChannelClient.ConnectAsync(ep, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (bestEffort && ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Configured guest channel endpoint '{Endpoint}' is not yet reachable.", _config.GuestChannelEndpoint);
            }
        }
    }

    private async Task LaunchManagedQemuLockedAsync(QemuLaunchRequest request, CancellationToken cancellationToken)
    {
        QemuLaunchPlan plan = QemuArgumentBuilder.Build(request, _config.QemuBinaryPath);
        _logger.LogInformation("Launching QEMU profile '{Profile}' using '{Binary}'.", request.Profile, plan.BinaryPath);

        var psi = new ProcessStartInfo
        {
            FileName = plan.BinaryPath,
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (string arg in plan.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var stderrCapture = new StringBuilder();
        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start QEMU binary '{plan.BinaryPath}'.");
            _qemuProcess = process;
            // Drain both redirected pipes in bounded chunks: QEMU output must
            // neither block the child nor leak onto MCP's protocol stdout.
            _ = DrainProcessOutputAsync(process.StandardOutput, null);
            _ = DrainProcessOutputAsync(process.StandardError, stderrCapture);
            Volatile.Write(ref _displayWidth, request.DisplayWidth);
            Volatile.Write(ref _displayHeight, request.DisplayHeight);
            _qmpClient = await ConnectQmpWithRetryAsync(plan.QmpEndPoint, process, stderrCapture, cancellationToken).ConfigureAwait(false);

            if (plan.SerialEndPoint is not null)
            {
                await ConnectSerialWithRetryAsync(plan.SerialEndPoint, process, cancellationToken).ConfigureAwait(false);
            }

            if (plan.GuestChannelEndPoint is not null)
            {
                await ConnectGuestChannelWithRetryAsync(plan.GuestChannelEndPoint, process, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await TerminateProcessAsync(process, CancellationToken.None).ConfigureAwait(false);
            process.Dispose();
            _qemuProcess = null;
            await DisposeClientsLockedAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<QmpClient> ConnectQmpWithRetryAsync(
        IPEndPoint qmpEndPoint,
        Process qemuProcess,
        StringBuilder stderrCapture,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        Exception? lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (qemuProcess.HasExited)
            {
                string stderr;
                lock (stderrCapture)
                {
                    stderr = stderrCapture.ToString().Trim();
                }

                throw new InvalidOperationException($"QEMU exited prematurely with code {qemuProcess.ExitCode}. {stderr}");
            }

            try
            {
                return await QmpClient.ConnectAsync(qmpEndPoint, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                lastError = ex;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                lastError = ex;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException($"Timed out connecting to QEMU QMP socket at {qmpEndPoint}.", lastError);
    }

    private async Task ConnectSerialWithRetryAsync(IPEndPoint serialEndPoint, Process qemuProcess, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !qemuProcess.HasExited)
        {
            try
            {
                await _serialBuffer.ConnectAsync(serialEndPoint, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        throw new TimeoutException($"Timed out connecting to QEMU serial socket at {serialEndPoint}.");
    }

    private async Task ConnectGuestChannelWithRetryAsync(IPEndPoint guestEndPoint, Process qemuProcess, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !qemuProcess.HasExited)
        {
            try
            {
                _guestChannel = await MelodyGuestChannelClient.ConnectAsync(guestEndPoint, cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        throw new TimeoutException($"Timed out connecting to QEMU guest channel at {guestEndPoint}.");
    }

    private async Task CleanupDeadHandlesLockedAsync()
    {
        if (_qemuProcess is not null && _qemuProcess.HasExited)
        {
            _qemuProcess.Dispose();
            _qemuProcess = null;
        }

        if (_qmpClient is not null && !_qmpClient.IsConnected)
        {
            await _qmpClient.DisposeAsync().ConfigureAwait(false);
            _qmpClient = null;
        }

        if (_guestChannel is not null && !_guestChannel.IsConnected)
        {
            await _guestChannel.DisposeAsync().ConfigureAwait(false);
            _guestChannel = null;
        }
    }

    private async Task DisposeClientsLockedAsync()
    {
        if (_qmpClient is not null)
        {
            await _qmpClient.DisposeAsync().ConfigureAwait(false);
            _qmpClient = null;
        }

        if (_guestChannel is not null)
        {
            await _guestChannel.DisposeAsync().ConfigureAwait(false);
            _guestChannel = null;
        }

        await _serialBuffer.DetachAsync().ConfigureAwait(false);
    }

    private bool IsManagedProcessRunning()
    {
        Process? proc = _qemuProcess;
        if (proc is null)
        {
            return false;
        }

        try
        {
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task TerminateProcessAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            if (process.HasExited)
            {
                return;
            }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                // Fall through to force kill.
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore wait timeout after Kill.
                }
            }
        }
        catch
        {
            // Ignore process race conditions if already exited.
        }
    }

    private static QmpInputButton ParseButton(string button)
    {
        if (string.IsNullOrWhiteSpace(button))
        {
            return QmpInputButton.Left;
        }

        return button.Trim().ToLowerInvariant() switch
        {
            "left" => QmpInputButton.Left,
            "middle" => QmpInputButton.Middle,
            "right" => QmpInputButton.Right,
            "wheel-up" or "wheel_up" or "up" => QmpInputButton.WheelUp,
            "wheel-down" or "wheel_down" or "down" => QmpInputButton.WheelDown,
            "side" => QmpInputButton.Side,
            "extra" => QmpInputButton.Extra,
            _ => throw new ArgumentException(
                $"Unsupported pointer button '{button}'. Expected 'left', 'middle', 'right', 'wheel-up', 'wheel-down', 'side', or 'extra'.",
                nameof(button)),
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp file cleanup.
        }
    }

    private async Task<byte[]> ReadScreenshotAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = SafePathValidator.OpenValidatedRead(_screenshotDirectory, Path.GetFileName(path));
        long length = stream.Length;
        if (length > PpmToPngConverter.MaxPixelCount * 6 + 65536)
            throw new InvalidDataException("Screenshot file exceeds the maximum supported size.");
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Screenshot changed size while being read.");
        return bytes;
    }

    private async Task SendButtonGestureAsync(QmpClient qmp, QmpInputButton button, QmpInputEvent[]? motion, CancellationToken token)
    {
        bool succeeded = false;
        try
        {
            await qmp.SendInputEventsAsync(new QmpInputEvent[] { new QmpButtonEvent(button, down: true) }, cancellationToken: token).ConfigureAwait(false);
            if (motion is not null)
                await qmp.SendInputEventsAsync(motion, cancellationToken: token).ConfigureAwait(false);
            succeeded = true;
        }
        finally
        {
            // A cancellation or rejected motion must not leave the guest dragging.
            using var releaseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await qmp.SendInputEventsAsync(new QmpInputEvent[] { new QmpButtonEvent(button, down: false) },
                    cancellationToken: releaseCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!succeeded)
            {
                _logger.LogDebug(ex, "Unable to release pointer button after a failed gesture.");
            }
        }
    }

    private async Task DrainProcessOutputAsync(StreamReader reader, StringBuilder? capture)
    {
        char[] buffer = new char[1024];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, _lifetimeToken).ConfigureAwait(false)) != 0)
            {
                if (capture is null) continue;
                lock (capture)
                {
                    capture.Append(buffer, 0, Math.Min(read, 4096 - capture.Length));
                }
                _logger.LogDebug("QEMU stderr: {Text}", new string(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Process teardown closes its redirected streams.
        }
    }

    private async Task<SessionLease> EnterSessionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        bool acquired = false;
        try
        {
            await _lifecycleLock.WaitAsync(cts.Token).ConfigureAwait(false);
            acquired = true;
            // Disposal cancels the operations already started. A waiter that gets the lock before it sees that must end the same way.
            cts.Token.ThrowIfCancellationRequested();
            return new SessionLease(_lifecycleLock, cts);
        }
        catch
        {
            if (acquired) _lifecycleLock.Release();
            cts.Dispose();
            throw;
        }
    }

    private readonly struct SessionLease(SemaphoreSlim semaphore, CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;
        public void Dispose()
        {
            semaphore.Release();
            cts.Dispose();
        }
    }
}
