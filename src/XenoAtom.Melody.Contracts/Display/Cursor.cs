// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Contracts;

/// <summary>What the cursor of a surface tells the user. The display draws it, so it looks the same in all apps and has a good size on every screen.</summary>
public enum CursorShape
{
    /// <summary>An arrow, which is the cursor of a new surface.</summary>
    Arrow = 0,

    /// <summary>A line between two letters: a text that can be selected or changed.</summary>
    Text = 1,

    /// <summary>A hand with a finger that points: something that a click opens or starts.</summary>
    Hand = 2,

    /// <summary>A thin cross: a place or an area can be chosen exactly.</summary>
    Cross = 3,

    /// <summary>An hourglass: the app works, and does not take a click now.</summary>
    Wait = 4,

    /// <summary>A circle with a line through it: nothing happens here.</summary>
    NotAllowed = 5,

    /// <summary>Four arrows: something can be moved.</summary>
    Move = 6,

    /// <summary>An arrow to the left and one to the right: an edge can be moved to these sides.</summary>
    ResizeLeftRight = 7,

    /// <summary>An arrow up and one down: an edge can be moved up and down.</summary>
    ResizeUpDown = 8,

    /// <summary>An arrow to the top left and one to the bottom right: one of these two corners can be moved.</summary>
    ResizeUpLeftDownRight = 9,

    /// <summary>An arrow to the top right and one to the bottom left: one of these two corners can be moved.</summary>
    ResizeUpRightDownLeft = 10,

    /// <summary>No cursor, for example over a film. The app still gets the position of the pointer.</summary>
    Hidden = 11,
}

/// <summary>A cursor that an app draws itself.</summary>
/// <param name="Width">The width in pixels of the screen, from 1 to <see cref="MaxSize"/>.</param>
/// <param name="Height">The height in pixels of the screen, from 1 to <see cref="MaxSize"/>.</param>
/// <param name="HotspotX">The column of the pixel that points at something, from the left. It has to be inside of the picture. The display puts this pixel at the position of <see cref="SurfaceEvent.Pointer"/>.</param>
/// <param name="HotspotY">The row of this pixel, from the top.</param>
/// <param name="Pixels">
/// The lines from top to bottom, without a gap: blue, green, red and alpha, one byte each. The colors are <b>not</b> multiplied with alpha, so every value is a good one. The display multiplies them, as
/// the card wants them.
/// </param>
public sealed record CursorImage(int Width, int Height, int HotspotX, int HotspotY, ReadOnlyMemory<byte> Pixels)
{
    /// <summary>The largest width and height, which every card can show.</summary>
    public const int MaxSize = 64;

    /// <summary>Finds what the display does not accept.</summary>
    /// <returns>The reason, for people, or <see langword="null"/> if the cursor is good.</returns>
    public string? FindFault()
    {
        if (Width is < 1 or > MaxSize || Height is < 1 or > MaxSize) return $"A cursor has 1 to {MaxSize} pixels in each direction, and not {Width} x {Height}.";
        if (HotspotX < 0 || HotspotX >= Width || HotspotY < 0 || HotspotY >= Height) return $"The hotspot {HotspotX}, {HotspotY} is outside of the cursor, which has {Width} x {Height} pixels.";
        int size = Width * Height * 4;
        return Pixels.Length == size ? null : $"A cursor with {Width} x {Height} pixels has {size} bytes, and not {Pixels.Length}.";
    }
}
