// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>The pointer on a screen. It never changes, so one thread can read the one that another thread shows.</summary>
/// <param name="X">The pixel at which it points, from the left.</param>
/// <param name="Y">The pixel at which it points, from the top.</param>
/// <param name="Picture">Its picture.</param>
internal sealed record Pointer(int X, int Y, PointerPicture Picture)
{
    /// <summary>Gets where its picture begins. It is negative when a part of the picture is beside the screen.</summary>
    internal int Left => X - Picture.HotspotX;

    /// <summary>Gets where its picture begins. It is negative when a part of the picture is above the screen.</summary>
    internal int Top => Y - Picture.HotspotY;

    /// <summary>Draws it over the picture of a screen, as a card does.</summary>
    /// <param name="target">The picture: blue, green, red and an unused byte for each pixel.</param>
    /// <param name="stride">The bytes from one line to the next.</param>
    /// <param name="width">The width of the picture in pixels.</param>
    /// <param name="height">The height of the picture in pixels.</param>
    internal void DrawOver(Span<byte> target, int stride, int width, int height) => Picture.DrawOver(target, stride, width, height, Left, Top);
}

/// <summary>
/// The picture of the pointer. The card, a picture that the CPU makes and a capture all get it from here, so it is the same everywhere. It never changes, so any thread can use it.
/// </summary>
internal sealed class PointerPicture
{
    // The same picture for the same shape, so one can see that nothing has changed.
    private static readonly ConcurrentDictionary<(CursorShape Shape, int HalfScale), PointerPicture> s_shapes = [];

    // Alpha, red, green and blue, from the highest byte to the lowest one. The colors are multiplied with alpha, as cards want it.
    private readonly uint[] _pixels;

    /// <summary>Creates a picture.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="hotspotX">The column of the pixel that points at something.</param>
    /// <param name="hotspotY">The row of this pixel.</param>
    /// <param name="pixels">The pixels, whose colors are multiplied with alpha. They belong to the picture.</param>
    internal PointerPicture(int width, int hotspotX, int hotspotY, uint[] pixels)
    {
        (Width, Height, HotspotX, HotspotY) = (width, pixels.Length / width, hotspotX, hotspotY);
        _pixels = pixels;
    }

    /// <summary>Creates the picture of an app.</summary>
    /// <param name="image">The picture, in which <see cref="CursorImage.FindFault"/> has found nothing.</param>
    internal PointerPicture(CursorImage image) : this(image.Width, image.HotspotX, image.HotspotY, new uint[image.Width * image.Height])
    {
        ReadOnlySpan<byte> pixels = image.Pixels.Span;
        for (int i = 0; i < _pixels.Length; i++) _pixels[i] = Multiply(BinaryPrimitives.ReadUInt32LittleEndian(pixels[(i * 4)..]));
    }

    /// <summary>Gets the width in pixels.</summary>
    internal int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    internal int Height { get; }

    /// <summary>Gets the column of the pixel that points at something.</summary>
    internal int HotspotX { get; }

    /// <summary>Gets the row of the pixel that points at something.</summary>
    internal int HotspotY { get; }

    /// <summary>Gets the pixels, whose colors are multiplied with alpha.</summary>
    internal ReadOnlySpan<uint> Pixels => _pixels;

    /// <summary>Gets the picture of a shape.</summary>
    /// <param name="shape">The shape.</param>
    /// <param name="screenHeight">The height of the screen in pixels. On a screen with more pixels, the picture has more pixels too.</param>
    /// <returns>The picture, or <see langword="null"/> for <see cref="CursorShape.Hidden"/>.</returns>
    internal static PointerPicture? Get(CursorShape shape, int screenHeight)
    {
        if (shape == CursorShape.Hidden) return null;

        // Normal up to 1619 lines, 1.5 times as large from 1620 on, and twice from 2160 on. More does not fit into the smallest cursor of a card.
        int halfScale = Math.Clamp(screenHeight / 540, 2, 4);
        return s_shapes.GetOrAdd((shape, halfScale), static key => CursorShapes.Draw(key.Shape, key.HalfScale / 2f));
    }

    /// <summary>Writes the picture for a card: at the top left of a larger one, without anything beside it.</summary>
    /// <param name="target">All pixels of the larger one.</param>
    /// <param name="width">Its width in pixels. Its lines have no gap between them.</param>
    internal void CopyTo(Span<uint> target, int width)
    {
        for (int y = 0; y < target.Length / width; y++)
        {
            Span<uint> row = target.Slice(y * width, width);
            ReadOnlySpan<uint> line = y < Height ? _pixels.AsSpan(y * Width, Width) : [];
            line.CopyTo(row);
            row[line.Length..].Clear();
        }
    }

    /// <summary>Draws the picture over another one.</summary>
    /// <param name="target">The other one: blue, green, red and an unused byte for each pixel.</param>
    /// <param name="stride">The bytes from one of its lines to the next.</param>
    /// <param name="width">Its width in pixels.</param>
    /// <param name="height">Its height in pixels.</param>
    /// <param name="left">Where the picture begins, from the left. Whatever is outside of the other one is not drawn.</param>
    /// <param name="top">Where the picture begins, from the top.</param>
    internal void DrawOver(Span<byte> target, int stride, int width, int height, int left, int top)
    {
        int first = Math.Max(0, -left), end = Math.Min(Width, width - left);
        for (int y = Math.Max(0, -top); y < Math.Min(Height, height - top); y++)
        {
            Span<uint> row = MemoryMarshal.Cast<byte, uint>(target.Slice((top + y) * stride, width * 4));
            for (int x = first; x < end; x++)
            {
                uint pixel = _pixels[y * Width + x], alpha = pixel >> 24;
                if (alpha == 255) row[left + x] = pixel;
                else if (pixel != 0) row[left + x] = Blend(pixel, row[left + x], 255 - alpha); // The memory of a card is slow to read, so only where it is needed.
            }
        }
    }

    private static uint Blend(uint pixel, uint under, uint rest)
    {
        uint result = 0xFF000000;
        for (int shift = 0; shift < 24; shift += 8) result |= Math.Min(255, ((pixel >> shift) & 255) + Divide(((under >> shift) & 255) * rest)) << shift;
        return result;
    }

    private static uint Multiply(uint pixel)
    {
        uint alpha = pixel >> 24, result = alpha << 24;
        for (int shift = 0; shift < 24; shift += 8) result |= Divide(((pixel >> shift) & 255) * alpha) << shift;
        return result;
    }

    /// <summary>Divides by 255, to the nearest number.</summary>
    private static uint Divide(uint value) => (value + 127) / 255;
}
