// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>
/// An image of an app, which has passed all checks. It lives as long as somebody needs it: the surface it was attached to, or a frame that shows it. Only the loop of the display uses it.
/// </summary>
public sealed class AppImage
{
    private readonly SurfaceTable _table;
    private int _users;
    private bool _isAttached = true;

    internal AppImage(SurfaceTable table, uint user, SurfaceImage image, OwnedFd buffer, long bytes)
    {
        _table = table;
        User = user;
        Memory = image.Memory;
        Width = image.Width;
        Height = image.Height;
        Format = (DrmPixelFormat)image.Format;
        Modifier = image.Modifier;
        Planes = [.. image.Planes.Select(static plane => new PlaneLayout(plane.Offset, plane.Stride))];
        Buffer = buffer;
        Bytes = bytes;
    }

    /// <summary>Gets the user of the app.</summary>
    public uint User { get; }

    /// <summary>Gets the number that the app uses for it. It is 0 before the image is attached.</summary>
    public int Number { get; internal set; }

    /// <summary>Gets where its pixels are.</summary>
    public ImageMemory Memory { get; }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the format.</summary>
    public DrmPixelFormat Format { get; }

    /// <summary>Gets the layout, a <c>DRM_FORMAT_MOD</c> number.</summary>
    public ulong Modifier { get; }

    /// <summary>Gets where its parts are in <see cref="Buffer"/>.</summary>
    public PlaneLayout[] Planes { get; }

    /// <summary>Gets the memory with all its parts. It is closed with the image.</summary>
    public OwnedFd Buffer { get; }

    /// <summary>Gets the bytes that count for the <see cref="SurfaceLimits"/>.</summary>
    public long Bytes { get; }

    /// <summary>Gets or sets what the card has made of the image, or <see langword="null"/> when the screen cannot read it itself. It is disposed with the image.</summary>
    public IDisposable? OnCard { get; set; }

    /// <summary>Gets or sets what the GPU of the display has made of the image, or <see langword="null"/> when it cannot draw it. It is disposed with the image.</summary>
    public IDisposable? OnGpu { get; set; }

    /// <summary>Gets whether the image waits to be shown.</summary>
    public bool IsWaiting { get; internal set; }

    /// <summary>Gets or sets what is told when the app can draw into the image again.</summary>
    internal Action<AppImage>? OnFree { get; set; }

    /// <summary>Tells that somebody reads the image, or has to be able to show it again.</summary>
    public void Use() => _users++;

    /// <summary>Ends a <see cref="Use"/>. After the last one, the app can draw into the image again.</summary>
    public void EndUse()
    {
        if (--_users > 0) return;
        ArgumentOutOfRangeException.ThrowIfNegative(_users);
        if (!_isAttached) Close();
        else if (!IsWaiting) OnFree?.Invoke(this);
    }

    /// <summary>Tells that no surface has the image anymore. It ends now, or with its last <see cref="Use"/>.</summary>
    public void Detach()
    {
        if (!_isAttached) return;
        _isAttached = false;
        IsWaiting = false;
        OnFree = null;
        if (_users == 0) Close();
    }

    private void Close()
    {
        OnCard?.Dispose();
        OnGpu?.Dispose();
        Buffer.Dispose();
        _table.Remove(this);
    }
}

/// <summary>Where a part of an image is.</summary>
/// <param name="Offset">Where it begins, in bytes.</param>
/// <param name="Stride">The bytes from one line to the next.</param>
public readonly record struct PlaneLayout(uint Offset, uint Stride);
