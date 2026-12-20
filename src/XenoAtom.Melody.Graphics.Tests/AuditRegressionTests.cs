using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class AuditRegressionTests
{
    [TestMethod]
    public void StridedBlitsRejectPartialOverlapBeforeWriting()
    {
        var pixels = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var original = pixels.ToArray();
        Assert.ThrowsExactly<ArgumentException>(() =>
            PixelBlit.CopyRows(pixels.AsSpan(0, 64), 16, pixels.AsSpan(4, 64), 20, 8, 3));
        CollectionAssert.AreEqual(original, pixels);
        foreach (var format in new[] { DrmPixelFormat.Xrgb8888, DrmPixelFormat.Argb8888, DrmPixelFormat.Xbgr8888 })
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                PixelBlit.CopyRgba8ToFormat(pixels.AsSpan(0, 64), 24, pixels.AsSpan(4, 64), 24, 5, 2, format));
            CollectionAssert.AreEqual(original, pixels);
        }
    }

    [TestMethod]
    public void ExactInPlaceBlitsSupportSimdTailAndPadding()
    {
        foreach (int width in new[] { 1, 3, 4, 5, 7, 8, 9 })
        {
            int stride = width * 4 + 8;
            var pixels = Enumerable.Range(0, stride * 2).Select(i => (byte)i).ToArray();
            var expected = pixels.ToArray();
            PixelBlit.CopyRgba8ToBgra8(pixels, stride, expected, stride, width, 2);
            PixelBlit.CopyRgba8ToBgra8(pixels, stride, pixels, stride, width, 2);
            CollectionAssert.AreEqual(expected, pixels);
        }
    }

    [TestMethod]
    public void ModeSelectionRejectsInvalidModesAndPreservesPreferredExactMatch()
    {
        Assert.IsNull(DrmModeSelector.SelectMode([new("bad", 0, 0, 60, false, 0)]));
        var preferred = new DrmModeSnapshot("preferred", 640, 480, 60, true, 0);
        var faster = new DrmModeSnapshot("faster", 640, 480, 75, false, 1);
        Assert.AreSame(preferred, DrmModeSelector.SelectMode([preferred, faster], 640, 480));
    }

    [TestMethod]
    public unsafe void InFormatsRejectsOverlappingArraysAndInvalidReferences()
    {
        var blob = new byte[64];
        var header = new libdrm.drm_format_modifier_blob
        {
            version = 1,
            count_formats = 1,
            formats_offset = 24,
            count_modifiers = 1,
            modifiers_offset = 24,
        };
        MemoryMarshal.Write(blob, in header);
        var modifier = new libdrm.drm_format_modifier { formats = 1, modifier = 0 };
        MemoryMarshal.Write(blob.AsSpan(24), in modifier);
        Assert.IsTrue(DrmModeSelector.ParseInFormatsBlob(blob).IsEmpty);

        header.modifiers_offset = 32;
        MemoryMarshal.Write(blob, in header);
        uint format = (uint)DrmPixelFormat.Xrgb8888;
        MemoryMarshal.Write(blob.AsSpan(24), in format);
        modifier.formats = 3; // Only one format exists.
        MemoryMarshal.Write(blob.AsSpan(32), in modifier);
        Assert.IsTrue(DrmModeSelector.ParseInFormatsBlob(blob).IsEmpty);
    }

    [TestMethod]
    public void SurfaceValidationRejectsOverlappingLinearPlanesAndUnboundedFdIndices()
    {
        var descriptor = new ClientSurfaceDescriptor(1, 1, 4, 4, DrmPixelFormat.Nv12,
            0, SurfaceBackingKind.SealedMemFd, [new(0, 4, 0), new(8, 4, 0)],
            [24UL], FileSeals.Shrink | FileSeals.Grow);
        Assert.IsFalse(ClientSurfaceValidator.Validate(descriptor).IsValid);
        Assert.IsFalse(ClientSurfaceValidator.Validate(descriptor with
        {
            BackingKind = SurfaceBackingKind.DmaBuf,
            BackingFileSizes = null,
            Planes = [new(0, 4, int.MaxValue), new(16, 4, int.MaxValue)],
        }).IsValid);
        Assert.IsFalse(ClientSurfaceValidator.Validate(descriptor with
        {
            Modifier = 1,
            BackingKind = SurfaceBackingKind.DmaBuf,
            Planes = [new(0, 4, 0)],
        }).IsValid);
    }

    [TestMethod]
    public void RectangleAndFontArithmeticDoesNotWrap()
    {
        Assert.IsTrue(new DiagnosticRect(int.MaxValue - 2, 0, 20, 1).Contains(int.MaxValue, 0));
        Assert.IsFalse(new DiagnosticRect(0, 0, -1, 10).Contains(0, 0));
        Assert.ThrowsExactly<OverflowException>(() => BitmapFont8x8.MeasureWidth("AB", int.MaxValue));
        var pixels = new byte[4];
        DiagnosticSurfaceCanvas.FillRect(pixels, 1, 1, new DiagnosticRect(-1, -1, int.MaxValue, int.MaxValue), new(1, 2, 3));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 255 }, pixels);
    }

    [TestMethod]
    public void HitTestingNeverActivatesInvisibleButtons()
    {
        foreach (var size in new[] { (1, 1), (80, 60), (320, 100), (640, 360) })
        {
            foreach (var button in Enum.GetValues<DiagnosticButtonId>())
            {
                var rect = DiagnosticSurfaceCanvas.GetButtonRect(size.Item1, size.Item2, button);
                if (rect.Width > 0 && rect.Height > 0)
                {
                    Assert.IsTrue(rect.X >= 0 && rect.Y >= 0);
                    Assert.IsTrue((long)rect.X + rect.Width <= size.Item1);
                    Assert.IsTrue((long)rect.Y + rect.Height <= size.Item2);
                }
            }
            Assert.IsNull(DiagnosticSurfaceCanvas.HitTestButton(size.Item1, size.Item2, -1, -1));
            Assert.IsNull(DiagnosticSurfaceCanvas.HitTestButton(size.Item1, size.Item2, size.Item1 + 100, size.Item2 + 100));
        }
    }

    [TestMethod]
    public void DrawingPrimitivesValidateBoundsBeforeWritingAndClipExtremeCoordinates()
    {
        var shortBuffer = new byte[3];
        Assert.ThrowsExactly<ArgumentException>(() => DiagnosticSurfaceCanvas.Clear(shortBuffer, 1, 1, new(1, 2, 3)));
        Assert.ThrowsExactly<ArgumentException>(() => DiagnosticSurfaceCanvas.FillRect(shortBuffer, 1, 1, new(0, 0, 1, 1), new(1, 2, 3)));
        CollectionAssert.AreEqual(new byte[3], shortBuffer);
        var pixels = new byte[16];
        DiagnosticSurfaceCanvas.DrawText(pixels, 2, 2, int.MinValue, int.MaxValue, "outside", new(1, 2, 3), int.MaxValue);
        DiagnosticSurfaceCanvas.StrokeRect(pixels, 2, 2, new(int.MaxValue, int.MaxValue, 100, 100), new(1, 2, 3));
        DiagnosticSurfaceCanvas.DrawCrosshair(pixels, 2, 2, int.MaxValue, int.MaxValue, 10, new(1, 2, 3), new(4, 5, 6));
        CollectionAssert.AreEqual(new byte[16], pixels);
    }

    [TestMethod]
    public void InputClampsCoordinatesSuppressesRepeatedPressesAndBoundsTextHistory()
    {
        var state = new DiagnosticDashboardState();
        state.OnPointerMove(int.MinValue, int.MaxValue, 640, 360);
        Assert.AreEqual(0, state.PointerX);
        Assert.AreEqual(359, state.PointerY);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => state.OnPointerMove(0, 0, 0, 360));
        var rect = DiagnosticSurfaceCanvas.GetButtonRect(640, 360, DiagnosticButtonId.Ping);
        state.OnPointerMove(rect.X + 1, rect.Y + 1, 640, 360);
        Assert.AreEqual(DiagnosticButtonId.Ping, state.OnPointerButton(true, 640, 360));
        Assert.IsNull(state.OnPointerButton(true, 640, 360));
        Assert.AreEqual(1, state.PingCount);
        for (int i = 0; i < 80; i++) state.OnKeyInput("KEY_A", 'A');
        Assert.AreEqual(64, state.TypedText.Length);
        Assert.AreEqual(8, state.RecentKeyEventCount);
        state.OnKeyInput("KEY_ESCAPE");
        Assert.IsTrue(state.TypedText.IsEmpty);
    }

    [TestMethod]
    public void TinyAndLargeDashboardsStayWithinTheirBuffer()
    {
        foreach (var size in new[] { (1, 1), (80, 60), (320, 100), (1920, 1080) })
        {
            int length = size.Item1 * size.Item2 * 4;
            var pixels = new byte[length + 16];
            Array.Fill(pixels, (byte)0xA5, length, 16);
            DiagnosticSurfaceCanvas.RenderDashboard(pixels.AsSpan(0, length), size.Item1, size.Item2,
                new DiagnosticDashboardState { PointerX = int.MaxValue, PointerY = int.MinValue, Fps = double.MaxValue });
            for (int i = length; i < pixels.Length; i++) Assert.AreEqual((byte)0xA5, pixels[i]);
        }
    }

    [TestMethod]
    public void DashboardHasNoSteadyStateManagedAllocations()
    {
        using var swapchain = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 180);
        using var renderer = new MelodyDiagnosticRenderer(swapchain);
        for (int i = 0; i < 10; i++) renderer.RenderFrame();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++) renderer.RenderFrame();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        var buffer = new byte[320 * 180 * 4];
        long canvasStart = GC.GetAllocatedBytesForCurrentThread();
        DiagnosticSurfaceCanvas.RenderDashboard(buffer, 320, 180, renderer.State);
        long canvasAllocated = GC.GetAllocatedBytesForCurrentThread() - canvasStart;
        Assert.AreEqual(0L, allocated, $"Canvas alone allocated {canvasAllocated} bytes.");
    }

    [TestMethod]
    public void ReadbackKeepsLastPresentedSoftwareFrameWhileNextFrameIsEdited()
    {
        using var swapchain = LavapipeDrmSwapchain.CreateHeadlessSoftware(2, 1);
        var first = swapchain.AcquireFrame();
        swapchain.ClearFrame(first, 1, 0, 0, 1);
        swapchain.PresentFrame(first);
        var next = swapchain.AcquireFrame();
        swapchain.ClearFrame(next, 0, 1, 0, 1);
        var pixels = new byte[8];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(pixels));
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0, 255, 255, 0, 0, 255 }, pixels);
        swapchain.PresentFrame(next);
    }
}