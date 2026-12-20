using XenoAtom.Melody.Graphics;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class PixelBlitTests
{
    [TestMethod]
    public void CopyRgba8ToXrgb8888_SwizzlesRgbAndForcesOpaqueAlphaAcrossSimdAndTail()
    {
        // Width 11 -> 44 bytes per row: exercises two 16-byte SIMD vectors (32B) + 3-pixel scalar tail (12B).
        const int width = 11;
        const int height = 3;
        const int srcStride = width * 4 + 8;  // 52 bytes with 8-byte padding
        const int dstStride = width * 4 + 20; // 64 bytes with 20-byte KMS pitch padding

        var src = new byte[srcStride * height];
        var dst = new byte[dstStride * height];
        Array.Fill(dst, (byte)0xA5); // Sentinel in padding bytes

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * srcStride + x * 4;
                src[i] = (byte)(10 + x * 7 + y);      // R
                src[i + 1] = (byte)(40 + x * 5 + y);  // G
                src[i + 2] = (byte)(90 + x * 3 + y);  // B
                src[i + 3] = (byte)(x * 13);          // A (non-0xFF to verify forced 0xFF)
            }
        }

        long copied = PixelBlit.CopyRgba8ToXrgb8888(src, srcStride, dst, dstStride, width, height);
        Assert.AreEqual((long)width * 4 * height, copied);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int si = y * srcStride + x * 4;
                int di = y * dstStride + x * 4;
                Assert.AreEqual(src[si + 2], dst[di], $"B mismatch at ({x},{y})");
                Assert.AreEqual(src[si + 1], dst[di + 1], $"G mismatch at ({x},{y})");
                Assert.AreEqual(src[si], dst[di + 2], $"R mismatch at ({x},{y})");
                Assert.AreEqual((byte)0xFF, dst[di + 3], $"XRGB alpha must be 0xFF at ({x},{y})");
            }

            // Verify destination stride padding was never overwritten.
            for (int p = width * 4; p < dstStride; p++)
            {
                Assert.AreEqual((byte)0xA5, dst[y * dstStride + p], $"Padding clobbered at row {y} col {p}");
            }
        }
    }

    [TestMethod]
    public void CopyRgba8ToBgra8_AndBack_PreservesAlphaAndRoundTripsExactly()
    {
        const int width = 17; // 68 bytes: 4 SIMD vectors + 1 scalar pixel
        const int height = 4;
        const int srcStride = width * 4 + 4;
        const int midStride = width * 4 + 12;
        const int dstStride = width * 4;

        var original = new byte[srcStride * height];
        var bgra = new byte[midStride * height];
        var roundTrip = new byte[dstStride * height];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * srcStride + x * 4;
                original[i] = (byte)(x * 11 + y);
                original[i + 1] = (byte)(x * 3 + y * 17);
                original[i + 2] = (byte)(200 - x * 5);
                original[i + 3] = (byte)(50 + x * 9);
            }
        }

        PixelBlit.CopyRgba8ToBgra8(original, srcStride, bgra, midStride, width, height);

        // Check sample pixel alpha preservation.
        Assert.AreEqual(original[2], bgra[0]);
        Assert.AreEqual(original[1], bgra[1]);
        Assert.AreEqual(original[0], bgra[2]);
        Assert.AreEqual(original[3], bgra[3]);

        PixelBlit.CopyBgra8ToRgba8(bgra, midStride, roundTrip, dstStride, width, height);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width * 4; x++)
            {
                Assert.AreEqual(original[y * srcStride + x], roundTrip[y * dstStride + x]);
            }
        }
    }

    [TestMethod]
    public void CopyRgba8ToFormat_SupportsAllScanout32BitFormats()
    {
        byte[] src = [0x11, 0x22, 0x33, 0x44, 0xAA, 0xBB, 0xCC, 0x55];
        var dst = new byte[8];

        PixelBlit.CopyRgba8ToFormat(src, 8, dst, 8, 2, 1, DrmPixelFormat.Xrgb8888);
        CollectionAssert.AreEqual(new byte[] { 0x33, 0x22, 0x11, 0xFF, 0xCC, 0xBB, 0xAA, 0xFF }, dst);

        PixelBlit.CopyRgba8ToFormat(src, 8, dst, 8, 2, 1, DrmPixelFormat.Argb8888);
        CollectionAssert.AreEqual(new byte[] { 0x33, 0x22, 0x11, 0x44, 0xCC, 0xBB, 0xAA, 0x55 }, dst);

        PixelBlit.CopyRgba8ToFormat(src, 8, dst, 8, 2, 1, DrmPixelFormat.Abgr8888);
        CollectionAssert.AreEqual(src, dst);

        PixelBlit.CopyRgba8ToFormat(src, 8, dst, 8, 2, 1, DrmPixelFormat.Xbgr8888);
        CollectionAssert.AreEqual(new byte[] { 0x11, 0x22, 0x33, 0xFF, 0xAA, 0xBB, 0xCC, 0xFF }, dst);
    }

    [TestMethod]
    public void CopyRgba8ToFormat_AllowsMinimalFinalRowWithoutTrailingStridePadding()
    {
        // Last row only needs width*4 bytes, not full stride (common in tight Vulkan staging slices).
        const int width = 2;
        const int height = 2;
        const int stride = 16; // 8 active bytes + 8 padding
        var src = new byte[stride + 8]; // Row 0 (16B) + Row 1 (8B) = 24B
        var dst = new byte[stride + 8];

        src[0] = 10; src[1] = 20; src[2] = 30; src[3] = 40;
        src[16] = 50; src[17] = 60; src[18] = 70; src[19] = 80;

        long written = PixelBlit.CopyRgba8ToBgra8(src, stride, dst, stride, width, height);
        Assert.AreEqual(16, written);
        Assert.AreEqual((byte)30, dst[0]);
        Assert.AreEqual((byte)70, dst[16]);
    }

    [TestMethod]
    public void InvalidBoundsAndOverflows_AreRejected()
    {
        var buf = new byte[64];

        Assert.IsFalse(PixelBlit.TryValidateLayout(64, 16, 64, 16, rowBytes: 0, height: 1));
        Assert.IsFalse(PixelBlit.TryValidateLayout(64, 16, 64, 16, rowBytes: 16, height: 0));
        Assert.IsFalse(PixelBlit.TryValidateLayout(64, 8, 64, 16, rowBytes: 16, height: 1));
        Assert.IsFalse(PixelBlit.TryValidateLayout(64, 16, 64, 8, rowBytes: 16, height: 1));
        Assert.IsFalse(PixelBlit.TryValidateLayout(31, 16, 64, 16, rowBytes: 16, height: 2));
        Assert.IsFalse(PixelBlit.TryValidateLayout(64, int.MaxValue, 64, int.MaxValue, rowBytes: 16, height: int.MaxValue));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 16, buf, 16, 0, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 16, buf, 16, 4, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 12, buf, 16, 4, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 16, buf, 12, 4, 1));
        Assert.ThrowsExactly<ArgumentException>(() => PixelBlit.CopyRgba8ToXrgb8888(new byte[15], 16, buf, 16, 4, 1));
        Assert.ThrowsExactly<ArgumentException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 16, new byte[15], 16, 4, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PixelBlit.CopyRgba8ToXrgb8888(buf, 16, buf, 16, int.MaxValue, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => PixelBlit.CopyRgba8ToFormat(buf, 16, buf, 16, 4, 1, DrmPixelFormat.Nv12));
    }
}
