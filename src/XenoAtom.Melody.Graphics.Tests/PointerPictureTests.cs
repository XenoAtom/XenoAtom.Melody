// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;

namespace XenoAtom.Melody.Graphics.Tests;

/// <summary>The picture of the pointer. <see cref="CardScreenTests"/> compares it with what a card draws.</summary>
[TestClass]
public sealed class PointerPictureTests
{
    [TestMethod]
    [DataRow(480, 1)]
    [DataRow(1080, 1)]
    [DataRow(1800, 1.5)]
    [DataRow(2160, 2)]
    [DataRow(4320, 2)]
    public void Shapes_FitIntoEachCard_AndPointAtSomethingVisible(int screenHeight, double scale)
    {
        foreach (CursorShape shape in Enum.GetValues<CursorShape>())
        {
            if (shape == CursorShape.Hidden)
            {
                Assert.IsNull(PointerPicture.Get(shape, screenHeight));
                continue;
            }

            PointerPicture picture = PointerPicture.Get(shape, screenHeight)!;
            Assert.AreSame(picture, PointerPicture.Get(shape, screenHeight), "Otherwise the card gets it with each movement.");
            Assert.IsInRange(9 * scale, 23 * scale + 1, picture.Width, $"{shape}");
            Assert.IsInRange(13 * scale, 23 * scale + 1, picture.Height, $"{shape}");
            Assert.IsInRange(0, picture.Width - 1, picture.HotspotX, $"{shape}");
            Assert.IsInRange(0, picture.Height - 1, picture.HotspotY, $"{shape}");
            Assert.IsGreaterThan(127u, picture.Pixels[picture.HotspotY * picture.Width + picture.HotspotX] >> 24, $"The hotspot of {shape} is beside it.");

            // Visible on black and on white.
            Assert.IsTrue(picture.Pixels.Contains(0xFFFFFFFF), $"{shape} has nothing white.");
            Assert.IsTrue(picture.Pixels.Contains(0xFF000000), $"{shape} has nothing black.");
            for (int i = 0; i < picture.Pixels.Length; i++)
            {
                (int y, int x) = Math.DivRem(i, picture.Width);
                uint white = picture.Pixels[i] & 255;
                Assert.IsLessThanOrEqualTo(picture.Pixels[i] >> 24, white, $"The colors of {shape} are not multiplied with alpha.");
                if (x == 0 || y == 0 || x == picture.Width - 1 || y == picture.Height - 1) Assert.AreEqual(0u, white, $"The border of {shape} is cut off at {x}, {y}.");
            }
        }
    }

    [TestMethod]
    public void ImageOfAnApp_IsMultipliedWithAlpha()
    {
        // Blue, green, red and alpha.
        var picture = new PointerPicture(new CursorImage(2, 2, 1, 0, new byte[] { 255, 128, 0, 128, 1, 2, 3, 255, 200, 200, 200, 0, 255, 255, 255, 1 }));
        Assert.AreEqual((2, 2, 1, 0), (picture.Width, picture.Height, picture.HotspotX, picture.HotspotY));
        CollectionAssert.AreEqual(new uint[] { 0x80004080, 0xFF030201, 0, 0x01010101 }, picture.Pixels.ToArray());
    }

    [TestMethod]
    public void CopyForACard_HasNothingBesideThePicture()
    {
        var picture = new PointerPicture(2, 0, 0, [1, 2, 3, 4]);
        uint[] target = [.. Enumerable.Repeat(9u, 16)];
        picture.CopyTo(target, 4);
        CollectionAssert.AreEqual(new uint[] { 1, 2, 0, 0, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, target);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(6, 4)]
    [DataRow(3, 1)]
    public void Pointer_IsCutOffAtEachEdge(int hotspotX, int hotspotY)
    {
        // A line has 3 more pixels than the screen, which must not change.
        const int width = 20, height = 15, stride = (width + 3) * 4, under = 0x102030;
        uint[] pixels = [.. Enumerable.Range(1, 7 * 5).Select(static i => 0xFF000000 | (uint)i)];
        pixels[8] = 0x80800000;
        pixels[9] = 0;
        var picture = new PointerPicture(7, hotspotX, hotspotY, pixels);
        foreach (int y in new[] { 0, 1, height / 2, height - 2, height - 1 })
        {
            foreach (int x in new[] { 0, 1, width / 2, width - 2, width - 1 })
            {
                uint[] target = [.. Enumerable.Repeat((uint)under, stride / 4 * height)];
                new Pointer(x, y, picture).DrawOver(MemoryMarshal.AsBytes(target.AsSpan()), stride, width, height);
                for (int i = 0; i < target.Length; i++)
                {
                    (int row, int column) = Math.DivRem(i, stride / 4);
                    (int left, int top) = (column - x + hotspotX, row - y + hotspotY);
                    uint pixel = column < width && left is >= 0 and < 7 && top is >= 0 and < 5 ? pixels[top * 7 + left] : 0;
                    uint expected = pixel switch { 0 => under, 0x80800000 => 0x881018, _ => pixel & 0xFFFFFF };
                    Assert.AreEqual(expected, target[i] & 0xFFFFFF, $"The pixel {column}, {row} with the pointer at {x}, {y}.");
                }
            }
        }
    }
}
