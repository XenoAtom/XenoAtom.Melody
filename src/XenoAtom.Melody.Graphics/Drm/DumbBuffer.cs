using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>
/// Owned RAII Linux DRM dumb scanout buffer with CPU <c>mmap(2)</c> mapping and registered KMS framebuffer ID.
/// </summary>
public sealed unsafe class DumbBuffer : IDisposable
{
    private readonly DrmDevice _device;
    private MemoryMapping? _mapping;
    private uint _framebufferId;
    private uint _gemHandle;
    private bool _disposed;

    private DumbBuffer(
        DrmDevice device,
        int width,
        int height,
        int pitch,
        ulong size,
        DrmPixelFormat format,
        uint gemHandle,
        uint framebufferId,
        MemoryMapping mapping)
    {
        _device = device;
        Width = width;
        Height = height;
        Pitch = pitch;
        Size = size;
        Format = format;
        _gemHandle = gemHandle;
        _framebufferId = framebufferId;
        _mapping = mapping;
    }

    /// <summary>Gets the buffer width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the buffer height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the row stride in bytes returned by the kernel.</summary>
    public int Pitch { get; }

    /// <summary>Gets the total allocated size in bytes.</summary>
    public ulong Size { get; }

    /// <summary>Gets the registered DRM pixel format.</summary>
    public DrmPixelFormat Format { get; }

    /// <summary>Gets the DRM GEM buffer handle.</summary>
    public uint GemHandle => _gemHandle;

    /// <summary>Gets the KMS framebuffer ID registered with <c>drmModeAddFB2</c>/<c>drmModeAddFB</c>.</summary>
    public uint FramebufferId => _framebufferId;

