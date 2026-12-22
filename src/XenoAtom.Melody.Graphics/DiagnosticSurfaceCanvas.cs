using System.Globalization;
using System.Runtime.CompilerServices;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.Graphics;

/// <summary>
/// RGBA8 32-bit color value used by <see cref="DiagnosticSurfaceCanvas"/>.
/// </summary>
/// <param name="R">Red channel.</param>
/// <param name="G">Green channel.</param>
/// <param name="B">Blue channel.</param>
/// <param name="A">Alpha channel.</param>
public readonly record struct RgbaColor(byte R, byte G, byte B, byte A = 255);

/// <summary>
/// Pure, deterministic RGBA8 software rasterizer and layout engine for the Melody OS V1 diagnostic console.
/// Renders into caller-provided <see cref="Span{T}"/> buffers with zero native dependencies so unit tests can
/// verify pixel rendering, animation changes, theme toggling, cursor placement, keyboard echo, and button hit-testing
/// on any host OS while the live renderer uploads the surface through Vulkan.
/// </summary>
public static class DiagnosticSurfaceCanvas
{
    private readonly record struct Palette(
        RgbaColor Background,
        RgbaColor HeaderBg,
        RgbaColor PanelBg,
        RgbaColor PanelBorder,
        RgbaColor Accent,
        RgbaColor AccentDim,
        RgbaColor TextPrimary,
        RgbaColor TextMuted,
        RgbaColor ButtonBg,
        RgbaColor ButtonHoverBg,
        RgbaColor ButtonActiveBg,
        RgbaColor ButtonText,
        RgbaColor InputBg,
        RgbaColor CursorPrimary,
        RgbaColor CursorOutline);

    private readonly record struct DashboardLayout(
        int Scale,
        DiagnosticRect HeaderRect,
        DiagnosticRect ProgressBarRect,
        DiagnosticRect LeftPanelRect,
        DiagnosticRect AppSurfaceRect,
        DiagnosticRect RightPanelRect,
        DiagnosticRect FooterRect,
        DiagnosticRect PingButton,
        DiagnosticRect CycleThemeButton,
        DiagnosticRect SelfTestButton,
        DiagnosticRect RebuildButton,
        DiagnosticRect TypedBoxRect);

    /// <summary>
    /// Computes the pixel bounding rectangle of interactive button <paramref name="button"/> for a surface of
    /// <paramref name="width"/> by <paramref name="height"/> pixels.
    /// </summary>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="button">The button whose bounds are requested.</param>
    /// <returns>The button's <see cref="DiagnosticRect"/>.</returns>
    public static DiagnosticRect GetButtonRect(int width, int height, DiagnosticButtonId button)
    {
        var layout = ComputeLayout(width, height);
        return button switch
        {
            DiagnosticButtonId.Ping => layout.PingButton,
            DiagnosticButtonId.CycleTheme => layout.CycleThemeButton,
            DiagnosticButtonId.SelfTest => layout.SelfTestButton,
            DiagnosticButtonId.Rebuild => layout.RebuildButton,
            _ => default,
        };
    }

    /// <summary>
    /// Computes where the surface of an application is drawn: the part of the status panel below its text.
    /// </summary>
    /// <param name="width">Display width in pixels.</param>
    /// <param name="height">Display height in pixels.</param>
    /// <returns>The rectangle of the surface, at most 960x540, or an empty one when the display is too small.</returns>
    public static DiagnosticRect GetAppSurfaceRect(int width, int height) => ComputeLayout(width, height).AppSurfaceRect;

    /// <summary>
    /// Tests whether pointer coordinates (<paramref name="x"/>, <paramref name="y"/>) hit one of the interactive dashboard buttons.
    /// </summary>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="x">Pointer X coordinate in pixels.</param>
    /// <param name="y">Pointer Y coordinate in pixels.</param>
    /// <returns>The hit <see cref="DiagnosticButtonId"/>, or <see langword="null"/> if none.</returns>
    public static DiagnosticButtonId? HitTestButton(int width, int height, int x, int y)
    {
        if (width <= 0 || height <= 0 || x < 0 || y < 0 || x >= width || y >= height)
        {
            return null;
        }
        var layout = ComputeLayout(width, height);
        if (layout.PingButton.Contains(x, y))
        {
            return DiagnosticButtonId.Ping;
        }

        if (layout.CycleThemeButton.Contains(x, y))
        {
            return DiagnosticButtonId.CycleTheme;
        }

        if (layout.SelfTestButton.Contains(x, y))
        {
            return DiagnosticButtonId.SelfTest;
        }

        if (layout.RebuildButton.Contains(x, y))
        {
            return DiagnosticButtonId.Rebuild;
        }

        return null;
    }

