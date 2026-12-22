using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Color theme presets for the Melody OS V1 diagnostic console UI.
/// </summary>
public enum DiagnosticTheme
{
    /// <summary>Deep midnight navy with bright cyan and emerald accents.</summary>
    MidnightCyan = 0,

    /// <summary>Classic high-contrast dark slate with warm amber accents.</summary>
    AmberTerminal = 1,

    /// <summary>High-contrast daylight theme with crisp dark ink on bright canvas.</summary>
    HighContrastLight = 2,
}

/// <summary>
/// Interactive control button identifiers rendered on the Melody OS V1 diagnostic dashboard.
/// </summary>
public enum DiagnosticButtonId
{
    /// <summary>Increments the ping counter and updates the status banner for live click verification.</summary>
    Ping = 0,

    /// <summary>Cycles <see cref="DiagnosticDashboardState.Theme"/> to produce an unmistakable full-screen visual change.</summary>
    CycleTheme = 1,

    /// <summary>Flags an in-guest self-build request and updates the self-build status panel.</summary>
    Rebuild = 2,

    /// <summary>Triggers the offline in-guest .NET SDK self-test verification.</summary>
    SelfTest = 3,
}

/// <summary>
/// Integer axis-aligned pixel rectangle used for layout and pointer hit-testing.
/// </summary>
/// <param name="X">Left X coordinate in pixels.</param>
/// <param name="Y">Top Y coordinate in pixels.</param>
/// <param name="Width">Rectangle width in pixels.</param>
/// <param name="Height">Rectangle height in pixels.</param>
public readonly record struct DiagnosticRect(int X, int Y, int Width, int Height)
{
    /// <summary>Returns whether point (<paramref name="px"/>, <paramref name="py"/>) lies within this rectangle.</summary>
    public bool Contains(int px, int py) =>
        Width > 0 && Height > 0 && px >= X && py >= Y &&
        (long)px < (long)X + Width && (long)py < (long)Y + Height;
}

/// <summary>
/// Mutable state backing the interactive Melody OS V1 Vulkan/DRM diagnostic dashboard.
/// Tracks system metadata, live frame metrics, pointer coordinates, button clicks, theme state,
/// recent key events, and a typed text buffer.
/// </summary>
public sealed class DiagnosticDashboardState
{
    private const int MaxKeyEvents = 8;
    private const int MaxTypedChars = 64;

    private readonly string[] _recentKeys = new string[MaxKeyEvents];
    private readonly char[] _typedBuffer = new char[MaxTypedChars];
    private int _recentKeyCount;
    private int _typedLength;

    /// <summary>Gets or sets the active OS generation identifier.</summary>
    public string GenerationId { get; set; } = "gen-0001";

    /// <summary>Gets or sets the kernel release and security feature summary.</summary>
    public string KernelSummary { get; set; } = "Linux 6.12+ (Landlock/Seccomp/DRM)";

    /// <summary>Gets or sets the active Vulkan presentation backend label.</summary>
    public string VulkanBackendName { get; set; } = "Lavapipe/DRM";

    /// <summary>Gets or sets the Vulkan physical device name.</summary>
    public string GpuDeviceName { get; set; } = "llvmpipe";

    /// <summary>Gets or sets the active DRM output mode description.</summary>
    public string DrmModeDescription { get; set; } = "1280x720@60Hz (Atomic KMS)";

    /// <summary>Gets or sets an optional concise display/GPU status or fallback diagnostic note.</summary>
    public string DisplayDiagnosticNote { get; set; } = string.Empty;

    /// <summary>Gets or sets the .NET runtime version summary.</summary>
    public string RuntimeVersion { get; set; } = $".NET {Environment.Version}";

    /// <summary>Gets or sets the current in-guest self-build status summary.</summary>
    public string SelfBuildStatus { get; set; } = "READY (offline SDK verified)";

    /// <summary>Gets or sets the application frame shown in <see cref="DiagnosticSurfaceCanvas.GetAppSurfaceRect"/>, if any.</summary>
    public ClientSurfaceFrame? AppFrame { get; set; }

    /// <summary>Gets or sets the current rendered frame counter.</summary>
    public ulong FrameIndex { get; set; }

    /// <summary>Gets or sets the smoothed frames-per-second measurement.</summary>
    public double Fps { get; set; }

    /// <summary>Gets or sets the last frame duration in milliseconds.</summary>
    public double LastFrameTimeMs { get; set; }

    /// <summary>Gets or sets the last frame CPU copy byte count.</summary>
    public long CopiedBytes { get; set; }

