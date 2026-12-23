// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Surfaces;

/// <summary>
/// The images of a swapchain, which all have the same size, and who can use each one now. It keeps their descriptors and the last frame, because a display that has started again needs both. The
/// surface uses it under its lock.
/// </summary>
internal sealed class SurfaceImages : IDisposable
{
    private enum Use
    {
        Free,
        Drawing,
        Display,
    }

    private readonly Use[] _uses;
    private int _first;
    private int _last = -1;
    private bool _isLastWaiting;
    private OwnedFd? _rendered;
    private Task _sent = Task.CompletedTask;

    /// <param name="images">The images. Their descriptors now belong to this object.</param>
    internal SurfaceImages(SurfaceImage[] images)
    {
        Images = images;
        _uses = new Use[images.Length];
    }

    internal SurfaceImage[] Images { get; }

    /// <summary>Gets or sets whether a new display does not want these images. The swapchain then creates others.</summary>
    internal bool IsRefused { get; set; }

    internal bool HasSize(SurfaceSize size) => Images[0].Width == size.Width && Images[0].Height == size.Height;

    /// <summary>
    /// Takes an image to draw into. There is none until the last one was shown, even if another one is free: an app never draws faster than the screen, and not at all behind another app.
    /// </summary>
    internal bool TryTake(out int image)
    {
        image = _isLastWaiting ? -1 : Array.IndexOf(_uses, Use.Free);
        if (image < 0) return false;
        _uses[image] = Use.Drawing;

        // From now on it has no complete picture for a new display.
        if (image == _last) _last = -1;
        return true;
    }

    /// <summary>Takes back an image that was not presented.</summary>
    internal void Cancel(int image) => _uses[image] = Use.Free;

    /// <summary>Makes an image the last one.</summary>
    /// <param name="image">The image that was drawn.</param>
    /// <param name="rendered">The sync file of the GPU, which now belongs to this object.</param>
    internal void SetLast(int image, OwnedFd? rendered)
    {
        SetRendered(rendered);
        _uses[image] = Use.Display;
        _last = image;
        _isLastWaiting = true;
    }

    /// <summary>Sends the last image to the display, if there is one.</summary>
    internal void SendLast(ISurface surface)
    {
        if (_last < 0) return;
        _uses[_last] = Use.Display;
        _isLastWaiting = true;
        _sent = SendAsync(surface, _first + _last, _rendered);
    }

    /// <summary>Begins with a display that has just got the images. No other image is in use there.</summary>
    /// <param name="first">The number of the first image.</param>
    internal void Attach(int first)
    {
        _first = first;
        for (int i = 0; i < _uses.Length; i++)
        {
            if (_uses[i] == Use.Display && i != _last) _uses[i] = Use.Free;
        }
    }

    /// <summary>The display has finished with an image. It can be one that this object does not know, because the event was on its way when other images were attached.</summary>
    internal void Free(int number)
    {
        int image = number - _first;
        if ((uint)image >= (uint)_uses.Length) return;
        if (_uses[image] == Use.Display) _uses[image] = Use.Free;
        if (image == _last) SetShown();
    }

    /// <summary>An image is on the screen.</summary>
    /// <returns>Whether it is the last one.</returns>
    internal bool Show(int number)
    {
        if (_last < 0 || number != _first + _last) return false;
        SetShown();
        return true;
    }

    public void Dispose()
    {
        SetRendered(null);
        foreach (ImagePlane plane in Images.SelectMany(static image => image.Planes)) plane.Buffer.Dispose();
    }

    private void SetShown()
    {
        _isLastWaiting = false;

        // The GPU has finished with it, so a new display does not have to wait for that.
        SetRendered(null);
    }

    private void SetRendered(OwnedFd? rendered)
    {
        // The descriptor has to stay open until it is sent.
        if (_rendered is { } previous) _sent.ContinueWith(static (_, state) => ((OwnedFd)state!).Dispose(), previous, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _rendered = rendered;
    }

    private static async Task SendAsync(ISurface surface, int number, OwnedFd? rendered)
    {
        try
        {
            await surface.PresentAsync(number, rendered).ConfigureAwait(false);
        }
        catch (JsonRpcException)
        {
            // The display has ended. The next one gets the image again.
        }
    }
}
