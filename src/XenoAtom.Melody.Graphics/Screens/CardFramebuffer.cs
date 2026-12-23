// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>A picture that a screen of the card can show. Dispose it only when the screen shows another one, because the screen goes black otherwise.</summary>
public sealed class CardFramebuffer : IDisposable
{
    private readonly ScreenCard _card;
    private readonly uint _handle;
    private bool _isDisposed;

    internal CardFramebuffer(ScreenCard card, uint id, uint handle, int width, int height)
    {
        _card = card;
        _handle = handle;
        Id = id;
        Width = width;
        Height = height;
    }

    /// <summary>Gets the number that the kernel gave to it.</summary>
    public uint Id { get; }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the buffer with the pixels, as the card knows it.</summary>
    internal uint Handle => _handle;

    /// <summary>Gives the framebuffer back, and its buffer when no other one uses it.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _card.Remove(Id, _handle);
    }
}

/// <summary>A buffer of the card in which the CPU can write.</summary>
public sealed class CardBuffer : IDisposable
{
    private readonly ScreenCard _card;
    private readonly MemoryMapping _memory;

    internal CardBuffer(ScreenCard card, CardFramebuffer framebuffer, MemoryMapping memory, int stride)
    {
        _card = card;
        _memory = memory;
        Framebuffer = framebuffer;
        Stride = stride;
    }

    /// <summary>Gets the picture for the screen.</summary>
    public CardFramebuffer Framebuffer { get; }

    /// <summary>Gets the bytes from one line to the next.</summary>
    public int Stride { get; }

    /// <summary>Gets the pixels: blue, green, red and an unused byte.</summary>
    public Span<byte> Pixels => _memory.AsSpan();

    /// <summary>Gives the memory to another device, such as a GPU.</summary>
    /// <returns>A dma-buf, which the caller disposes, or <see langword="null"/> when the card cannot share its buffers.</returns>
    public OwnedFd? TryShare()
    {
        using FdLease card = _card.Descriptor.Borrow();
        LinuxResult<OwnedFd> shared = DrmIoctl.ExportPrimeFd(card.Fd, Framebuffer.Handle);
        return shared.IsSuccess ? shared.Value : null;
    }

    /// <summary>Gives the memory back.</summary>
    public void Dispose()
    {
        _memory.Dispose();
        Framebuffer.Dispose();
    }
}
