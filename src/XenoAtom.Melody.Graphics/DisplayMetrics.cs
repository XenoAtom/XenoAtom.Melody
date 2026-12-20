using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// Identifies the active display presentation backend.
/// </summary>
public enum DisplayBackendKind
{
    /// <summary>Software Vulkan (Lavapipe) offscreen rendering with CPU readback copy into DRM dumb buffers.</summary>
    LavapipeDrm,

    /// <summary>Software Vulkan (Lavapipe) offscreen/headless diagnostic rendering without a DRM scanout node.</summary>
    LavapipeHeadless,

    /// <summary>Pure CPU headless software swapchain for deterministic host testing when no Vulkan loader is present.</summary>
    SoftwareHeadless,

    /// <summary>Qualified hardware or Venus zero-copy GBM <c>dma-buf</c> + Vulkan + Atomic KMS swapchain.</summary>
    GbmVulkanDrm,
}

/// <summary>
/// Telemetry snapshot describing the active display output and recent frame presentation performance.
/// </summary>
/// <param name="Width">Display width in pixels.</param>
/// <param name="Height">Display height in pixels.</param>
/// <param name="RefreshHz">Nominal display refresh rate in Hz (or 0 in headless mode).</param>
/// <param name="BackendKind">The active swapchain backend kind.</param>
/// <param name="BackendName">Human-readable backend identifier (for example <c>"Lavapipe/DRM"</c> or <c>"GBM/Vulkan"</c>).</param>
/// <param name="DeviceName">Vulkan physical device or software renderer name.</param>
/// <param name="FrameCount">Total number of frames presented so far.</param>
/// <param name="LastFrameTimeMs">Elapsed wall-clock duration of the most recent frame in milliseconds.</param>
/// <param name="CopiedBytes">Number of pixel bytes copied on the CPU during the most recent present (0 for zero-copy GBM).</param>
public readonly record struct DisplayMetrics(
    int Width,
    int Height,
    int RefreshHz,
    DisplayBackendKind BackendKind,
    string BackendName,
    string DeviceName,
    ulong FrameCount,
    double LastFrameTimeMs,
    long CopiedBytes);

/// <summary>
/// Zero-allocation value handle representing an acquired swapchain frame ready for rendering and presentation.
/// </summary>
public readonly record struct DisplayFrame
{
    internal IDisplaySwapchain? Owner { get; init; }

    /// <summary>
    /// Initializes a new <see cref="DisplayFrame"/> descriptor.
    /// </summary>
    /// <param name="frameIndex">Monotonic frame sequence number.</param>
    /// <param name="bufferIndex">Swapchain buffer slot index.</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="pixelFormat">Target DRM scanout pixel format.</param>
    /// <param name="vulkanImage">Backing Vulkan image handle (or default in pure-software headless mode).</param>
    /// <param name="acquireTimestamp">High-resolution <see cref="System.Diagnostics.Stopwatch"/> timestamp at acquire time.</param>
    public DisplayFrame(
        ulong frameIndex,
        int bufferIndex,
        int width,
        int height,
        DrmPixelFormat pixelFormat,
        vulkan.VkImage vulkanImage,
        long acquireTimestamp)
    {
        FrameIndex = frameIndex;
        BufferIndex = bufferIndex;
        Width = width;
        Height = height;
        PixelFormat = pixelFormat;
        VulkanImage = vulkanImage;
        AcquireTimestamp = acquireTimestamp;
    }

    /// <summary>Gets the monotonic frame sequence number.</summary>
    public ulong FrameIndex { get; }

    /// <summary>Gets the swapchain buffer slot index.</summary>
    public int BufferIndex { get; }

    /// <summary>Gets the frame width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the frame height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the scanout pixel format.</summary>
    public DrmPixelFormat PixelFormat { get; }

    /// <summary>Gets the backing Vulkan <see cref="vulkan.VkImage"/> for GPU rendering or uploads.</summary>
    public vulkan.VkImage VulkanImage { get; }

    /// <summary>Gets the <see cref="System.Diagnostics.Stopwatch"/> timestamp recorded when the frame was acquired.</summary>
    public long AcquireTimestamp { get; }
}

/// <summary>
/// Configuration options controlling swapchain creation and backend selection.
/// </summary>
public sealed class DisplaySwapchainOptions
{
    /// <summary>Gets or sets the preferred width in pixels (default <c>1280</c>).</summary>
    public int PreferredWidth { get; set; } = 1280;

