// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Surfaces;

/// <summary>The images of an app that draws with the CPU.</summary>
/// <example>
/// <code>
/// using var swapchain = new PixelSwapchain(surface);
/// if (await swapchain.BeginAsync() is { } frame)
/// {
///     frame.Pixels.Fill(0x336699);
///     swapchain.Present();
/// }
/// </code>
/// </example>
public sealed class PixelSwapchain : IDisposable
{
    private const int ImageCount = 3;

    private readonly AppSurface _surface;
    private SurfaceImages? _images;
    private SharedMemory[] _memory = [];
    private PixelFrame? _frame;
    private bool _isDisposed;

    /// <summary>Creates a swapchain. A surface has one.</summary>
    /// <param name="surface">Where to show the images.</param>
    public PixelSwapchain(AppSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surface = surface;
    }

    /// <summary>
    /// Waits until an image is free, and gives it to draw into. The screen shows all images in their order, each for one refresh at least. So an app gets the speed of the screen, and waits while another
    /// app is in front of it.
    /// </summary>
    /// <returns>
    /// The image, in the size that the surface has now. It contains what an earlier image had, or zeros, so the app draws all of it. A frame before that was not presented is not valid anymore.
    /// It is <see langword="null"/> when there is a new event before there is an image, so that an app with one loop can read it. This happens only once for each event.
    /// </returns>
    /// <exception cref="JsonRpcException">The display cannot show the images.</exception>
    /// <exception cref="LinuxException">There is not enough memory for the images.</exception>
    /// <exception cref="ObjectDisposedException">The swapchain is disposed.</exception>
    /// <exception cref="OperationCanceledException">System wants the app to end.</exception>
    public async ValueTask<PixelFrame?> BeginAsync()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_frame is { } unused)
        {
            End();
            _surface.Cancel(_images!, unused.Index);
        }

        if (!_surface.IsCurrent(_images)) await CreateImagesAsync(_surface.Size).ConfigureAwait(false);
        if (await _surface.AcquireAsync(_images!, Timeout.InfiniteTimeSpan).ConfigureAwait(false) is not { } index) return null;
        SurfaceImage image = _images!.Images[index];
        return _frame = new PixelFrame(_memory[index].Mapping, index, image.Width, image.Height);
    }

    /// <summary>Shows the image of the last <see cref="BeginAsync"/>, after those that were presented before. This does not wait. The frame is not valid anymore.</summary>
    /// <exception cref="InvalidOperationException">There is no such image.</exception>
    public void Present()
    {
        PixelFrame frame = _frame ?? throw new InvalidOperationException($"Call {nameof(BeginAsync)} before {nameof(Present)}.");
        End();
        _surface.Present(_images!, frame.Index, rendered: null);
    }

    /// <summary>Releases the memory of the images. The last one stays on the screen until the end of the surface.</summary>
    public void Dispose()
    {
        _isDisposed = true;
        End();
        foreach (SharedMemory memory in _memory) memory.Dispose();
        _memory = [];
    }

    private void End()
    {
        _frame?.End();
        _frame = null;
    }

    private async Task CreateImagesAsync(SurfaceSize size)
    {
        foreach (SharedMemory memory in _memory) memory.Dispose();
        _memory = [];
        _images = null;

        int stride = checked(size.Width * sizeof(uint));
        var created = new List<SharedMemory>();
        try
        {
            for (int i = 0; i < ImageCount; i++) created.Add(new SharedMemory((long)stride * size.Height));
            var images = new SurfaceImages([.. created.Select(memory => memory.CreateImage(size.Width, size.Height, offset: 0, (uint)stride))]);
            await _surface.AttachAsync(images).ConfigureAwait(false);
            _images = images;
            _memory = [.. created];
        }
        catch
        {
            foreach (SharedMemory memory in created)
            {
                memory.Dispose();
                memory.File.Dispose();
            }
            throw;
        }
    }
}

/// <summary>An image of a <see cref="PixelSwapchain"/>, from <see cref="PixelSwapchain.BeginAsync"/> until <see cref="PixelSwapchain.Present"/>.</summary>
public sealed class PixelFrame
{
    private Linux.IO.MemoryMapping? _mapping;

    internal PixelFrame(Linux.IO.MemoryMapping mapping, int index, int width, int height)
    {
        _mapping = mapping;
        Index = index;
        Width = width;
        Height = height;
    }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>
    /// Gets the pixels, line after line from the top. Each one is <c>0xRRGGBB</c>, and its highest byte is not used. The span must not be used after <see cref="PixelSwapchain.Present"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The image was presented.</exception>
    public Span<uint> Pixels =>
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>((_mapping ?? throw new InvalidOperationException("The frame has ended. Begin another one.")).AsSpan());

    internal int Index { get; }

    internal void End() => _mapping = null;
}
