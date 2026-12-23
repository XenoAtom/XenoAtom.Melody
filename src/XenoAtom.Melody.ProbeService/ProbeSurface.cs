// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Surfaces;

namespace XenoAtom.Melody.ProbeService;

/// <summary>A surface with one color, and what it gets from the display.</summary>
internal sealed class ProbeSurface : IAsyncDisposable
{
    private readonly AppSurface _surface;
    private readonly PixelSwapchain _swapchain;
    private readonly SemaphoreSlim _drawing = new(1);
    private readonly List<SurfaceEvent> _events = [];
    private int _color;

    private ProbeSurface(AppSurface surface)
    {
        _surface = surface;
        _swapchain = new PixelSwapchain(surface);
    }

    internal static async Task<ProbeSurface> CreateAsync(ServiceContext context)
    {
        var surface = new ProbeSurface(await AppSurface.CreateAsync(context.Melody, new SurfaceOptions("Probe")));
        context.RunInBackground(surface.ReadEventsAsync);
        return surface;
    }

    /// <summary>Gets what came since the last call.</summary>
    internal SurfaceEvent[] TakeEvents()
    {
        SurfaceEvent[] events = [.. _events];
        _events.Clear();
        return events;
    }

    internal async Task ShowAsync(int color)
    {
        _color = color;
        await _drawing.WaitAsync();
        try
        {
            PixelFrame? frame;
            do frame = await _swapchain.BeginAsync();
            while (frame is null); // There is an event, which the other loop reads.
            frame.Pixels.Fill((uint)_color);
            _swapchain.Present();
        }
        finally
        {
            _drawing.Release();
        }
    }

    internal void SetCursor(CursorShape shape) => _surface.SetCursor(shape);

    internal void SetCursor(CursorImage image) => _surface.SetCursor(MemoryMarshal.Cast<byte, uint>(image.Pixels.Span), image.Width, image.Height, image.HotspotX, image.HotspotY);

    public async ValueTask DisposeAsync()
    {
        await _surface.DisposeAsync();
        _swapchain.Dispose();
    }

    private async Task ReadEventsAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (SurfaceEvent e in _surface.ReadEventsAsync(stopping))
            {
                _events.Add(e);
                if (e.Resized is not null) await ShowAsync(_color);
            }
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            // The surface is hidden.
        }
    }
}