    /// <summary>Gets or sets the preferred height in pixels (default <c>720</c>).</summary>
    public int PreferredHeight { get; set; } = 720;

    /// <summary>Gets or sets the preferred scanout DRM pixel format (default <see cref="DrmPixelFormat.Xrgb8888"/>).</summary>
    public DrmPixelFormat PreferredFormat { get; set; } = DrmPixelFormat.Xrgb8888;

    /// <summary>Gets or sets an optional explicit DRM primary node path (if <see langword="null"/>, discovered via sysfs).</summary>
    public string? PreferredDrmNodePath { get; set; }

    /// <summary>Gets or sets whether to attempt hardware/Venus <c>GbmVulkanSwapchain</c> before falling back to Lavapipe.</summary>
    public bool AllowHardwareGbm { get; set; } = true;

    /// <summary>Gets or sets whether to run in headless/offscreen mode without opening DRM/KMS.</summary>
    public bool Headless { get; set; }

    /// <summary>Gets or sets whether headless mode may fall back to a pure software buffer when no Vulkan loader is available.</summary>
    public bool AllowSoftwareHeadlessFallback { get; set; } = true;

    /// <summary>Gets or sets the swapchain buffer count (default <c>2</c> for double buffering).</summary>
    public int BufferCount { get; set; } = 2;

    /// <summary>Gets or sets the timeout in milliseconds to wait for KMS page-flip completion (default <c>2000</c> ms).</summary>
    public int PageFlipTimeoutMs { get; set; } = 2000;
}

/// <summary>
/// Contract for a zero-allocation steady-state display swapchain presenting rendered frames to KMS or an offscreen target.
/// </summary>
public interface IDisplaySwapchain : IDisposable
{
    /// <summary>Gets the current display width in pixels.</summary>
    int Width { get; }

    /// <summary>Gets the current display height in pixels.</summary>
    int Height { get; }

    /// <summary>Gets the target DRM pixel format.</summary>
    DrmPixelFormat PixelFormat { get; }

    /// <summary>Gets the active backend kind.</summary>
    DisplayBackendKind BackendKind { get; }

    /// <summary>Gets the latest presentation telemetry snapshot.</summary>
    DisplayMetrics Metrics { get; }

    /// <summary>
    /// Acquires the next back-buffer frame slot for rendering without allocating in steady state.
    /// </summary>
    /// <returns>The acquired <see cref="DisplayFrame"/>.</returns>
    DisplayFrame AcquireFrame();

    /// <summary>
    /// Uploads an RGBA8 pixel buffer (<c>width * 4</c> bytes per row) into the acquired frame's backing image.
    /// </summary>
    /// <param name="frame">The frame previously returned by <see cref="AcquireFrame"/>.</param>
    /// <param name="rgbaPixels">Source RGBA8 pixels.</param>
    /// <param name="srcStride">Source row pitch in bytes.</param>
    void UploadRgbaFrame(in DisplayFrame frame, ReadOnlySpan<byte> rgbaPixels, int srcStride);

    /// <summary>
    /// Clears the acquired frame's backing image to a solid RGBA color (using Vulkan when backed by a Vulkan image).
    /// </summary>
    /// <param name="frame">The frame previously returned by <see cref="AcquireFrame"/>.</param>
    /// <param name="r">Red component in <c>[0, 1]</c>.</param>
    /// <param name="g">Green component in <c>[0, 1]</c>.</param>
    /// <param name="b">Blue component in <c>[0, 1]</c>.</param>
    /// <param name="a">Alpha component in <c>[0, 1]</c>.</param>
    void ClearFrame(in DisplayFrame frame, float r, float g, float b, float a);

    /// <summary>
    /// Presents the acquired frame to the display output (or finishes offscreen readback in headless mode) and updates <see cref="Metrics"/>.
    /// </summary>
    /// <param name="frame">The frame previously returned by <see cref="AcquireFrame"/>.</param>
    void PresentFrame(in DisplayFrame frame);

    /// <summary>
    /// Attempts to copy the most recently presented frame as tightly packed RGBA8 pixels (<c>Width * Height * 4</c> bytes)
    /// for diagnostics or automated verification.
    /// </summary>
    /// <param name="destinationRgba">Destination span receiving tightly packed RGBA8 bytes.</param>
    /// <returns><see langword="true"/> if readback data was available and copied; otherwise <see langword="false"/>.</returns>
    bool TryCopyLastFrameRgba(Span<byte> destinationRgba);
}
