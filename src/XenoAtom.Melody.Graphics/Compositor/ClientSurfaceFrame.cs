using XenoAtom.Linux;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Compositor;

/// <summary>
/// The latest frame of a client surface, copied into memory owned by the host so that it can be drawn at any time.
/// </summary>
/// <remarks>
/// Only linear RGBA8 surfaces (<see cref="DrmPixelFormat.Abgr8888"/>) backed by a sealed <c>memfd</c> and not larger than the
/// size given to the constructor are shown. The memory is allocated once, whatever the client submits. Use it from one thread.
/// </remarks>
public sealed class ClientSurfaceFrame
{
    internal delegate LinuxResult<int> ReadBacking(BorrowedFd fd, Span<byte> buffer, long offset);

    private readonly byte[] _pixels;
    private readonly ReadBacking _read;
    private ClientSurfaceEntry? _entry;

    /// <summary>
    /// Initializes a frame for surfaces of at most <paramref name="maxWidth"/> by <paramref name="maxHeight"/> pixels.
    /// </summary>
    /// <param name="maxWidth">Maximum width in pixels.</param>
    /// <param name="maxHeight">Maximum height in pixels.</param>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    public ClientSurfaceFrame(int maxWidth, int maxHeight) : this(maxWidth, maxHeight, LinuxIO.PRead)
    {
    }

    internal ClientSurfaceFrame(int maxWidth, int maxHeight, ReadBacking read)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHeight);
        MaxWidth = maxWidth;
        MaxHeight = maxHeight;
        _pixels = new byte[checked(maxWidth * maxHeight * 4)];
        _read = read;
    }

    /// <summary>Gets the maximum width in pixels.</summary>
    public int MaxWidth { get; }

    /// <summary>Gets the maximum height in pixels.</summary>
    public int MaxHeight { get; }

    /// <summary>Gets the width of the frame in pixels, or 0 when there is none.</summary>
    public int Width { get; private set; }

    /// <summary>Gets the height of the frame in pixels, or 0 when there is none.</summary>
    public int Height { get; private set; }

    /// <summary>Gets the tightly packed RGBA8 pixels of the frame.</summary>
    public ReadOnlySpan<byte> Pixels => _pixels.AsSpan(0, Width * Height * 4);

    /// <summary>
    /// Copies the surface when it was replaced since the last call, or clears the frame when there is none to show.
    /// </summary>
    /// <param name="table">The table of the client surfaces.</param>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="surfaceId">Surface identifier.</param>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> is null.</exception>
    public void Update(CompositorSurfaceTable table, uint clientId, uint surfaceId)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!table.TryGetSurface(clientId, surfaceId, out ClientSurfaceEntry? entry) || entry is null)
        {
            _entry = null;
            Width = Height = 0;
            return;
        }

        if (ReferenceEquals(entry, _entry))
        {
            return;
        }

        ClientSurfaceDescriptor descriptor = entry.Descriptor;
        if (descriptor.BackingKind != SurfaceBackingKind.SealedMemFd || descriptor.Format != DrmPixelFormat.Abgr8888 ||
            descriptor.Modifier != DrmFormatModifiers.Linear || descriptor.Planes.Count != 1 ||
            descriptor.Width > MaxWidth || descriptor.Height > MaxHeight)
        {
            _entry = entry;
            Width = Height = 0;
            return;
        }

        if (!entry.TryBorrowBackingFd(descriptor.Planes[0].FdIndex, out FdLease lease))
        {
            return; // Replaced meanwhile: keep the previous frame until the next call
        }

        using (lease)
        {
            _entry = entry;
            bool copied = Copy(lease.Fd, descriptor);
            Width = copied ? descriptor.Width : 0;
            Height = copied ? descriptor.Height : 0;
        }
    }

    private bool Copy(BorrowedFd fd, ClientSurfaceDescriptor descriptor)
    {
        SurfacePlaneDescriptor plane = descriptor.Planes[0];
        int rowBytes = descriptor.Width * 4;
        if (plane.Stride == (uint)rowBytes)
        {
            return ReadExactly(fd, _pixels.AsSpan(0, rowBytes * descriptor.Height), (long)plane.Offset);
        }

        for (int y = 0; y < descriptor.Height; y++)
        {
            if (!ReadExactly(fd, _pixels.AsSpan(y * rowBytes, rowBytes), (long)plane.Offset + y * (long)plane.Stride))
            {
                return false;
            }
        }
        return true;
    }

    private bool ReadExactly(BorrowedFd fd, Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            LinuxResult<int> read = _read(fd, buffer, offset);
            if (read.IsError && read.Error == LinuxError.Interrupted)
            {
                continue;
            }
            if (read.IsError || read.Value <= 0)
            {
                return false;
            }
            buffer = buffer[read.Value..];
            offset += read.Value;
        }
        return true;
    }
}