    /// <summary>
    /// Renders the complete Melody OS V1 diagnostic console UI into an RGBA8 pixel buffer (<c>width * 4</c> bytes per row).
    /// </summary>
    /// <param name="rgbaBuffer">Destination RGBA8 pixel buffer.</param>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="state">Dashboard state snapshot to visualize.</param>
    public static void RenderDashboard(Span<byte> rgbaBuffer, int width, int height, DiagnosticDashboardState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        long required = checked((long)width * height * 4L);
        if (rgbaBuffer.Length < required)
        {
            throw new ArgumentException($"Destination buffer ({rgbaBuffer.Length} bytes) is smaller than {required} bytes.", nameof(rgbaBuffer));
        }

        var palette = GetPalette(state.Theme);
        var layout = ComputeLayout(width, height);
        int s = layout.Scale;
        int lineStep = (BitmapFont8x8.GlyphHeight + 4) * s;

        // 1. Background
        Clear(rgbaBuffer, width, height, palette.Background);

        // 2. Top Header Bar
        FillRect(rgbaBuffer, width, height, layout.HeaderRect, palette.HeaderBg);
        FillRect(rgbaBuffer, width, height,
            new DiagnosticRect(layout.HeaderRect.X, layout.HeaderRect.Y + layout.HeaderRect.Height - 2, layout.HeaderRect.Width, 2),
            palette.Accent);

        int pad = 10 * s;
        DrawText(
            rgbaBuffer, width, height,
            layout.HeaderRect.X + pad,
            layout.HeaderRect.Y + (6 * s),
            "MELODY OS -- V1 VULKAN / DRM DIAGNOSTIC CONSOLE",
            palette.TextPrimary,
            s);

        Span<char> scratch = stackalloc char[1024];
        // Format numeric telemetry directly: the generic interpolation handler can box these
        // values before tiered compilation optimizes it, allocating on every early frame.
        "FRAME #".AsSpan().CopyTo(scratch);
        int written = 7;
        state.FrameIndex.TryFormat(scratch[written..], out int count, "D6", CultureInfo.InvariantCulture);
        written += count;
        "  |  FPS: ".AsSpan().CopyTo(scratch[written..]);
        written += 10;
        state.Fps.TryFormat(scratch[written..], out count, "F1", CultureInfo.InvariantCulture);
        written += count;
        "  |  ".AsSpan().CopyTo(scratch[written..]);
        written += 5;
        state.LastFrameTimeMs.TryFormat(scratch[written..], out count, "F2", CultureInfo.InvariantCulture);
        written += count;
        " ms".AsSpan().CopyTo(scratch[written..]);
        written += 3;
        DrawText(
            rgbaBuffer, width, height,
            layout.HeaderRect.X + pad,
            layout.HeaderRect.Y + (6 * s) + lineStep,
            scratch[..written],
            palette.Accent,
            s);

        // 3. Live Animated Progress / Heartbeat Bar (visibly moves every single frame!)
        FillRect(rgbaBuffer, width, height, layout.ProgressBarRect, palette.AccentDim);
        StrokeRect(rgbaBuffer, width, height, layout.ProgressBarRect, palette.PanelBorder, 1);

        int innerBarW = Math.Max(1, layout.ProgressBarRect.Width - 4);
        int innerBarH = Math.Max(1, layout.ProgressBarRect.Height - 4);
        int fillW = (int)((state.FrameIndex * 11UL) % (ulong)innerBarW);
        int pulseW = Math.Max(12 * s, innerBarW / 6);
        int pulseX = layout.ProgressBarRect.X + 2 + (int)((state.FrameIndex * 17UL) % (ulong)Math.Max(1, innerBarW - pulseW + 1));

        FillRect(rgbaBuffer, width, height,
            new DiagnosticRect(layout.ProgressBarRect.X + 2, layout.ProgressBarRect.Y + 2, fillW, innerBarH),
            palette.Accent);
        FillRect(rgbaBuffer, width, height,
            new DiagnosticRect(pulseX, layout.ProgressBarRect.Y + 2, Math.Min(pulseW, innerBarW), innerBarH),
            palette.TextPrimary);

        // 4. Left Panel: System Status
        FillRect(rgbaBuffer, width, height, layout.LeftPanelRect, palette.PanelBg);
        StrokeRect(rgbaBuffer, width, height, layout.LeftPanelRect, palette.PanelBorder, 2);

        int lx = layout.LeftPanelRect.X + pad;
        int ly = layout.LeftPanelRect.Y + pad;
        var leftClip = new DiagnosticRect(layout.LeftPanelRect.X + 2, layout.LeftPanelRect.Y + 2, Math.Max(0, layout.LeftPanelRect.Width - pad - 2), Math.Max(0, layout.LeftPanelRect.Height - 4));
        DrawTextClipped(rgbaBuffer, width, height, lx, ly, "SYSTEM STATUS", palette.Accent, s, leftClip);
        ly += lineStep + (4 * s);

        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "GENERATION:", state.GenerationId, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "KERNEL:", state.KernelSummary, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "BACKEND:", state.VulkanBackendName, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "GPU DEVICE:", state.GpuDeviceName, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "DRM MODE:", state.DrmModeDescription, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "RUNTIME:", state.RuntimeVersion, palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "SELF-BUILD:", state.SelfBuildStatus, palette, s, leftClip); ly += lineStep;
        state.CopiedBytes.TryFormat(scratch, out written, provider: CultureInfo.InvariantCulture);
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "COPY BYTES:", scratch[..written], palette, s, leftClip); ly += lineStep;
        state.PingCount.TryFormat(scratch, out written, provider: CultureInfo.InvariantCulture);
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "PING COUNT:", scratch[..written], palette, s, leftClip); ly += lineStep;
        DrawKeyValue(rgbaBuffer, width, height, lx, ly, "THEME:", DiagnosticDashboardState.GetThemeDisplayName(state.Theme), palette, s, leftClip);
        if (!string.IsNullOrEmpty(state.DisplayDiagnosticNote))
        {
            ly += lineStep;
            DrawKeyValueWrapped(rgbaBuffer, width, height, lx, ly, "GPU NOTE:", state.DisplayDiagnosticNote, palette, s, leftClip, lineStep, maxLines: 2);
        }

        if (state.AppFrame is { Width: > 0 } appFrame)
        {
            DrawAppFrame(rgbaBuffer, width, height, layout.AppSurfaceRect, appFrame, palette.Accent);
        }

        // 5. Right Panel: Interactive Controls & Live Input Monitor
        FillRect(rgbaBuffer, width, height, layout.RightPanelRect, palette.PanelBg);
        StrokeRect(rgbaBuffer, width, height, layout.RightPanelRect, palette.PanelBorder, 2);

        int rx = layout.RightPanelRect.X + pad;
        int ry = layout.RightPanelRect.Y + pad;
        var rightClip = new DiagnosticRect(layout.RightPanelRect.X + 2, layout.RightPanelRect.Y + 2, Math.Max(0, layout.RightPanelRect.Width - pad - 2), Math.Max(0, layout.RightPanelRect.Height - 4));
        DrawTextClipped(rgbaBuffer, width, height, rx, ry, "INTERACTIVE CONTROLS & INPUT", palette.Accent, s, rightClip);

        DrawButton(rgbaBuffer, width, height, layout.PingButton, "PING", DiagnosticButtonId.Ping, state, palette, s);
        DrawButton(rgbaBuffer, width, height, layout.CycleThemeButton, "THEME", DiagnosticButtonId.CycleTheme, state, palette, s);
        DrawButton(rgbaBuffer, width, height, layout.SelfTestButton, "SELF-TEST", DiagnosticButtonId.SelfTest, state, palette, s);
        DrawButton(rgbaBuffer, width, height, layout.RebuildButton, "REBUILD", DiagnosticButtonId.Rebuild, state, palette, s);

        int actionY = layout.PingButton.Y + layout.PingButton.Height + (8 * s);
        DrawTextClipped(rgbaBuffer, width, height, rx, actionY, state.LastActionMessage, palette.Accent, s, rightClip);

        // Typed text input box
        int inputLabelY = layout.TypedBoxRect.Y - lineStep;
        DrawText(rgbaBuffer, width, height, rx, inputLabelY, "TYPED INPUT BUFFER:", palette.TextMuted, s);
        FillRect(rgbaBuffer, width, height, layout.TypedBoxRect, palette.InputBg);
        StrokeRect(rgbaBuffer, width, height, layout.TypedBoxRect, palette.Accent, 1);

        int textY = layout.TypedBoxRect.Y + Math.Max(2, (layout.TypedBoxRect.Height - (BitmapFont8x8.GlyphHeight * s)) / 2);
        var typed = state.TypedText;
        int visibleChars = Math.Max(0, (layout.TypedBoxRect.Width - 16 * s) / (BitmapFont8x8.GlyphWidth * s));
        typed = typed[^Math.Min(typed.Length, visibleChars)..];
        DrawTextClipped(rgbaBuffer, width, height, layout.TypedBoxRect.X + (6 * s), textY, typed, palette.TextPrimary, s, layout.TypedBoxRect);

        // Blinking caret every 15 frames
        if (((state.FrameIndex / 15UL) & 1UL) == 0UL)
        {
            int caretX = layout.TypedBoxRect.X + (6 * s) + BitmapFont8x8.MeasureWidth(typed, s) + (2 * s);
            if (caretX + (2 * s) < layout.TypedBoxRect.X + layout.TypedBoxRect.Width - 2)
            {
                FillRect(rgbaBuffer, width, height,
                    new DiagnosticRect(caretX, textY, Math.Max(2, 2 * s), BitmapFont8x8.GlyphHeight * s),
                    palette.Accent);
            }
        }

        // Recent keyboard events list
        int keysY = layout.TypedBoxRect.Y + layout.TypedBoxRect.Height + (10 * s);
        DrawText(rgbaBuffer, width, height, rx, keysY, "RECENT KEY EVENTS:", palette.TextMuted, s);
        keysY += lineStep;
        if (state.RecentKeyEventCount == 0)
        {
            DrawText(rgbaBuffer, width, height, rx + (4 * s), keysY, "(none yet)", palette.TextMuted, s);
        }
        else
        {
            for (int i = 0; i < state.RecentKeyEventCount; i++)
            {
                if (keysY + (BitmapFont8x8.GlyphHeight * s) > layout.RightPanelRect.Y + layout.RightPanelRect.Height - pad)
                {
                    break;
                }

                DrawTextClipped(rgbaBuffer, width, height, rx + (4 * s), keysY, state.GetRecentKeyEvent(i), palette.TextPrimary, s, rightClip);
                keysY += lineStep;
            }
        }

        // 6. Footer Bar
        FillRect(rgbaBuffer, width, height, layout.FooterRect, palette.HeaderBg);
        FillRect(rgbaBuffer, width, height,
            new DiagnosticRect(layout.FooterRect.X, layout.FooterRect.Y, layout.FooterRect.Width, 2),
            palette.PanelBorder);

        scratch.TryWrite(CultureInfo.InvariantCulture,
            $"RES: {width}x{height}  |  PTR: ({state.PointerX},{state.PointerY}) {(state.PointerDown ? "[DOWN]" : "[UP]")}  |  REBUILDS: {state.RebuildRequestCount}", out written);
        DrawText(
            rgbaBuffer, width, height,
            layout.FooterRect.X + pad,
            layout.FooterRect.Y + Math.Max(4, (layout.FooterRect.Height - (BitmapFont8x8.GlyphHeight * s)) / 2),
            scratch[..written],
            palette.TextPrimary,
            s);

        // 7. Interactive Pointer Crosshair (rendered last so it's always sharply visible)
        DrawCrosshair(rgbaBuffer, width, height, state.PointerX, state.PointerY, 10 * s, palette.CursorPrimary, palette.CursorOutline);
    }

    /// <summary>Fills the entire RGBA8 buffer with <paramref name="color"/>.</summary>
    public static void Clear(Span<byte> rgbaBuffer, int width, int height, RgbaColor color)
    {
        int byteCount = ValidateBuffer(rgbaBuffer, width, height);
        for (int i = 0; i < byteCount; i += 4)
        {
            rgbaBuffer[i] = color.R;
            rgbaBuffer[i + 1] = color.G;
            rgbaBuffer[i + 2] = color.B;
            rgbaBuffer[i + 3] = color.A;
        }
    }

    /// <summary>Fills a clipped rectangle in an RGBA8 buffer.</summary>
    public static void FillRect(Span<byte> rgbaBuffer, int width, int height, DiagnosticRect rect, RgbaColor color)
    {
        ValidateBuffer(rgbaBuffer, width, height);
        FillRectCore(rgbaBuffer, width, height, rect.X, rect.Y, rect.Width, rect.Height, color);
    }

    private static void FillRectCore(Span<byte> rgbaBuffer, int width, int height, long x, long y, long w, long h, RgbaColor color)
    {
        int x0 = (int)Math.Clamp(x, 0, width);
        int y0 = (int)Math.Clamp(y, 0, height);
        int x1 = (int)Math.Clamp(x + w, 0, width);
        int y1 = (int)Math.Clamp(y + h, 0, height);
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        int stride = width * 4;
        for (int row = y0; row < y1; row++)
        {
            int rowStart = row * stride + x0 * 4;
            int rowEnd = row * stride + x1 * 4;
            for (int i = rowStart; i < rowEnd; i += 4)
            {
                rgbaBuffer[i] = color.R;
                rgbaBuffer[i + 1] = color.G;
                rgbaBuffer[i + 2] = color.B;
                rgbaBuffer[i + 3] = color.A;
            }
        }
    }

    /// <summary>Draws a rectangle outline of thickness <paramref name="thickness"/> pixels.</summary>
    public static void StrokeRect(Span<byte> rgbaBuffer, int width, int height, DiagnosticRect rect, RgbaColor color, int thickness = 1)
    {
        ValidateBuffer(rgbaBuffer, width, height);
        if (rect.Width <= 0 || rect.Height <= 0 || thickness <= 0)
        {
            return;
        }

        int t = Math.Min(thickness, Math.Min(rect.Width, rect.Height));
        FillRectCore(rgbaBuffer, width, height, rect.X, rect.Y, rect.Width, t, color);
        FillRectCore(rgbaBuffer, width, height, rect.X, (long)rect.Y + rect.Height - t, rect.Width, t, color);
        FillRectCore(rgbaBuffer, width, height, rect.X, rect.Y, t, rect.Height, color);
        FillRectCore(rgbaBuffer, width, height, (long)rect.X + rect.Width - t, rect.Y, t, rect.Height, color);
    }

    /// <summary>
    /// Renders ASCII text using <see cref="BitmapFont8x8"/> at integer <paramref name="scale"/>.
    /// </summary>
    public static void DrawText(
        Span<byte> rgbaBuffer,
        int width,
        int height,
        int x,
        int y,
        ReadOnlySpan<char> text,
        RgbaColor color,
        int scale = 1)
    {
        ValidateBuffer(rgbaBuffer, width, height);
        DrawTextClipped(rgbaBuffer, width, height, x, y, text, color, scale, new(0, 0, width, height));
    }

    private static void DrawTextClipped(
        Span<byte> rgbaBuffer, int width, int height, int x, int y, ReadOnlySpan<char> text,
        RgbaColor color, int scale, DiagnosticRect clip)
    {
        if (text.IsEmpty || scale <= 0)
        {
            return;
        }

        long advance = (long)BitmapFont8x8.GlyphWidth * scale;
        long curX = x;
        long clipRight = Math.Min(width, (long)clip.X + clip.Width);
        long clipBottom = Math.Min(height, (long)clip.Y + clip.Height);
        long clipLeft = Math.Max(0, clip.X);
        long clipTop = Math.Max(0, clip.Y);
        if (clipLeft >= clipRight || clipTop >= clipBottom || y >= clipBottom || (long)y + advance <= clipTop)
        {
            return;
        }

        int firstChar = (int)Math.Min(text.Length, Math.Max(0, (clipLeft - curX) / advance));
        curX += firstChar * advance;
        for (int c = firstChar; c < text.Length; c++)
        {
            if (curX >= clipRight)
            {
                break;
            }

            if (curX + advance > clipLeft)
            {
                var glyph = BitmapFont8x8.GetGlyph(text[c]);
                for (int gy = 0; gy < BitmapFont8x8.GlyphHeight; gy++)
                {
                    byte rowBits = glyph[gy];
                    if (rowBits == 0)
                    {
                        continue;
                    }

                    for (int gx = 0; gx < BitmapFont8x8.GlyphWidth; gx++)
                    {
                        if ((rowBits & (0x80 >> gx)) == 0)
                        {
                            continue;
                        }

                        long left = Math.Max(clipLeft, curX + (long)gx * scale);
                        long top = Math.Max(clipTop, (long)y + (long)gy * scale);
                        long right = Math.Min(clipRight, curX + (long)(gx + 1) * scale);
                        long bottom = Math.Min(clipBottom, (long)y + (long)(gy + 1) * scale);
                        FillRectCore(rgbaBuffer, width, height, left, top, right - left, bottom - top, color);
                    }
                }
            }

            curX += advance;
        }
    }

    /// <summary>Draws a high-contrast crosshair cursor centered at (<paramref name="cx"/>, <paramref name="cy"/>).</summary>
    public static void DrawCrosshair(
        Span<byte> rgbaBuffer,
        int width,
        int height,
        int cx,
        int cy,
        int radius,
        RgbaColor primary,
        RgbaColor outline)
    {
        ValidateBuffer(rgbaBuffer, width, height);
        long r = Math.Max(4, radius);
        // Dark/contrast outline for visibility on any theme
        FillRectCore(rgbaBuffer, width, height, cx - r - 1, (long)cy - 2, (r * 2) + 3, 5, outline);
        FillRectCore(rgbaBuffer, width, height, (long)cx - 2, cy - r - 1, 5, (r * 2) + 3, outline);
        // Bright inner cross
        FillRectCore(rgbaBuffer, width, height, cx - r, (long)cy - 1, (r * 2) + 1, 3, primary);
        FillRectCore(rgbaBuffer, width, height, (long)cx - 1, cy - r, 3, (r * 2) + 1, primary);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ValidateBuffer(Span<byte> rgbaBuffer, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        long pixels = (long)width * height;
        if (pixels > rgbaBuffer.Length / 4)
        {
            throw new ArgumentException("The buffer is smaller than the surface dimensions.", nameof(rgbaBuffer));
        }
        return (int)(pixels * 4);
    }

    private static void DrawKeyValue(
        Span<byte> rgbaBuffer,
        int width,
        int height,
        int x,
        int y,
        string label,
        ReadOnlySpan<char> value,
        in Palette palette,
        int scale,
        DiagnosticRect clip)
    {
        DrawTextClipped(rgbaBuffer, width, height, x, y, label, palette.TextMuted, scale, clip);
        int valX = x + (12 * BitmapFont8x8.GlyphWidth * scale);
        DrawTextClipped(rgbaBuffer, width, height, valX, y, value, palette.TextPrimary, scale, clip);
    }

    private static void DrawKeyValueWrapped(
        Span<byte> rgbaBuffer,
        int width,
        int height,
        int x,
        int y,
        string label,
        ReadOnlySpan<char> value,
        in Palette palette,
        int scale,
        DiagnosticRect clip,
        int lineStep,
        int maxLines)
    {
        DrawTextClipped(rgbaBuffer, width, height, x, y, label, palette.TextMuted, scale, clip);
        int valX = x + (12 * BitmapFont8x8.GlyphWidth * scale);
        int glyphW = BitmapFont8x8.GlyphWidth * scale;
        int availChars = glyphW > 0 ? Math.Max(1, (clip.X + clip.Width - valX) / glyphW) : value.Length;

        int lineY = y;
        for (int line = 0; line < maxLines && !value.IsEmpty; line++)
        {
            if (lineY + (BitmapFont8x8.GlyphHeight * scale) > clip.Y + clip.Height)
            {
                break;
            }

            int take = Math.Min(value.Length, availChars);
            if (take < value.Length && line + 1 < maxLines)
            {
                int space = value[..take].LastIndexOf(' ');
                if (space > availChars / 2)
                {
                    take = space;
                }
            }

            DrawTextClipped(rgbaBuffer, width, height, valX, lineY, value[..take], palette.Accent, scale, clip);
            value = value[take..].TrimStart();
            lineY += lineStep;
        }
    }

    private static void DrawButton(
        Span<byte> rgbaBuffer,
        int width,
        int height,
        DiagnosticRect rect,
        string label,
        DiagnosticButtonId id,
        DiagnosticDashboardState state,
        in Palette palette,
        int scale)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }
        bool hovered = state.HoveredButton == id;
        bool active = hovered && state.PointerDown;
        var bg = active ? palette.ButtonActiveBg : hovered ? palette.ButtonHoverBg : palette.ButtonBg;

        FillRect(rgbaBuffer, width, height, rect, bg);
        StrokeRect(rgbaBuffer, width, height, rect, hovered ? palette.TextPrimary : palette.Accent, 2);

        int textW = BitmapFont8x8.MeasureWidth(label, scale);
        int textH = BitmapFont8x8.GlyphHeight * scale;
        int tx = rect.X + Math.Max(4, (rect.Width - textW) / 2);
        int ty = rect.Y + Math.Max(2, (rect.Height - textH) / 2);
        DrawTextClipped(rgbaBuffer, width, height, tx, ty, label, palette.ButtonText, scale, rect);
    }

    private static void DrawAppFrame(Span<byte> rgbaBuffer, int width, int height, DiagnosticRect rect, ClientSurfaceFrame frame, RgbaColor border)
    {
        if (frame.Width > rect.Width || frame.Height > rect.Height)
        {
            return;
        }

        // The rectangle is inside the display, so the rows don't need any clipping
        int x = rect.X + (rect.Width - frame.Width) / 2;
        int y = rect.Y + (rect.Height - frame.Height) / 2;
        int rowBytes = frame.Width * 4;
        ReadOnlySpan<byte> pixels = frame.Pixels;
        for (int row = 0; row < frame.Height; row++)
        {
            pixels.Slice(row * rowBytes, rowBytes).CopyTo(rgbaBuffer[(((y + row) * width + x) * 4)..]);
        }
        StrokeRect(rgbaBuffer, width, height, new DiagnosticRect(x - 1, y - 1, frame.Width + 2, frame.Height + 2), border, 1);
    }

    private static DashboardLayout ComputeLayout(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return default;
        }
        int scale = width >= 960 && height >= 540 ? 2 : 1;
        int margin = 12 * scale;
        int headerH = 54 * scale;
        int footerH = 24 * scale;

        var headerRect = new DiagnosticRect(0, 0, width, headerH);
        var progressRect = new DiagnosticRect(margin, headerH - (14 * scale), Math.Max(20, width - margin * 2), 8 * scale);
        var footerRect = new DiagnosticRect(0, Math.Max(0, height - footerH), width, Math.Min(height, footerH));

        int contentTop = headerH + margin;
        int contentH = Math.Max(40, footerRect.Y - contentTop - margin);
        int halfW = Math.Max(40, (width - margin * 3) / 2);

        var leftPanel = new DiagnosticRect(margin, contentTop, halfW, contentH);
        var rightPanel = new DiagnosticRect(margin * 2 + halfW, contentTop, Math.Max(40, width - (margin * 3 + halfW)), contentH);

        int innerPad = 10 * scale;
        int btnGap = 6 * scale;
        int btnY = rightPanel.Y + innerPad + (BitmapFont8x8.GlyphHeight + 8) * scale;
        int btnH = 26 * scale;
        int availBtnW = Math.Max(40, rightPanel.Width - innerPad * 2 - btnGap * 3);
        int btn1W = (availBtnW * 20) / 100;
        int btn2W = (availBtnW * 22) / 100;
        int btn3W = (availBtnW * 32) / 100;
        int btn4W = availBtnW - btn1W - btn2W - btn3W;

        var pingBtn = new DiagnosticRect(rightPanel.X + innerPad, btnY, btn1W, btnH);
        var themeBtn = new DiagnosticRect(pingBtn.X + btn1W + btnGap, btnY, btn2W, btnH);
        var selfTestBtn = new DiagnosticRect(themeBtn.X + btn2W + btnGap, btnY, btn3W, btnH);
        var rebuildBtn = new DiagnosticRect(selfTestBtn.X + btn3W + btnGap, btnY, btn4W, btnH);

        // Only the visible area above the footer is interactive. The same rectangles drive rendering.
        pingBtn = Clip(pingBtn, width, footerRect.Y);
        themeBtn = Clip(themeBtn, width, footerRect.Y);
        selfTestBtn = Clip(selfTestBtn, width, footerRect.Y);
        rebuildBtn = Clip(rebuildBtn, width, footerRect.Y);

        int lineStep = (BitmapFont8x8.GlyphHeight + 4) * scale;

        // Below the title, the 10 lines and the note of 2 lines of the status panel
        int appTop = leftPanel.Y + innerPad + (lineStep * 13) + (8 * scale);
        int appW = Math.Min(960, leftPanel.Width - innerPad * 2);
        int appH = Math.Min(540, Math.Min(leftPanel.Y + leftPanel.Height, footerRect.Y) - innerPad - appTop);
        var appSurface = appW >= 64 && appH >= 64
            ? new DiagnosticRect(leftPanel.X + (leftPanel.Width - appW) / 2, appTop, appW, appH)
            : default;

        int typedBoxY = btnY + btnH + (14 * scale) + lineStep * 2;
        var typedBox = new DiagnosticRect(
            rightPanel.X + innerPad,
            typedBoxY,
            Math.Max(20, rightPanel.Width - innerPad * 2),
            20 * scale);

        return new DashboardLayout(
            scale,
            headerRect,
            progressRect,
            leftPanel,
            appSurface,
            rightPanel,
            footerRect,
            pingBtn,
            themeBtn,
            selfTestBtn,
            rebuildBtn,
            typedBox);
    }

    private static DiagnosticRect Clip(DiagnosticRect rect, int width, int height)
    {
        int x = Math.Clamp(rect.X, 0, width);
        int y = Math.Clamp(rect.Y, 0, height);
        int right = (int)Math.Clamp((long)rect.X + rect.Width, x, width);
        int bottom = (int)Math.Clamp((long)rect.Y + rect.Height, y, height);
        return new(x, y, right - x, bottom - y);
    }

    private static Palette GetPalette(DiagnosticTheme theme) => theme switch
    {
        DiagnosticTheme.AmberTerminal => new Palette(
            Background: new RgbaColor(16, 13, 10),
            HeaderBg: new RgbaColor(32, 24, 16),
            PanelBg: new RgbaColor(24, 19, 14),
            PanelBorder: new RgbaColor(120, 82, 24),
            Accent: new RgbaColor(255, 184, 48),
            AccentDim: new RgbaColor(72, 48, 16),
            TextPrimary: new RgbaColor(255, 232, 184),
            TextMuted: new RgbaColor(196, 148, 86),
            ButtonBg: new RgbaColor(64, 44, 18),
            ButtonHoverBg: new RgbaColor(108, 74, 24),
            ButtonActiveBg: new RgbaColor(255, 184, 48),
            ButtonText: new RgbaColor(255, 246, 224),
            InputBg: new RgbaColor(12, 9, 6),
            CursorPrimary: new RgbaColor(255, 255, 120),
            CursorOutline: new RgbaColor(0, 0, 0)),

        DiagnosticTheme.HighContrastLight => new Palette(
            Background: new RgbaColor(238, 242, 248),
            HeaderBg: new RgbaColor(214, 224, 238),
            PanelBg: new RgbaColor(252, 253, 255),
            PanelBorder: new RgbaColor(32, 64, 112),
            Accent: new RgbaColor(0, 102, 204),
            AccentDim: new RgbaColor(186, 208, 234),
            TextPrimary: new RgbaColor(16, 24, 36),
            TextMuted: new RgbaColor(68, 84, 108),
            ButtonBg: new RgbaColor(206, 222, 244),
            ButtonHoverBg: new RgbaColor(154, 194, 240),
            ButtonActiveBg: new RgbaColor(0, 102, 204),
            ButtonText: new RgbaColor(12, 20, 32),
            InputBg: new RgbaColor(255, 255, 255),
            CursorPrimary: new RgbaColor(220, 20, 60),
            CursorOutline: new RgbaColor(255, 255, 255)),

        _ => new Palette(
            Background: new RgbaColor(10, 16, 28),
            HeaderBg: new RgbaColor(16, 28, 48),
            PanelBg: new RgbaColor(15, 24, 40),
            PanelBorder: new RgbaColor(44, 96, 148),
            Accent: new RgbaColor(56, 220, 255),
            AccentDim: new RgbaColor(22, 64, 92),
            TextPrimary: new RgbaColor(232, 244, 255),
            TextMuted: new RgbaColor(132, 168, 204),
            ButtonBg: new RgbaColor(24, 52, 84),
            ButtonHoverBg: new RgbaColor(38, 88, 136),
            ButtonActiveBg: new RgbaColor(56, 220, 255),
            ButtonText: new RgbaColor(245, 252, 255),
            InputBg: new RgbaColor(8, 12, 22),
            CursorPrimary: new RgbaColor(255, 96, 96),
            CursorOutline: new RgbaColor(0, 0, 0)),
    };
}
