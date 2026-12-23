// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Numerics;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>Draws the cursors of the system: white with a black border, so that they are visible on every picture.</summary>
/// <remarks>
/// A shape is a function that gives how far a point is from its edge: negative inside, positive outside, in pixels of the normal size. So it can be drawn in every size with smooth edges. Two parts are
/// one shape when the smaller of both distances counts.
/// </remarks>
internal static class CursorShapes
{
    private const float Border = 1;

    private static readonly Vector2[] s_arrow = [new(0, 0), new(0, 17), new(3.9f, 13.4f), new(6.3f, 19), new(9.3f, 17.7f), new(6.9f, 12.2f), new(12.7f, 12), new(0.7f, 0)];
    private static readonly Vector2[] s_glass = [new(2, 2), new(13, 2), new(13, 6), new(9.5f, 10.5f), new(13, 15), new(13, 19), new(2, 19), new(2, 15), new(5.5f, 10.5f), new(2, 6)];
    private static readonly Vector2[] s_upperSand = [new(4.5f, 7), new(10.5f, 7), new(7.5f, 10.4f)];
    private static readonly Vector2[] s_lowerSand = [new(7.5f, 12.5f), new(11, 17), new(4, 17)];
    private static readonly Vector2[] s_palm = [new(4, 11), new(19, 11), new(19, 17), new(17, 22), new(7, 22), new(4, 17.5f)];
    private static readonly Vector2[] s_head = [new(0, 0), new(6, -6), new(6, 6)];

    /// <summary>Draws a shape.</summary>
    /// <param name="shape">The shape, which is not <see cref="CursorShape.Hidden"/>.</param>
    /// <param name="scale">How much larger than normal it is.</param>
    /// <returns>The picture.</returns>
    internal static PointerPicture Draw(CursorShape shape, float scale)
    {
        // The hotspot is in the middle of a pixel, except the one of the arrow.
        (Vector2 size, Vector2 hotspot) = shape switch
        {
            CursorShape.Arrow => (new Vector2(13, 19), Vector2.Zero),
            CursorShape.Text => (new Vector2(9, 19), new Vector2(4.5f, 9.5f)),
            CursorShape.Hand => (new Vector2(19, 22), new Vector2(7.5f, 0.5f)),
            CursorShape.Wait => (new Vector2(15, 21), new Vector2(7.5f, 10.5f)),
            CursorShape.Cross or CursorShape.NotAllowed => (new Vector2(21), new Vector2(10.5f)),
            CursorShape.Move => (new Vector2(23), new Vector2(11.5f)),
            CursorShape.ResizeLeftRight => (new Vector2(23, 13), new Vector2(11.5f, 6.5f)),
            CursorShape.ResizeUpDown => (new Vector2(13, 23), new Vector2(6.5f, 11.5f)),
            CursorShape.ResizeUpLeftDownRight or CursorShape.ResizeUpRightDownLeft => (new Vector2(17), new Vector2(8.5f)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "This shape has no picture."),
        };

        (int width, int height) = ((int)MathF.Ceiling(size.X * scale), (int)MathF.Ceiling(size.Y * scale));
        var pixels = new uint[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            Vector2 point = new Vector2(i % width + 0.5f, i / width + 0.5f) / scale;
            float distance = GetDistance(shape, point);
            uint alpha = GetCoverage(distance), white = Math.Min(alpha, GetCoverage(distance + Border));

            // What is black inside of the shape.
            if (shape == CursorShape.Wait) white = Math.Min(white, 255 - GetCoverage(Math.Min(GetDistanceToPolygon(point, s_upperSand), GetDistanceToPolygon(point, s_lowerSand))));
            pixels[i] = alpha << 24 | white * 0x010101;
        }
        return new PointerPicture(width, (int)(hotspot.X * scale), (int)(hotspot.Y * scale), pixels);

        // How much of the pixel is inside, from 0 to 255.
        uint GetCoverage(float distance) => (uint)MathF.Round(Math.Clamp(0.5f - distance * scale, 0, 1) * 255);
    }

