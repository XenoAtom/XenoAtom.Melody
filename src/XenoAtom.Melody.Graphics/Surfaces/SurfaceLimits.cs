// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>What one app can have at the same time. All its processes and connections count together.</summary>
public sealed record SurfaceLimits
{
    /// <summary>Gets how many surfaces it can have.</summary>
    public int Surfaces { get; init; } = 16;

    /// <summary>Gets how many images one surface can have.</summary>
    public int ImagesPerSurface { get; init; } = 8;

    /// <summary>Gets for how many images one surface can wait at the same time. Each wait has the fence of the app and one of its buffer, also when the image has lost its place meanwhile.</summary>
    public int WaitsPerSurface { get; init; } = 16;

    /// <summary>Gets how many images it can have. Each one is a descriptor of the display, which can have only so many.</summary>
    public int Images { get; init; } = 48;

    /// <summary>Gets how many bytes its images can have together. Three images of an 8K screen have 400 MiB.</summary>
    public long Bytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Gets the largest width and height of an image in pixels.</summary>
    public int Size { get; init; } = 8192;

    /// <summary>Gets the most bytes from one line of an image to the next.</summary>
    public uint Stride { get; init; } = 64 * 1024;
}