    /// <summary>Gets or sets the active visual color theme.</summary>
    public DiagnosticTheme Theme { get; set; } = DiagnosticTheme.MidnightCyan;

    /// <summary>Gets or sets the current pointer X coordinate in display pixels.</summary>
    public int PointerX { get; set; } = 640;

    /// <summary>Gets or sets the current pointer Y coordinate in display pixels.</summary>
    public int PointerY { get; set; } = 360;

    /// <summary>Gets or sets whether the primary pointer button is currently pressed.</summary>
    public bool PointerDown { get; set; }

    /// <summary>Gets the currently hovered interactive button, if any.</summary>
    public DiagnosticButtonId? HoveredButton { get; private set; }

    /// <summary>Gets the number of times the PING button has been clicked.</summary>
    public int PingCount { get; private set; }

    /// <summary>Gets the number of times the REBUILD button has been clicked.</summary>
    public int RebuildRequestCount { get; private set; }

    /// <summary>Gets the number of times the SELF-TEST button has been clicked.</summary>
    public int SelfTestRequestCount { get; private set; }

    /// <summary>Gets the most recent interactive action message displayed on the dashboard.</summary>
    public string LastActionMessage { get; private set; } = "AWAITING INPUT (CLICK BUTTON OR TYPE)";

    /// <summary>Gets the number of recorded recent keyboard events.</summary>
    public int RecentKeyEventCount => _recentKeyCount;

    /// <summary>Gets the typed text buffer as a read-only character span.</summary>
    public ReadOnlySpan<char> TypedText => _typedBuffer.AsSpan(0, _typedLength);

    /// <summary>Gets the typed text buffer as a string.</summary>
    public string TypedTextString => new(_typedBuffer, 0, _typedLength);

