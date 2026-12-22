// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// The still image of <see cref="DemoSurfacePattern"/>: the first frame, and the only one when Vulkan is not available.
/// </summary>
/// <param name="width">Surface width in pixels.</param>
/// <param name="height">Surface height in pixels.</param>
/// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
public sealed class PatternFrameSource(int width, int height) : IDemoFrameSource
{
    private readonly byte[] _pixels = DemoSurfacePattern.RenderCheckerboardGradient(width, height);

    /// <inheritdoc />
    public string Description => "software pattern";

    /// <inheritdoc />
    public byte[] Render(TimeSpan time) => _pixels;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
