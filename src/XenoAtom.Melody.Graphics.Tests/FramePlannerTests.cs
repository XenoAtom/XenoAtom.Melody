// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Screens;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class FramePlannerTests
{
    private const ulong Tiled = 0x0200000000000001;

    private static readonly PlannedScreen s_screen = new(1280, 800, new DrmFormatModifierSet([new(DrmPixelFormat.Xrgb8888, 0), new(DrmPixelFormat.Xrgb8888, Tiled)]));
    private static readonly PlannedImage s_image = new(ImageMemory.DmaBuf, 1280, 800, DrmPixelFormat.Argb8888, Tiled) { IsOnCard = true, IsOnGpu = true };

    [TestMethod]
    public void EachRow_HasItsWayAndItsReason()
    {
        Assert.AreEqual(new FramePlan(FrameWay.Direct, "The screen can read the image itself."), FramePlanner.Choose(s_screen, s_image));

        Check(FrameWay.Copied, "No app shows something.", s_screen, null);
        Check(FrameWay.Copied, "shared memory", s_screen, s_image with { Memory = ImageMemory.SharedMemory });
        Check(FrameWay.Copied, "shared memory", s_screen with { OnlyCopies = "Because." }, s_image with { Memory = ImageMemory.SharedMemory });
        Check(FrameWay.None, "Because.", s_screen with { OnlyCopies = "Because." }, s_image);

        Check(FrameWay.Drawn, "800 × 600 pixels, and the screen 1280 × 800", s_screen, s_image with { Width = 800, Height = 600 });
        Check(FrameWay.Drawn, "format XB24 with the layout 200000000000001", s_screen, s_image with { Format = DrmPixelFormat.Abgr8888 });
        Check(FrameWay.Drawn, "layout 200000000000002", s_screen, s_image with { Modifier = Tiled + 1 });
        Check(FrameWay.Drawn, "layout 200000000000001", s_screen with { Formats = DrmFormatModifierSet.Empty }, s_image);
        Check(FrameWay.Drawn, "refused", s_screen, s_image with { IsOnCard = false });

        // Without a GPU, only the first way is left.
        Check(FrameWay.Direct, "itself", s_screen, s_image with { IsOnGpu = false });
        Check(FrameWay.None, "refused the image. And the display has no GPU", s_screen, s_image with { IsOnCard = false, IsOnGpu = false });
    }

    private static void Check(FrameWay way, string reason, PlannedScreen screen, PlannedImage? image)
    {
        FramePlan plan = FramePlanner.Choose(screen, image);
        Assert.AreEqual(way, plan.Way, plan.Reason);
        Assert.Contains(reason, plan.Reason);
    }
}
