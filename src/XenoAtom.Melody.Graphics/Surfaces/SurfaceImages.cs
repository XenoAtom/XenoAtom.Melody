// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>
/// The images of one surface, and the order in which they are shown. Each one is shown for one refresh at least, so an app that draws all the time gets the speed of the screen, and an app that is behind another one
/// soon has no free image and waits. Only the loop of the display uses it.
/// </summary>
public sealed class SurfaceImages : IDisposable
{
    private readonly SurfaceTable _table;
    private readonly List<WaitingImage> _waiting = [];
    private AppImage[] _images = [];
    private int _nextNumber = 1;
    private int _waitCount;
    private bool _isDisposed;

    internal SurfaceImages(SurfaceTable table, uint user)
    {
        _table = table;
        User = user;
    }

    /// <summary>Gets the table that counts the images.</summary>
    public SurfaceTable Table => _table;

    /// <summary>Gets the user of the app.</summary>
    public uint User { get; }

    /// <summary>Gets the image that is on the screen, or was the last one there. It is <see langword="null"/> before the first one.</summary>
    public AppImage? Current { get; private set; }

    /// <summary>Gets or sets whether the app knows that <see cref="Current"/> was on the screen. A card that fails shows it later.</summary>
    public bool IsCurrentKnown { get; set; }

    /// <summary>Gets the image that is to be shown after <see cref="Current"/>, or <see langword="null"/> when there is none or when its GPU has not finished it.</summary>
    public AppImage? Next => _waiting is [{ IsReady: true } first, ..] ? first.Image : null;

    /// <summary>Gets the newest image that is finished, for a picture of a surface that is behind another one.</summary>
    public AppImage? Newest => _waiting.TakeWhile(static waiting => waiting.IsReady).LastOrDefault()?.Image ?? Current;

    /// <summary>Gets whether one of the images is in memory of a GPU, which only one card knows.</summary>
    public bool HasGpuMemory => Current?.Memory == ImageMemory.DmaBuf || _images.Any(static image => image.Memory == ImageMemory.DmaBuf);

    /// <summary>Gets or sets what is told when the app can draw into an image again.</summary>
    public Action<AppImage>? OnFree { get; set; }

    /// <summary>Replaces the images. Those of before end, except the one that is on the screen, which stays until the next one is shown.</summary>
    /// <param name="images">What <see cref="SurfaceTable.Check"/> has returned.</param>
    /// <returns>The number of the first image. The others follow. No image gets the number of an earlier one.</returns>
    public int Attach(AppImage[] images)
    {
        ArgumentNullException.ThrowIfNull(images);
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        Detach();
        _images = images;
        int first = _nextNumber;
        foreach (AppImage image in images)
        {
            image.Number = _nextNumber++;
            image.OnFree = free => OnFree?.Invoke(free);
        }
        return first;
    }

    /// <summary>Puts an image into the queue. When it waits there already, it loses its place.</summary>
    /// <param name="number">The number of the image.</param>
    /// <returns>The place in the queue, which becomes <see cref="WaitingImage.IsReady"/> when the image is finished, or <see langword="null"/> when the image has been replaced meanwhile.</returns>
    /// <exception cref="ArgumentOutOfRangeException">No image ever had this number.</exception>
    public WaitingImage? Present(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(number, _nextNumber);
        if (Array.Find(_images, image => image.Number == number) is not { } image) return null;
        if (_waiting.Find(waiting => waiting.Image == image) is { } old) Drop(old);
        var added = new WaitingImage(image);
        image.IsWaiting = true;
        _waiting.Add(added);
        return added;
    }

    /// <summary>Makes <see cref="Next"/> the current image.</summary>
    /// <returns>The image that was current before. The caller ends its use when it is no longer on the screen: only then the app may draw into it.</returns>
    /// <exception cref="InvalidOperationException">There is no next image.</exception>
    public AppImage? TakeNext()
    {
        AppImage next = Next ?? throw new InvalidOperationException("No image is ready.");
        _waiting.RemoveAt(0);
        next.IsWaiting = false;
        next.Use();
        AppImage? previous = Current;
        Current = next;
        IsCurrentKnown = false;
        return previous;
    }

    /// <summary>Begins to wait until an image is finished.</summary>
    /// <returns><see langword="false"/> if there are <see cref="SurfaceLimits.WaitsPerSurface"/> waits already.</returns>
    public bool TryBeginWait()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_waitCount >= _table.Limits.WaitsPerSurface) return false;
        _waitCount++;
        return true;
    }

    /// <summary>Ends a wait, also after <see cref="Dispose"/>.</summary>
    public void EndWait()
    {
        _waitCount--;
        RemoveFromTable();
    }

    /// <summary>
    /// Ends all images. One that is on the screen lives until the frame that shows it has ended. The surface counts for its app until the last wait has ended, because a wait still has descriptors.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Detach();
        Current?.EndUse();
        Current = null;
        RemoveFromTable();
    }

    private void RemoveFromTable()
    {
        if (_isDisposed && _waitCount == 0) _table.RemoveSurface(User);
    }

    private void Detach()
    {
        while (_waiting.Count > 0) Drop(_waiting[^1]);
        foreach (AppImage image in _images) image.Detach();
        _images = [];
    }

    private void Drop(WaitingImage waiting)
    {
        _waiting.Remove(waiting);
        waiting.Image.IsWaiting = false;
        waiting.Drop();
    }
}

/// <summary>An image that waits until it is shown.</summary>
/// <param name="image">The image.</param>
public sealed class WaitingImage(AppImage image)
{
    private readonly CancellationTokenSource _dropped = new();

    /// <summary>Gets the image.</summary>
    public AppImage Image { get; } = image;

    /// <summary>Gets or sets whether the app has finished the image.</summary>
    public bool IsReady { get; set; }

    /// <summary>Gets a token that is cancelled when the image is not to be shown anymore. Then nobody has to wait until it is finished.</summary>
    public CancellationToken Dropped => _dropped.Token;

    internal void Drop() => _dropped.Cancel();
}
