// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>Pictures that a test can tell from each other, pixel by pixel.</summary>
internal static class Pictures
{
    /// <summary>Gets the color of a pixel.</summary>
    /// <param name="picture">The number of the picture.</param>
    /// <param name="x">The position from the left.</param>
    /// <param name="y">The position from the top.</param>
    internal static uint GetPixel(int picture, int x, int y) => (uint)((x * 7 + picture * 91) & 255) << 16 | (uint)((y * 5) & 255) << 8 | (uint)((x ^ y) & 255);

    /// <summary>Draws a picture into a memory file, as an app without a GPU does.</summary>
    internal static SurfaceImage CreateShared(int picture, int width, int height, FileSeals seals = FileSeals.Shrink | FileSeals.Grow)
    {
        OwnedFd file = MemFd.Create("image"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing).ThrowIfError("create a memory file");
        using FdLease lease = file.Borrow();
        LinuxIO.Ftruncate(lease.Fd, (long)width * height * 4).ThrowIfError("ftruncate");
        using (MemoryMapping memory = LinuxIO.MapOwned((nuint)width * (nuint)height * 4, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, lease.Fd, 0).ThrowIfError("map a memory file"))
        {
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(memory.AsSpan());
            for (int i = 0; i < pixels.Length; i++) pixels[i] = GetPixel(picture, i % width, i / width);
        }
        MemFd.AddSeals(lease.Fd, seals).ThrowIfError("seal");
        return new SurfaceImage(ImageMemory.SharedMemory, width, height, (uint)DrmPixelFormat.Xrgb8888, 0, [new ImagePlane(file, 0, (uint)width * 4)]);
    }

    /// <summary>Reads the picture of a capture, without what is in the unused byte of a pixel. It closes the file.</summary>
    internal static uint[] Read(CapturedImage image)
    {
        using OwnedFd file = image.Pixels;
        using FdLease lease = file.Borrow();
        Assert.AreEqual(FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal, MemFd.GetSeals(lease.Fd).ThrowIfError("seals"));
        Assert.AreEqual((uint)DrmPixelFormat.Xrgb8888, image.Format);
        using MemoryMapping memory = LinuxIO.MapOwned((nuint)image.Stride * (nuint)image.Height, MemoryProtection.Read, MemoryMapFlags.Private, lease.Fd, 0).ThrowIfError("map a capture");
        var pixels = new uint[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++) MemoryMarshal.Cast<byte, uint>(memory.AsSpan().Slice(y * image.Stride, image.Width * 4)).CopyTo(pixels.AsSpan(y * image.Width));
        for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0xFFFFFF;
        return pixels;
    }

    /// <summary>Checks that the pixels are a picture at the top left, and black elsewhere.</summary>
    /// <param name="picture">The number of the picture.</param>
    /// <param name="pixels">The pixels.</param>
    /// <param name="width">The width of all pixels.</param>
    /// <param name="pictureWidth">The width of the picture, or 0 if it is as wide as the pixels.</param>
    /// <param name="pictureHeight">The height of the picture, or 0 if it is as high as the pixels.</param>
    internal static void AssertPicture(int picture, uint[] pixels, int width, int pictureWidth = 0, int pictureHeight = 0)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            (int y, int x) = Math.DivRem(i, width);
            uint expected = (pictureWidth == 0 || x < pictureWidth) && (pictureHeight == 0 || y < pictureHeight) ? GetPixel(picture, x, y) : 0;
            if (pixels[i] != expected) Assert.Fail($"The pixel {x}, {y} is {pixels[i]:x6} and not {expected:x6}.");
        }
    }

    internal static OwnedFd Copy(OwnedFd descriptor)
    {
        using FdLease lease = descriptor.Borrow();
        return new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("dup"));
    }
}
