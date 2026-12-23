// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>The picture of the pointer: a white arrow with a black border. Its tip is the position.</summary>
internal static class PointerPicture
{
    private static readonly string[] s_lines =
    [
        "#           ",
        "##          ",
        "#.#         ",
        "#..#        ",
        "#...#       ",
        "#....#      ",
        "#.....#     ",
        "#......#    ",
        "#.......#   ",
        "#........#  ",
        "#.........# ",
        "#......#####",
        "#...#..#    ",
        "#..##..#    ",
        "#.#  #..#   ",
        "##   #..#   ",
        "#     #..#  ",
        "      #..#  ",
        "       ##   ",
    ];

    /// <summary>Draws the pointer. Nothing is written beside the arrow.</summary>
    /// <param name="pixels">The pixels: blue, green, red and alpha.</param>
    /// <param name="stride">The bytes from one line to the next.</param>
    /// <param name="x">Where its tip is, from the left.</param>
    /// <param name="y">Where its tip is, from the top.</param>
    /// <param name="width">The width of the picture in which it is drawn.</param>
    /// <param name="height">The height of this picture.</param>
    internal static void Draw(Span<byte> pixels, int stride, int x = 0, int y = 0, int width = int.MaxValue, int height = int.MaxValue)
    {
        for (int line = 0; line < s_lines.Length && y + line < height; line++)
        {
            Span<uint> row = MemoryMarshal.Cast<byte, uint>(pixels.Slice((y + line) * stride, stride));
            for (int column = 0; column < s_lines[line].Length && x + column < Math.Min(width, row.Length); column++)
            {
                if (s_lines[line][column] is var pixel && pixel != ' ') row[x + column] = pixel == '#' ? 0xFF000000 : 0xFFFFFFFF;
            }
        }
    }
}
