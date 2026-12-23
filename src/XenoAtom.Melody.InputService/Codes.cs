// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService;

/// <summary>The numbers of <c>linux/input-event-codes.h</c> that the service knows, except those that only have a name: they are in <see cref="KeyMap"/>.</summary>
internal static class Codes
{
    internal const int SynReport = 0, SynDropped = 3;

    internal const int KeyEnter = 28, KeyLeftCtrl = 29, KeyA = 30, KeyLeftShift = 42, KeyRightShift = 54, KeyLeftAlt = 56, KeyCapsLock = 58, KeyNumLock = 69, KeyKeypadDecimal = 83;
    internal const int KeyRightCtrl = 97, KeyRightAlt = 100, KeyDelete = 111, KeyPower = 116, KeyLeftMeta = 125, KeyRightMeta = 126;

    internal const int ButtonLeft = 0x110, ButtonRight = 0x111, ButtonMiddle = 0x112, ButtonSide = 0x113, ButtonExtra = 0x114, ButtonForward = 0x115, ButtonBack = 0x116;
    internal const int ToolPen = 0x140, ToolFinger = 0x145, Touch = 0x14a, Stylus = 0x14b, Stylus2 = 0x14c;

    /// <summary>Two to five fingers are on a touchpad. One finger is <see cref="ToolFinger"/>.</summary>
    internal const int ToolDoubleTap = 0x14d, ToolTripleTap = 0x14e, ToolQuadTap = 0x14f, ToolQuintTap = 0x148;

    internal const int RelX = 0, RelY = 1, RelHWheel = 6, RelWheel = 8, RelWheelHighResolution = 11, RelHWheelHighResolution = 12;

    /// <summary>What a wheel with a high resolution counts for one step.</summary>
    internal const int WheelStep = 120;

    internal const int AbsX = 0, AbsY = 1;

    /// <summary>The slot that the next values belong to, and the values of a slot. A finger keeps its slot and its number until it is lifted. The number is negative when the slot is empty.</summary>
    internal const int Slot = 0x2f, SlotX = 0x35, SlotY = 0x36, SlotTool = 0x37, SlotTouch = 0x39;

    /// <summary>What <see cref="SlotTool"/> says of a palm.</summary>
    internal const int Palm = 2;

    internal const int LightNumLock = 0, LightCapsLock = 1;

    /// <summary>The device is a screen that somebody touches, a touchpad that is a button itself, or it measures a movement of the machine.</summary>
    internal const int PropertyDirect = 1, PropertyButtonPad = 2, PropertyAccelerometer = 6;

    /// <summary>How many keys and buttons the kernel knows.</summary>
    internal const int KeyCount = 0x300;

    /// <summary>Gets whether a code of a key is one of a mouse, a pen, a touch screen or a game controller, and not one of a keyboard.</summary>
    internal static bool IsButton(int code) => code is (>= 0x100 and < 0x160) or (>= 0x220 and < 0x224) or (>= 0x2c0 and < 0x2e8);

    /// <summary>Gets whether a code of a button tells what touches the device, and is no button that somebody presses.</summary>
    internal static bool IsTool(int code) => code is >= ToolPen and <= ToolQuadTap;

    /// <summary>Reads one bit of a mask of the kernel. What is behind its end is not set.</summary>
    internal static bool Has(ReadOnlySpan<byte> mask, int bit) => bit / 8 < mask.Length && (mask[bit / 8] & (1 << (bit % 8))) != 0;
}
