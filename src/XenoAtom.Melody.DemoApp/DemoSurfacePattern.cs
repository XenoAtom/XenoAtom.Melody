// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Generates a deterministic RGBA8 checkerboard + gradient test pattern and matching
/// <see cref="ClientSurfaceDescriptor"/> for the V1b confined demo application.
/// </summary>
public static class DemoSurfacePattern
{
    /// <summary>Default demo surface width in pixels (128).</summary>
    public const int DefaultWidth = 128;

    /// <summary>Default demo surface height in pixels (64).</summary>
    public const int DefaultHeight = 64;

    /// <summary>Default client-scoped surface identifier (1).</summary>
    public const uint DefaultSurfaceId = 1;

    /// <summary>
    /// DRM pixel format matching tightly packed R,G,B,A memory bytes on little-endian systems
    /// (<see cref="DrmPixelFormat.Abgr8888"/> = <c>VK_FORMAT_R8G8B8A8_UNORM</c>).
    /// </summary>
    public const DrmPixelFormat PixelFormat = DrmPixelFormat.Abgr8888;

    /// <summary>
    /// Allocates and renders a distinct RGBA8 checkerboard/gradient test pattern with a high-contrast border.
    /// </summary>
    /// <param name="width">Surface width in pixels (default 128).</param>
    /// <param name="height">Surface height in pixels (default 64).</param>
    /// <returns>Tightly packed RGBA8 pixel array of length <c>width * height * 4</c>.</returns>
    public static byte[] RenderCheckerboardGradient(int width = DefaultWidth, int height = DefaultHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        int stride = checked(width * 4);
        byte[] buffer = new byte[checked(stride * height)];

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            byte gradG = GradientChannel(y, height);

            for (int x = 0; x < width; x++)
            {
                int px = rowOffset + (x * 4);
                bool isBorder = x < 2 || y < 2 || x >= width - 2 || y >= height - 2;
                if (isBorder)
                {
                    buffer[px] = 56;      // R (Melody cyan accent)
                    buffer[px + 1] = 220; // G
                    buffer[px + 2] = 255; // B
                    buffer[px + 3] = 255; // A
                    continue;
                }

                bool checker = (((x / 8) + (y / 8)) & 1) == 0;
                byte gradR = GradientChannel(x, width);

                if (checker)
                {
                    buffer[px] = gradR;
                    buffer[px + 1] = gradG;
                    buffer[px + 2] = (byte)(255 - (gradR / 2));
                    buffer[px + 3] = 255;
                }
                else
                {
                    buffer[px] = (byte)(gradR / 4);
                    buffer[px + 1] = (byte)(gradG / 4);
                    buffer[px + 2] = (byte)(40 + (gradG / 3));
                    buffer[px + 3] = 255;
                }
            }
        }

        return buffer;
    }

    internal static byte GradientChannel(int coordinate, int extent) =>
        (byte)(((long)coordinate * 255) / Math.Max(1, extent - 1));

    /// <summary>
    /// Creates a <see cref="ClientSurfaceDescriptor"/> describing a linear immutable sealed <c>memfd</c>
    /// RGBA8 surface of dimensions <paramref name="width"/> by <paramref name="height"/>.
    /// </summary>
    public static ClientSurfaceDescriptor CreateDescriptor(
        uint clientId,
        uint surfaceId = DefaultSurfaceId,
        int width = DefaultWidth,
        int height = DefaultHeight,
        FileSeals seals = FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal | FileSeals.Exec)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        uint stride = checked((uint)(width * 4));
        ulong totalBytes = checked((ulong)stride * (ulong)(uint)height);

        return new ClientSurfaceDescriptor(
            ClientId: clientId,
            SurfaceId: surfaceId,
            Width: width,
            Height: height,
            Format: PixelFormat,
            Modifier: DrmFormatModifiers.Linear,
            BackingKind: SurfaceBackingKind.SealedMemFd,
            Planes: [new SurfacePlaneDescriptor(Offset: 0, Stride: stride, FdIndex: 0)],
            BackingFileSizes: [totalBytes],
            MemFdSeals: seals,
            HasAcquireFence: false,
            HasReleaseFence: false);
    }
}