    /// <summary>
    /// Gets the recent key event entry at <paramref name="index"/> (0 is oldest, <see cref="RecentKeyEventCount"/> - 1 is newest).
    /// </summary>
    /// <param name="index">Zero-based index.</param>
    /// <returns>The recorded key event string.</returns>
    public string GetRecentKeyEvent(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _recentKeyCount);
        return _recentKeys[index];
    }

    /// <summary>
    /// Updates pointer position and hover state for a display of size <paramref name="surfaceWidth"/> by <paramref name="surfaceHeight"/>.
    /// </summary>
    /// <param name="x">Pointer X coordinate in pixels.</param>
    /// <param name="y">Pointer Y coordinate in pixels.</param>
    /// <param name="surfaceWidth">Active display width in pixels.</param>
    /// <param name="surfaceHeight">Active display height in pixels.</param>
    public void OnPointerMove(int x, int y, int surfaceWidth, int surfaceHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(surfaceWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(surfaceHeight);
        PointerX = Math.Clamp(x, 0, Math.Max(0, surfaceWidth - 1));
        PointerY = Math.Clamp(y, 0, Math.Max(0, surfaceHeight - 1));
        HoveredButton = DiagnosticSurfaceCanvas.HitTestButton(surfaceWidth, surfaceHeight, PointerX, PointerY);
    }

    /// <summary>
    /// Processes a primary pointer button press or release at the current <see cref="PointerX"/>/<see cref="PointerY"/>.
    /// Pressing inside an interactive button triggers its action immediately and returns the activated <see cref="DiagnosticButtonId"/>.
    /// </summary>
    /// <param name="pressed"><see langword="true"/> on button press; <see langword="false"/> on release.</param>
    /// <param name="surfaceWidth">Active display width in pixels.</param>
    /// <param name="surfaceHeight">Active display height in pixels.</param>
    /// <returns>The activated <see cref="DiagnosticButtonId"/> on press hit, or <see langword="null"/>.</returns>
    public DiagnosticButtonId? OnPointerButton(bool pressed, int surfaceWidth, int surfaceHeight)
    {
        bool wasDown = PointerDown;
        PointerDown = pressed;
        HoveredButton = DiagnosticSurfaceCanvas.HitTestButton(surfaceWidth, surfaceHeight, PointerX, PointerY);

        if (pressed && !wasDown && HoveredButton is { } hitButton)
        {
            ActivateButton(hitButton);
            return hitButton;
        }

        return null;
    }

    /// <summary>
    /// Programmatically activates one of the interactive dashboard buttons.
    /// </summary>
    /// <param name="button">The button to activate.</param>
    public void ActivateButton(DiagnosticButtonId button)
    {
        switch (button)
        {
            case DiagnosticButtonId.Ping:
                PingCount++;
                LastActionMessage = $"PING #{PingCount} OK @ FRAME {FrameIndex}";
                break;

            case DiagnosticButtonId.CycleTheme:
                Theme = (DiagnosticTheme)(((int)Theme + 1) % 3);
                LastActionMessage = $"THEME -> {GetThemeDisplayName(Theme)}";
                break;

            case DiagnosticButtonId.Rebuild:
                RebuildRequestCount++;
                SelfBuildStatus = $"REBUILD #{RebuildRequestCount} QUEUED";
                LastActionMessage = $"REBUILD #{RebuildRequestCount} REQUESTED";
                break;

            case DiagnosticButtonId.SelfTest:
                SelfTestRequestCount++;
                LastActionMessage = $"SELF-TEST #{SelfTestRequestCount} REQUESTED";
                break;
        }
    }

    /// <summary>
    /// Records a keyboard event and updates the live typed text buffer (supporting printable ASCII, Backspace, Enter, and Escape).
    /// </summary>
    /// <param name="keyName">Logical key name (for example <c>"KEY_A"</c>, <c>"KEY_ENTER"</c>, <c>"KEY_BACKSPACE"</c>).</param>
    /// <param name="character">Optional printable ASCII character produced by the key.</param>
    public void OnKeyInput(string keyName, char? character = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);

        if (_recentKeyCount < MaxKeyEvents)
        {
            _recentKeys[_recentKeyCount++] = keyName;
        }
        else
        {
            Array.Copy(_recentKeys, 1, _recentKeys, 0, MaxKeyEvents - 1);
            _recentKeys[MaxKeyEvents - 1] = keyName;
        }

        if (string.Equals(keyName, "KEY_BACKSPACE", StringComparison.OrdinalIgnoreCase) || character == '\b')
        {
            if (_typedLength > 0)
            {
                _typedLength--;
            }

            LastActionMessage = "KEY: BACKSPACE";
            return;
        }

        if (string.Equals(keyName, "KEY_ESC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(keyName, "KEY_ESCAPE", StringComparison.OrdinalIgnoreCase) || character == '\u001B')
        {
            _typedLength = 0;
            LastActionMessage = "INPUT BUFFER CLEARED";
            return;
        }

        if (string.Equals(keyName, "KEY_ENTER", StringComparison.OrdinalIgnoreCase) || character == '\r' || character == '\n')
        {
            LastActionMessage = _typedLength > 0
                ? $"SUBMITTED: {TypedTextString}"
                : "KEY: ENTER";
            return;
        }

        if (character is >= ' ' and <= '~')
        {
            if (_typedLength < MaxTypedChars)
            {
                _typedBuffer[_typedLength++] = character.Value;
            }
            else
            {
                Array.Copy(_typedBuffer, 1, _typedBuffer, 0, MaxTypedChars - 1);
                _typedBuffer[MaxTypedChars - 1] = character.Value;
            }

            LastActionMessage = $"TYPED '{character.Value}' ({keyName})";
        }
        else
        {
            LastActionMessage = $"KEY EVENT: {keyName}";
        }
    }

    /// <summary>
    /// Synchronizes display telemetry fields from a <see cref="DisplayMetrics"/> snapshot.
    /// </summary>
    /// <param name="metrics">The latest swapchain metrics.</param>
    public void UpdateFromMetrics(in DisplayMetrics metrics)
    {
        VulkanBackendName = metrics.BackendName;
        GpuDeviceName = metrics.DeviceName;
        FrameIndex = metrics.FrameCount;
        LastFrameTimeMs = metrics.LastFrameTimeMs;
        CopiedBytes = metrics.CopiedBytes;

        if (metrics.LastFrameTimeMs > 0.001)
        {
            double instantFps = 1000.0 / metrics.LastFrameTimeMs;
            Fps = Fps <= 0.0 ? instantFps : (Fps * 0.85) + (instantFps * 0.15);
        }
    }

    /// <summary>
    /// Returns a human-readable uppercase label for <paramref name="theme"/>.
    /// </summary>
    /// <param name="theme">The theme value.</param>
    /// <returns>Display name string.</returns>
    public static string GetThemeDisplayName(DiagnosticTheme theme) => theme switch
    {
        DiagnosticTheme.MidnightCyan => "MIDNIGHT CYAN",
        DiagnosticTheme.AmberTerminal => "AMBER TERMINAL",
        DiagnosticTheme.HighContrastLight => "HIGH CONTRAST LIGHT",
        _ => "UNKNOWN",
    };
}
