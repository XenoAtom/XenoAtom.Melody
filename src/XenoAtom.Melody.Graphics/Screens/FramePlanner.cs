// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>How a picture comes to the screen.</summary>
public enum FrameWay
{
    /// <summary>Not at all.</summary>
    None = 0,

    /// <summary>The screen reads the memory of the app. It costs nothing.</summary>
    Direct = 1,

    /// <summary>The GPU of the display draws the image into a buffer of the screen.</summary>
    Drawn = 2,

    /// <summary>The CPU copies the image into a buffer of the screen.</summary>
    Copied = 3,
}

/// <summary>What <see cref="FramePlanner"/> has chosen.</summary>
/// <param name="Way">The way.</param>
/// <param name="Reason">Why it is not a better one, for the log and for the app.</param>
public readonly record struct FramePlan(FrameWay Way, string Reason)
{
    /// <summary>Gets both, for people.</summary>
    /// <returns>Such as <c>Copied. The image is in shared memory.</c></returns>
    public override string ToString() => $"{Way}. {Reason}";
}

/// <summary>What <see cref="FramePlanner"/> has to know of a screen.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Formats">The formats and layouts that it can read itself. It is empty when the card cannot test a picture before it shows it.</param>
public sealed record PlannedScreen(int Width, int Height, DrmFormatModifierSet Formats)
{
    /// <summary>Gets why only <see cref="FrameWay.Copied"/> is allowed, or <see langword="null"/>. For example, the pointer has to be in the picture when the card has no cursor.</summary>
    public string? OnlyCopies { get; init; }
}

/// <summary>What <see cref="FramePlanner"/> has to know of an image.</summary>
/// <param name="Memory">Where its pixels are.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Format">The format.</param>
/// <param name="Modifier">The layout.</param>
public readonly record struct PlannedImage(ImageMemory Memory, int Width, int Height, DrmPixelFormat Format, ulong Modifier)
{
    /// <summary>Gets whether the card has taken the image, and a commit that only tests it has succeeded.</summary>
    public bool IsOnCard { get; init; }

    /// <summary>Gets whether the GPU of the display can read the image.</summary>
    public bool IsOnGpu { get; init; }
}

/// <summary>Chooses the first way that is possible for a picture. It asks nobody: what the card and the GPU say about an image comes with it.</summary>
public static class FramePlanner
{
    /// <summary>Chooses the way.</summary>
    /// <param name="screen">The screen.</param>
    /// <param name="image">The image of the surface in front, or <see langword="null"/> for an empty screen.</param>
    /// <returns>The way, with the reason. An app whose image has no way gets the reason as the error of its call.</returns>
    public static FramePlan Choose(PlannedScreen screen, PlannedImage? image)
    {
        ArgumentNullException.ThrowIfNull(screen);
        if (image is not { } shown) return new FramePlan(FrameWay.Copied, "No app shows something.");
        if (shown.Memory == ImageMemory.SharedMemory) return new FramePlan(FrameWay.Copied, "The image is in shared memory.");
        if (screen.OnlyCopies is { } why) return new FramePlan(FrameWay.None, $"The display only copies images in shared memory. {why}");

        string reason = WhyNotDirect(screen, shown);
        if (reason.Length == 0) return new FramePlan(FrameWay.Direct, "The screen can read the image itself.");
        return shown.IsOnGpu ? new FramePlan(FrameWay.Drawn, reason) : new FramePlan(FrameWay.None, $"{reason} And the display has no GPU that can draw it.");
    }

    private static string WhyNotDirect(PlannedScreen screen, PlannedImage image)
    {
        if (image.Width != screen.Width || image.Height != screen.Height) return $"The image has {image.Width} x {image.Height} pixels, and the screen {screen.Width} x {screen.Height}.";
        if (!screen.Formats.Contains(DrmPixelFormatInfo.GetOpaque(image.Format), image.Modifier))
            return $"The screen cannot read the format {DrmPixelFormatInfo.ToFourCcString(DrmPixelFormatInfo.GetOpaque(image.Format))} with the layout {image.Modifier:x}.";
        return image.IsOnCard ? "" : "The card has refused the image.";
    }
}
