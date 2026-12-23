// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;

namespace XenoAtom.Melody.Dashboard;

/// <summary>Draws rectangles and text into an image. What is outside of the image is cut. A color is <c>0xRRGGBB</c>.</summary>
internal readonly ref struct Canvas(Span<uint> pixels, int width, int height)
{
    private readonly Span<uint> _pixels = pixels;

    internal int Width => width;

    internal int Height => height;

    internal void Fill(Rectangle area, uint color)
    {
        area.Intersect(new Rectangle(0, 0, width, height));
        for (int y = area.Top; y < area.Bottom; y++) _pixels.Slice(y * width + area.Left, area.Width).Fill(color);
    }

    /// <summary>Draws the border of an area, inside of it.</summary>
    internal void DrawBorder(Rectangle area, uint color, int thickness)
    {
        Fill(area with { Height = thickness }, color);
        Fill(area with { Y = area.Bottom - thickness, Height = thickness }, color);
        Fill(area with { Width = thickness }, color);
        Fill(area with { X = area.Right - thickness, Width = thickness }, color);
    }

    /// <summary>Draws one line of text, with a question mark for each character that the font does not have.</summary>
    /// <param name="text">The text.</param>
    /// <param name="area">Where the text begins, and where it is cut.</param>
    /// <param name="color">The color.</param>
    /// <param name="scale">How many pixels a dot of the font has.</param>
    internal void DrawText(ReadOnlySpan<char> text, Rectangle area, uint color, int scale)
    {
        int characterWidth = BitmapFont8x8.GlyphWidth * scale;
        int count = Math.Clamp(area.Width / characterWidth, 0, text.Length);
        for (int i = 0; i < count; i++) DrawCharacter(text[i], area.X + i * characterWidth, area.Y, color, scale);
    }

    private void DrawCharacter(char character, int x, int y, uint color, int scale)
    {
        ReadOnlySpan<byte> glyph = BitmapFont8x8.GetGlyph(character);
        for (int row = 0; row < glyph.Length; row++)
        {
            for (int column = 0; column < BitmapFont8x8.GlyphWidth; column++)
            {
                if ((glyph[row] & (0x80 >> column)) != 0) Fill(new Rectangle(x + column * scale, y + row * scale, scale, scale), color);
            }
        }
    }
}