    /// <summary>
    /// Gets a writable <see cref="Span{T}"/> view over the mapped dumb-buffer memory.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if this <see cref="DumbBuffer"/> has been disposed.</exception>
    public Span<byte> Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed || _mapping is null, this);
            return _mapping.AsSpan();
        }
    }

    /// <summary>
    /// Allocates a DRM dumb buffer, registers it as a KMS framebuffer, and maps it into process memory.
    /// </summary>
    /// <param name="device">The open DRM primary device.</param>
    /// <param name="width">Requested width in pixels.</param>
    /// <param name="height">Requested height in pixels.</param>
    /// <param name="format">Requested 32-bit scanout DRM pixel format (default <see cref="DrmPixelFormat.Xrgb8888"/>).</param>
    /// <returns>An owned <see cref="DumbBuffer"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="device"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="width"/> or <paramref name="height"/> is not positive.</exception>
    /// <exception cref="NotSupportedException">Thrown when <paramref name="format"/> is not a supported scanout format.</exception>
    /// <exception cref="InvalidOperationException">Thrown when kernel buffer creation, framebuffer registration, or mapping fails.</exception>
    public static DumbBuffer Create(
        DrmDevice device,
        int width,
        int height,
        DrmPixelFormat format = DrmPixelFormat.Xrgb8888)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _ = PixelBlit.GetRgbaByteCount(width, height);

        if (!DrmPixelFormatInfo.IsSupportedForScanout(format))
        {
            throw new NotSupportedException($"DRM pixel format {DrmPixelFormatInfo.ToFourCcString(format)} is not supported for dumb-buffer scanout.");
        }

        uint bpp = (uint)DrmPixelFormatInfo.GetBitsPerPixel(format);
        using var lease = device.BorrowFd();

        var createRes = DrmIoctl.CreateDumbBuffer(lease.Fd, (uint)width, (uint)height, bpp);
        if (createRes.IsError)
        {
            throw new InvalidOperationException($"DRM_IOCTL_MODE_CREATE_DUMB failed for {width}x{height}@{bpp}bpp: {createRes.Error}.");
        }

        var dumb = createRes.Value;
        uint gemHandle = dumb.Handle;
        uint fbId = 0;
        MemoryMapping? mapping = null;

        try
        {
            ValidateGeometry(width, height, dumb.Pitch, dumb.Size);

            var handles = new FixedArray4<uint>();
            var pitches = new FixedArray4<uint>();
            var offsets = new FixedArray4<uint>();
            handles[0] = gemHandle;
            pitches[0] = dumb.Pitch;
            offsets[0] = 0;

            int rc = libdrm.drmModeAddFB2(
                lease.RawFd,
                (uint)width,
                (uint)height,
                (uint)format,
                handles,
                pitches,
                offsets,
                &fbId,
                flags: 0);

            if (rc != 0)
            {
                if (!CanUseLegacyFramebuffer(format))
                {
                    throw new InvalidOperationException($"drmModeAddFB2 failed for {format}; legacy AddFB cannot represent its channel order.");
                }
                // Fallback to legacy drmModeAddFB for minimal drivers (for example old firmware FBs).
                byte depth = format == DrmPixelFormat.Argb8888 ? (byte)32 : (byte)24;
                rc = libdrm.drmModeAddFB(
                    lease.RawFd,
                    (uint)width,
                    (uint)height,
                    depth,
                    (byte)bpp,
                    dumb.Pitch,
                    gemHandle,
                    &fbId);

                if (rc != 0)
                {
                    throw new InvalidOperationException($"drmModeAddFB2 and drmModeAddFB both failed for {width}x{height} (rc={rc}).");
                }
            }

            var mapOffsetRes = DrmIoctl.MapDumbBuffer(lease.Fd, gemHandle);
            if (mapOffsetRes.IsError)
            {
                throw new InvalidOperationException($"DRM_IOCTL_MODE_MAP_DUMB failed: {mapOffsetRes.Error}.");
            }

            var mmapRes = LinuxIO.MapOwned(
                checked((nuint)dumb.Size),
                MemoryProtection.Read | MemoryProtection.Write,
                MemoryMapFlags.Shared,
                lease.Fd,
                checked((long)mapOffsetRes.Value));

            if (mmapRes.IsError)
            {
                throw new InvalidOperationException($"mmap(2) failed for dumb buffer: {mmapRes.Error}.");
            }

            mapping = mmapRes.Value;
            mapping.AsSpan().Clear();

            return new DumbBuffer(
                device,
                width,
                height,
                (int)dumb.Pitch,
                dumb.Size,
                format,
                gemHandle,
                fbId,
                mapping);
        }
        catch
        {
            mapping?.Dispose();
            if (fbId != 0)
            {
                _ = libdrm.drmModeRmFB(lease.RawFd, fbId);
            }

            if (gemHandle != 0)
            {
                _ = DrmIoctl.DestroyDumbBuffer(lease.Fd, gemHandle);
            }

            throw;
        }
    }

    internal static bool CanUseLegacyFramebuffer(DrmPixelFormat format) =>
        format is DrmPixelFormat.Xrgb8888 or DrmPixelFormat.Argb8888;

    internal static void ValidateGeometry(int width, int height, uint pitch, ulong size)
    {
        _ = PixelBlit.GetRgbaByteCount(width, height);
        ulong rowBytes = (ulong)width * 4;
        if (pitch < rowBytes || pitch > int.MaxValue || size == 0 || size > int.MaxValue ||
            size < (ulong)(height - 1) * pitch + rowBytes)
        {
            throw new InvalidOperationException($"Kernel returned invalid dumb buffer geometry (pitch={pitch}, size={size}).");
        }
    }

    /// <summary>
    /// Unmaps the CPU view, removes the KMS framebuffer, and destroys the underlying DRM GEM dumb buffer.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var mapping = Interlocked.Exchange(ref _mapping, null);
        mapping?.Dispose();

        uint fbId = Interlocked.Exchange(ref _framebufferId, 0);
        uint gemHandle = Interlocked.Exchange(ref _gemHandle, 0);

        if ((fbId != 0 || gemHandle != 0) && _device.TryBorrowFd(out var lease))
        {
            using (lease)
            {
                if (fbId != 0)
                {
                    _ = libdrm.drmModeRmFB(lease.RawFd, fbId);
                }

                if (gemHandle != 0)
                {
                    _ = DrmIoctl.DestroyDumbBuffer(lease.Fd, gemHandle);
                }
            }
        }
    }
}
