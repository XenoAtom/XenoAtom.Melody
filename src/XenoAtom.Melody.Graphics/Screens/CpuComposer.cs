// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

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
            if (line is not null) SwapRedAndBlue(line.AsSpan(0, bytes), row);
        }
        if (line is not null) ArrayPool<byte>.Shared.Return(line);
    }

    /// <summary>Copies pixels of 4 bytes and exchanges the first and the third byte of each one.</summary>
    internal static void SwapRedAndBlue(ReadOnlySpan<byte> source, Span<byte> target)
    {
        ReadOnlySpan<uint> from = MemoryMarshal.Cast<byte, uint>(source);
        Span<uint> to = MemoryMarshal.Cast<byte, uint>(target);
        int i = 0;
        for (; i <= from.Length - Vector128<uint>.Count; i += Vector128<uint>.Count)
        {
            Vector128<byte> pixels = Vector128.Create(from.Slice(i, Vector128<uint>.Count)).AsByte();
            Vector128.Shuffle(pixels, Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15)).AsUInt32().CopyTo(to[i..]);
        }
        for (; i < from.Length; i++) to[i] = from[i] & 0xFF00FF00 | (from[i] & 0xFF) << 16 | (from[i] >> 16) & 0xFF;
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
