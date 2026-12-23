using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Vulkan;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class DiagnosticRendererTests
{
    [TestMethod]
    public void BitmapFont8x8_ProvidesNonEmptyGlyphsAndMeasuresWidth()
    {
        var glyphA = BitmapFont8x8.GetGlyph('A');
        Assert.AreEqual(8, glyphA.Length);
        int setBits = 0;
        foreach (byte row in glyphA)
        {
            setBits += int.PopCount(row);
        }

        Assert.IsGreaterThan(10, setBits, "Glyph 'A' must contain visible ink pixels.");

        var glyphSpace = BitmapFont8x8.GetGlyph(' ');
        foreach (byte row in glyphSpace)
        {
            Assert.AreEqual((byte)0, row);
        }

        // Non-ASCII substitutes '?'
        CollectionAssert.AreEqual(BitmapFont8x8.GetGlyph('?').ToArray(), BitmapFont8x8.GetGlyph('\u2603').ToArray());
        Assert.AreEqual(48, BitmapFont8x8.MeasureWidth("MELODY", scale: 1));
        Assert.AreEqual(96, BitmapFont8x8.MeasureWidth("MELODY", scale: 2));
    }

    [TestMethod]
    public void Renderer_ProducesNonEmptyAnimatedFramesAndRespondsToButtonsPointerAndKeyboard()
    {
        const int width = 640;
        const int height = 360;

        using var swapchain = LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height);
        using var renderer = new MelodyDiagnosticRenderer(swapchain);

        var frame0 = new byte[width * height * 4];
        var frame1 = new byte[width * height * 4];

        var m0 = renderer.RenderFrame();
        Assert.AreEqual(1UL, m0.FrameCount);
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frame0));
        Assert.IsTrue(HasNonZeroPixels(frame0), "Rendered frame 0 must not be blank.");

        var m1 = renderer.RenderFrame();
        Assert.AreEqual(2UL, m1.FrameCount);
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frame1));
        Assert.IsGreaterThan(0, CountDifferingPixels(frame0, frame1), "Consecutive frames must visibly animate.");

        // 1. Click PING button
        var pingRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.Ping);
        renderer.HandlePointerMove(pingRect.X + pingRect.Width / 2, pingRect.Y + pingRect.Height / 2);
        Assert.AreEqual(DiagnosticButtonId.Ping, renderer.State.HoveredButton);
        Assert.AreEqual(DiagnosticButtonId.Ping, renderer.HandlePointerButton(pressed: true));
        Assert.IsNull(renderer.HandlePointerButton(pressed: false));
        Assert.AreEqual(1, renderer.State.PingCount);
        StringAssert.Contains(renderer.State.LastActionMessage, "PING #1");

        // 2. Click CYCLE THEME button and verify large full-screen pixel delta
        var beforeTheme = new byte[width * height * 4];
        renderer.RenderFrame();
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(beforeTheme));

        var themeRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.CycleTheme);
        renderer.HandlePointerMove(themeRect.X + themeRect.Width / 2, themeRect.Y + themeRect.Height / 2);
        Assert.AreEqual(DiagnosticButtonId.CycleTheme, renderer.HandlePointerButton(pressed: true));
        renderer.HandlePointerButton(pressed: false);
        Assert.AreEqual(DiagnosticTheme.AmberTerminal, renderer.State.Theme);

        var afterTheme = new byte[width * height * 4];
        renderer.RenderFrame();
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(afterTheme));
        int themeDiff = CountDifferingPixels(beforeTheme, afterTheme);
        Assert.IsGreaterThan((width * height) / 2, themeDiff, "Cycling theme must visibly repaint the majority of pixels.");

        // 3. Click REBUILD button
        var rebuildRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.Rebuild);
        renderer.HandlePointerMove(rebuildRect.X + rebuildRect.Width / 2, rebuildRect.Y + rebuildRect.Height / 2);
        Assert.AreEqual(DiagnosticButtonId.Rebuild, renderer.HandlePointerButton(pressed: true));
        renderer.HandlePointerButton(pressed: false);
        Assert.AreEqual(1, renderer.State.RebuildRequestCount);
        StringAssert.Contains(renderer.State.SelfBuildStatus, "REBUILD #1");

        // 4. Pointer miss outside buttons + crosshair movement visible in pixels
        renderer.HandlePointerMove(20, 20);
        Assert.IsNull(renderer.State.HoveredButton);
        Assert.IsNull(renderer.HandlePointerButton(pressed: true));
        renderer.HandlePointerButton(pressed: false);

        var beforeMove = new byte[width * height * 4];
        renderer.RenderFrame();
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(beforeMove));

        renderer.HandlePointerMove(120, 120);
        var afterMove = new byte[width * height * 4];
        renderer.RenderFrame();
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(afterMove));
        Assert.IsGreaterThan(20, CountDifferingPixels(beforeMove, afterMove));

        // 5. Keyboard typing, backspace, enter, escape clear
        renderer.HandleKeyInput("KEY_H", 'H');
        renderer.HandleKeyInput("KEY_I", 'I');
        renderer.HandleKeyInput("KEY_X", 'X');
        renderer.HandleKeyInput("KEY_BACKSPACE", '\b');
        Assert.AreEqual("HI", renderer.State.TypedTextString);
        Assert.AreEqual(4, renderer.State.RecentKeyEventCount);

        renderer.HandleKeyInput("KEY_ENTER", '\n');
        StringAssert.Contains(renderer.State.LastActionMessage, "HI");

        renderer.HandleKeyInput("KEY_ESC", '\u001B');
        Assert.AreEqual(string.Empty, renderer.State.TypedTextString);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DisplaySwapchainFactory_HeadlessMode_RendersAndReadsBackCleanly(bool isPreloaded)
    {
        // It needs neither a display nor Vulkan.
        if (isPreloaded) DisplaySwapchainFactory.Preload();
        var result = DisplaySwapchainFactory.Create(new DisplaySwapchainOptions
        {
            Headless = true,
            PreferredWidth = 320,
            PreferredHeight = 180,
            AllowSoftwareHeadlessFallback = true,
        });

        using var swapchain = result.Swapchain;
        using var renderer = new MelodyDiagnosticRenderer(swapchain);

        var metrics = renderer.RenderFrame();
        Assert.AreEqual(320, metrics.Width);
        Assert.AreEqual(180, metrics.Height);
        Assert.AreEqual(1UL, metrics.FrameCount);

        var pixels = new byte[320 * 180 * 4];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(pixels));
        Assert.IsTrue(HasNonZeroPixels(pixels));
    }

    [TestMethod]
    public void DiagnosticSurfaceCanvas_RendersAndHitTestsSelfTestButton()
    {
        const int width = 1280;
        const int height = 720;
        var rect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.SelfTest);
        Assert.IsTrue(rect.Width > 20 && rect.Height > 10);

        int cx = rect.X + (rect.Width / 2);
        int cy = rect.Y + (rect.Height / 2);
        Assert.AreEqual(DiagnosticButtonId.SelfTest, DiagnosticSurfaceCanvas.HitTestButton(width, height, cx, cy));

        var state = new DiagnosticDashboardState();
        var frameA = new byte[width * height * 4];
        DiagnosticSurfaceCanvas.RenderDashboard(frameA, width, height, state);

        state.OnPointerMove(width, height, cx, cy);
        var activated = state.OnPointerButton(true, width, height);
        Assert.AreEqual(DiagnosticButtonId.SelfTest, activated);
        Assert.AreEqual(1, state.SelfTestRequestCount);

        var frameB = new byte[width * height * 4];
        DiagnosticSurfaceCanvas.RenderDashboard(frameB, width, height, state);
        Assert.IsTrue(CountDifferingPixels(frameA, frameB) > 100);
    }

    [TestMethod]
    public void DiagnosticSurfaceCanvas_RendersDisplayDiagnosticNoteWhenPresent()
    {
        const int width = 1280;
        const int height = 720;

        var withoutNote = new DiagnosticDashboardState { DisplayDiagnosticNote = string.Empty };
        var withNote = new DiagnosticDashboardState { DisplayDiagnosticNote = "simpledrm lacks VK_EXT_physical_device_drm" };

        var frameA = new byte[width * height * 4];
        var frameB = new byte[width * height * 4];
        DiagnosticSurfaceCanvas.RenderDashboard(frameA, width, height, withoutNote);
        DiagnosticSurfaceCanvas.RenderDashboard(frameB, width, height, withNote);

        Assert.IsGreaterThan(100, CountDifferingPixels(frameA, frameB), "DisplayDiagnosticNote should visibly render on the dashboard.");
    }

    private static bool HasNonZeroPixels(ReadOnlySpan<byte> rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] != 0 || rgba[i + 1] != 0 || rgba[i + 2] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int CountDifferingPixels(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int diff = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2] || a[i + 3] != b[i + 3])
            {
                diff++;
            }
        }

        return diff;
    }
}