    private static float GetDistance(CursorShape shape, Vector2 point) => shape switch
    {
        CursorShape.Arrow => GetDistanceToPolygon(point, s_arrow),
        CursorShape.Text => Min(GetDistanceToBox(point, 3, 0, 6, 19), GetDistanceToBox(point, 0, 0, 9, 3), GetDistanceToBox(point, 0, 16, 9, 19)),
        CursorShape.Hand => Min(
            GetDistanceToLine(point, new Vector2(7.5f, 2.5f), new Vector2(7.5f, 14), 2.5f),
            GetDistanceToLine(point, new Vector2(11, 8.5f), new Vector2(11, 14), 2),
            Min(GetDistanceToLine(point, new Vector2(14, 9), new Vector2(14, 14), 2), GetDistanceToLine(point, new Vector2(17, 10), new Vector2(17, 14), 2),
                Math.Min(GetDistanceToPolygon(point, s_palm), GetDistanceToLine(point, new Vector2(2.4f, 12.4f), new Vector2(6, 17), 2.4f)))),
        CursorShape.Cross => Math.Min(GetDistanceToBox(point, 9, 0, 12, 21), GetDistanceToBox(point, 0, 9, 21, 12)),
        CursorShape.Wait => Min(GetDistanceToPolygon(point, s_glass), GetDistanceToBox(point, 0, 0, 15, 4), GetDistanceToBox(point, 0, 17, 15, 21)),
        CursorShape.NotAllowed => Math.Min(MathF.Abs(Vector2.Distance(point, new Vector2(10.5f)) - 8.5f) - 2, GetDistanceToLine(point, new Vector2(5, 5), new Vector2(16, 16), 2)),
        CursorShape.Move => Math.Min(GetDistanceToDoubleArrow(point - new Vector2(11.5f)), GetDistanceToDoubleArrow(Turn(point - new Vector2(11.5f)))),
        CursorShape.ResizeLeftRight => GetDistanceToDoubleArrow(point - new Vector2(11.5f, 6.5f)),
        CursorShape.ResizeUpDown => GetDistanceToDoubleArrow(Turn(point - new Vector2(6.5f, 11.5f))),
        CursorShape.ResizeUpLeftDownRight => GetDistanceToDoubleArrow(TurnHalf(point - new Vector2(8.5f)), 8.5f * MathF.Sqrt(2)),
        CursorShape.ResizeUpRightDownLeft => GetDistanceToDoubleArrow(Turn(TurnHalf(point - new Vector2(8.5f))), 8.5f * MathF.Sqrt(2)),
        _ => float.MaxValue,
    };

    private static float Min(float first, float second, float third) => Math.Min(Math.Min(first, second), third);

    /// <summary>Turns a point by 90 degrees around the middle.</summary>
    private static Vector2 Turn(Vector2 point) => new(point.Y, -point.X);

    /// <summary>Turns a point by 45 degrees around the middle.</summary>
    private static Vector2 TurnHalf(Vector2 point) => new Vector2(point.X + point.Y, point.Y - point.X) * MathF.Sqrt(0.5f);

    /// <summary>Gets the distance to an arrow with two heads, from left to right, whose middle is the point 0, 0.</summary>
    /// <param name="point">The point.</param>
    /// <param name="tip">Where the right tip is.</param>
    private static float GetDistanceToDoubleArrow(Vector2 point, float tip = 11.5f)
    {
        point = new Vector2(tip - MathF.Abs(point.X), point.Y); // Both halves are the same.
        return Math.Min(GetDistanceToPolygon(point, s_head), GetDistanceToBox(point, 3, -1.5f, 2 * tip, 1.5f));
    }

    private static float GetDistanceToBox(Vector2 point, float left, float top, float right, float bottom)
    {
        Vector2 half = new Vector2(right - left, bottom - top) / 2, distance = Vector2.Abs(point - new Vector2(left, top) - half) - half;
        return Vector2.Max(distance, Vector2.Zero).Length() + Math.Min(Math.Max(distance.X, distance.Y), 0);
    }

    /// <summary>Gets the distance to a line with round ends.</summary>
    private static float GetDistanceToLine(Vector2 point, Vector2 from, Vector2 to, float radius) => Vector2.Distance(point, GetNearest(point, from, to)) - radius;

    private static float GetDistanceToPolygon(Vector2 point, Vector2[] corners)
    {
        float distance = float.MaxValue;
        bool isInside = false;
        Vector2 from = corners[^1];
        foreach (Vector2 to in corners)
        {
            distance = Math.Min(distance, Vector2.Distance(point, GetNearest(point, from, to)));

            // A line to the right crosses the edges of the polygon an odd number of times when it begins inside.
            if (from.Y > point.Y != to.Y > point.Y && point.X < from.X + (to.X - from.X) * (point.Y - from.Y) / (to.Y - from.Y)) isInside = !isInside;
            from = to;
        }
        return isInside ? -distance : distance;
    }

    /// <summary>Gets the point of a line that is the nearest one to another point.</summary>
    private static Vector2 GetNearest(Vector2 point, Vector2 from, Vector2 to) => Vector2.Lerp(from, to, Math.Clamp(Vector2.Dot(point - from, to - from) / (to - from).LengthSquared(), 0, 1));
}
