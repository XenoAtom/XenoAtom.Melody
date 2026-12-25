// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Dashboard;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>Reads the text in a picture of the settings page, as a person does: the characters of its font, each with its color. The title is too large for it.</summary>
internal sealed class ScreenText
{
    private static readonly Dictionary<ulong, char> s_glyphs = CreateGlyphs();

    private ScreenText(ScreenLine[] lines) => Lines = lines;

    /// <summary>Gets the lines from the top to the bottom.</summary>
    internal ScreenLine[] Lines { get; }

    /// <summary>Finds the characters in a picture whose size the page knows. All of them are in the columns of the same grid, but a line can begin at each row of pixels.</summary>
    internal static ScreenText Read(ReadOnlySpan<uint> pixels, int width, int height)
    {
        int scale = Math.Clamp(width / 800, 1, 8), size = BitmapFont8x8.GlyphWidth * scale;
        if (pixels.Length != width * height) return new ScreenText([]);
        var found = new List<(int Count, ScreenLine Line)>();
        for (int y = 0; y + size <= height; y++)
        {
            var text = new char[width / size];
            var colors = new uint[text.Length];
            int count = 0;
            for (int column = 0; column < text.Length; column++)
            {
                text[column] = ReadGlyph(pixels, width, column * size, y, scale, out colors[column]);
                if (char.IsAsciiLetterOrDigit(text[column])) count++;
            }
            if (count > 0) found.Add((count, new ScreenLine(new string(text).TrimEnd(), colors, y)));
        }

        // A border, and a line that is a little lower or higher, can look like some underscores and commas. A real line has the most letters and digits.
        var lines = new List<ScreenLine>();
        foreach ((_, ScreenLine line) in found.OrderByDescending(static item => item.Count))
        {
            if (lines.TrueForAll(other => Math.Abs(other.Y - line.Y) >= size)) lines.Add(line);
        }
        return new ScreenText([.. lines.OrderBy(static line => line.Y)]);
    }

    /// <summary>Gets whether a line has a text.</summary>
    internal bool Has(string text) => Lines.Any(line => line.Text.Contains(text, StringComparison.Ordinal));

    /// <summary>Gets the color of a text, which has only one. The lowest line with it counts, because the buttons are at the bottom.</summary>
    internal uint GetColor(string text)
    {
        ScreenLine line = Find(text);
        int start = line.Text.IndexOf(text, StringComparison.Ordinal);
        return Enumerable.Range(start, text.Length).Where(column => line.Text[column] != ' ').Select(column => line.Colors[column]).Distinct().Single();
    }

    /// <summary>Gets the middle of the lowest text in pixels.</summary>
    internal (double X, double Y) GetPlace(string text, int width)
    {
        int scale = Math.Clamp(width / 800, 1, 8);
        ScreenLine line = Find(text);
        return ((line.Text.IndexOf(text, StringComparison.Ordinal) + text.Length / 2.0) * BitmapFont8x8.GlyphWidth * scale, line.Y + BitmapFont8x8.GlyphHeight * scale / 2.0);
    }

    public override string ToString() => string.Join('\n', Lines.Select(static line => line.Text));

    private ScreenLine Find(string text) => Lines.LastOrDefault(line => line.Text.Contains(text, StringComparison.Ordinal)) ?? throw new AssertFailedException($"'{text}' is not in\n{this}");

    private static char ReadGlyph(ReadOnlySpan<uint> pixels, int width, int x, int y, int scale, out uint color)
    {
        // No character has a dot in its upper right corner.
        uint background = pixels[y * width + x + 8 * scale - 1] & 0xFFFFFF;
        color = background;
        ulong glyph = 0;
        for (int row = 0; row < 8; row++)
        {
            for (int column = 0; column < 8; column++)
            {
                uint pixel = pixels[(y + row * scale) * width + x + column * scale] & 0xFFFFFF;
                bool isSet = pixel != background;
                glyph = glyph << 1 | (isSet ? 1u : 0u);
                if (!isSet) continue;
                if (color != background && color != pixel) return ' ';
                color = pixel;
            }
        }
        return s_glyphs.GetValueOrDefault(glyph, ' ');
    }

    private static Dictionary<ulong, char> CreateGlyphs()
    {
        var glyphs = new Dictionary<ulong, char>();
        for (char character = BitmapFont8x8.FirstChar; character <= BitmapFont8x8.LastChar; character++)
        {
            ulong glyph = 0;
            foreach (byte row in BitmapFont8x8.GetGlyph(character)) glyph = glyph << 8 | row;
            glyphs.TryAdd(glyph, character);
        }
        return glyphs;
    }
}

/// <summary>A line of a picture.</summary>
/// <param name="Text">Its text.</param>
/// <param name="Colors">The color of each character, as <c>0xRRGGBB</c>.</param>
/// <param name="Y">The first row of its pixels.</param>
internal sealed record ScreenLine(string Text, uint[] Colors, int Y);
