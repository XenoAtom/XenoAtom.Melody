// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;
using XenoAtom.Melody.DemoApp;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class DemoFrameSourceTests
{
    [TestMethod]
    public void Cube_IsRenderedInTheMiddleAndMoves()
    {
        const int width = 321; // Not a multiple of the row alignment of a GPU
        const int height = 180;
        using CubeFrameSource cube = CreateCube(width, height);

        byte[] first = cube.Render(TimeSpan.FromSeconds(0.8)).ToArray();
        Assert.AreEqual(width * height * 4, first.Length);
        for (int i = 3; i < first.Length; i += 4)
        {
            Assert.AreEqual((byte)255, first[i], "The surface must be opaque.");
        }

        // The background around the cube, in each corner
        ReadOnlySpan<byte> background = first.AsSpan(0, 4);
        Assert.IsTrue(background.SequenceEqual(first.AsSpan((width - 1) * 4, 4)));
        Assert.IsTrue(background.SequenceEqual(first.AsSpan((height - 1) * width * 4, 4)));
        Assert.IsTrue(background.SequenceEqual(first.AsSpan(first.Length - 4, 4)));
        Assert.IsFalse(background.SequenceEqual(first.AsSpan(((height / 2 * width) + (width / 2)) * 4, 4)));

        CollectionAssert.AreNotEqual(first, cube.Render(TimeSpan.FromSeconds(1.6)).ToArray());
        CollectionAssert.AreEqual(first, cube.Render(TimeSpan.FromSeconds(0.8)).ToArray(), "A frame depends only on its time.");
    }

    [TestMethod]
    public void Pattern_IsTheImageOfTheVerification()
    {
        using var pattern = new PatternFrameSource(128, 64);
        CollectionAssert.AreEqual(DemoSurfacePattern.RenderCheckerboardGradient(), pattern.Render(TimeSpan.FromSeconds(3)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new PatternFrameSource(0, 64));
    }

    private static CubeFrameSource CreateCube(int width, int height)
    {
        try
        {
            return new CubeFrameSource(width, height);
        }
        catch (Exception ex) when (ex is GraphicsException or DllNotFoundException)
        {
            Assert.Inconclusive($"Requires a Vulkan 1.3 driver: {ex.Message}");
            throw;
        }
    }
}
