// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>Copies images in shared memory with the CPU.</summary>
/// <remarks>
/// It reads the memory file and never maps it. An app can give a file whose pages do not exist: when they are read through a mapping, the kernel creates them and counts them for the display, which would soon have
/// more memory than it may have.
/// </remarks>
public static class CpuComposer
{
    /// <summary>Copies an image to the top left of a picture. The rest of the picture is black. Any thread can call it, while the image is in use.</summary>
    /// <param name="image">The image, or <see langword="null"/> for a black picture.</param>
    /// <param name="target">The pixels of the picture: blue, green, red and an unused byte.</param>
    /// <param name="stride">The bytes from one line of the picture to the next.</param>
    /// <param name="width">The width of the picture in pixels.</param>
    /// <param name="height">The height of the picture in pixels.</param>
    /// <exception cref="IOException">The image cannot be read.</exception>
    public static void Copy(AppImage? image, Span<byte> target, int stride, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * 4);
        int lines = 0;
        if (image is not null)
        {
            if (image.Memory != ImageMemory.SharedMemory) throw new ArgumentException("Only shared memory can be copied.", nameof(image));
            using FdLease buffer = image.Buffer.Borrow();
            lines = Math.Min(image.Height, height);
            int bytes = Math.Min(image.Width, width) * 4;
            (long offset, int imageStride) = (image.Planes[0].Offset, (int)image.Planes[0].Stride);
            bool isSwapped = image.Format is DrmPixelFormat.Xbgr8888 or DrmPixelFormat.Abgr8888;
            if (!isSwapped && imageStride == stride && bytes == width * 4) Read(buffer.Fd, target[..((lines - 1) * stride + bytes)], offset);
            else CopyLines(buffer.Fd, offset, imageStride, target, stride, lines, bytes, isSwapped);
            if (bytes < width * 4)
            {
                for (int y = 0; y < lines; y++) target.Slice(y * stride + bytes, width * 4 - bytes).Clear();
            }
        }
        if (lines < height) target[(lines * stride)..((height - 1) * stride + width * 4)].Clear();
    }

    private static void CopyLines(BorrowedFd buffer, long offset, int imageStride, Span<byte> target, int stride, int lines, int bytes, bool isSwapped)
    {
        // The memory of a card is slow to read, so the colors are swapped before they get there.
        byte[]? line = isSwapped ? ArrayPool<byte>.Shared.Rent(bytes) : null;
        for (int y = 0; y < lines; y++)
        {
            Span<byte> row = target.Slice(y * stride, bytes);
            Read(buffer, line is null ? row : line.AsSpan(0, bytes), offset + (long)y * imageStride);
            if (line is not null) PixelBlit.CopyRgba8ToBgra8(line.AsSpan(0, bytes), bytes, row, bytes, bytes / 4, 1);
        }
        if (line is not null) ArrayPool<byte>.Shared.Return(line);
    }

    private static void Read(BorrowedFd buffer, Span<byte> target, long offset)
    {
        while (!target.IsEmpty)
        {
            LinuxResult<int> count = LinuxIO.PRead(buffer, target, offset);
            if (count.IsError && count.Error == LinuxError.Interrupted) continue;
            if (count.IsError || count.Value == 0) throw new IOException($"The image of an app cannot be read: {(count.IsError ? count.Error : "it is too short")}.");
            target = target[count.Value..];
            offset += count.Value;
        }
    }
}
