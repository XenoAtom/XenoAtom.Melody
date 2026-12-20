namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Interactive Melody OS V1 diagnostic console renderer that rasterizes <see cref="DiagnosticDashboardState"/>
/// into a pre-allocated RGBA8 staging surface (zero per-frame allocations in steady state) and presents it
/// through an <see cref="IDisplaySwapchain"/> (Vulkan Lavapipe/DRM, GBM/Vulkan, or headless diagnostic mode).
/// </summary>
public sealed class MelodyDiagnosticRenderer : IDisposable
{
    private readonly IDisplaySwapchain _swapchain;
    private readonly bool _ownsSwapchain;
    private readonly byte[] _canvasBuffer;
    private readonly int _canvasStride;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="MelodyDiagnosticRenderer"/> targeting <paramref name="swapchain"/>.
    /// </summary>
    /// <param name="swapchain">The display swapchain used to upload and present frames.</param>
    /// <param name="state">Optional initial dashboard state; if <see langword="null"/>, a default state is created.</param>
    /// <param name="ownsSwapchain">When <see langword="true"/>, disposing this renderer also disposes <paramref name="swapchain"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="swapchain"/> is <see langword="null"/>.</exception>
    public MelodyDiagnosticRenderer(
        IDisplaySwapchain swapchain,
        DiagnosticDashboardState? state = null,
        bool ownsSwapchain = false)
    {
        ArgumentNullException.ThrowIfNull(swapchain);
        _swapchain = swapchain;
        _ownsSwapchain = ownsSwapchain;
        State = state ?? new DiagnosticDashboardState();

        _canvasStride = checked(swapchain.Width * 4);
        _canvasBuffer = new byte[checked(_canvasStride * swapchain.Height)];

        // Center initial pointer inside the active display dimensions.
        State.OnPointerMove(swapchain.Width / 2, swapchain.Height / 2, swapchain.Width, swapchain.Height);
        State.UpdateFromMetrics(swapchain.Metrics);
    }

    /// <summary>Gets the underlying display swapchain.</summary>
    public IDisplaySwapchain Swapchain => _swapchain;

    /// <summary>Gets the live mutable diagnostic dashboard state.</summary>
    public DiagnosticDashboardState State { get; }

    /// <summary>Gets a read-only view of the most recently rasterized RGBA8 canvas bytes.</summary>
    public ReadOnlySpan<byte> CanvasRgba => _canvasBuffer;

    /// <summary>
    /// Updates pointer position and button hover state relative to the swapchain resolution.
    /// </summary>
    /// <param name="x">Pointer X coordinate in pixels.</param>
    /// <param name="y">Pointer Y coordinate in pixels.</param>
    public void HandlePointerMove(int x, int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        State.OnPointerMove(x, y, _swapchain.Width, _swapchain.Height);
    }

    /// <summary>
    /// Handles a primary pointer button press or release at the current pointer coordinates.
    /// </summary>
    /// <param name="pressed"><see langword="true"/> on press; <see langword="false"/> on release.</param>
    /// <returns>The clicked <see cref="DiagnosticButtonId"/>, or <see langword="null"/>.</returns>
    public DiagnosticButtonId? HandlePointerButton(bool pressed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return State.OnPointerButton(pressed, _swapchain.Width, _swapchain.Height);
    }

    /// <summary>
    /// Handles a keyboard input event and updates the dashboard input monitor and typed buffer.
    /// </summary>
    /// <param name="keyName">Logical key name (for example <c>"KEY_A"</c>).</param>
    /// <param name="character">Optional printable ASCII character.</param>
    public void HandleKeyInput(string keyName, char? character = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        State.OnKeyInput(keyName, character);
    }

    /// <summary>
    /// Renders one live animated frame of the Melody OS V1 diagnostic console and presents it via <see cref="Swapchain"/>.
    /// </summary>
    /// <returns>The updated <see cref="DisplayMetrics"/> after presentation.</returns>
    public DisplayMetrics RenderFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var frame = _swapchain.AcquireFrame();
        State.FrameIndex = frame.FrameIndex;

        DiagnosticSurfaceCanvas.RenderDashboard(_canvasBuffer, _swapchain.Width, _swapchain.Height, State);
        _swapchain.UploadRgbaFrame(in frame, _canvasBuffer, _canvasStride);
        _swapchain.PresentFrame(in frame);

        var metrics = _swapchain.Metrics;
        State.UpdateFromMetrics(in metrics);
        return metrics;
    }

    /// <summary>
    /// Disposes the renderer and optionally its underlying <see cref="Swapchain"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsSwapchain)
        {
            _swapchain.Dispose();
        }
    }
}
