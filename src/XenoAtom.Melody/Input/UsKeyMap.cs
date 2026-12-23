// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Input;

/// <summary>
/// Active keyboard modifier flags tracked by <see cref="EvdevReader"/>.
/// </summary>
[Flags]
public enum KeyModifiers : uint
{
    /// <summary>No modifiers active.</summary>
    None = 0,

    /// <summary>Left Shift is pressed.</summary>
    LeftShift = 1u << 0,

    /// <summary>Right Shift is pressed.</summary>
    RightShift = 1u << 1,

    /// <summary>Left Control is pressed.</summary>
    LeftCtrl = 1u << 2,

    /// <summary>Right Control is pressed.</summary>
    RightCtrl = 1u << 3,

    /// <summary>Left Alt is pressed.</summary>
    LeftAlt = 1u << 4,

    /// <summary>Right Alt is pressed.</summary>
    RightAlt = 1u << 5,

    /// <summary>Left Meta/Super is pressed.</summary>
    LeftMeta = 1u << 6,

    /// <summary>Right Meta/Super is pressed.</summary>
    RightMeta = 1u << 7,

    /// <summary>CapsLock toggle is active.</summary>
    CapsLock = 1u << 8,

    /// <summary>Either Shift key is pressed.</summary>
    Shift = LeftShift | RightShift,

    /// <summary>Either Control key is pressed.</summary>
    Ctrl = LeftCtrl | RightCtrl,

    /// <summary>Either Alt key is pressed.</summary>
    Alt = LeftAlt | RightAlt,

    /// <summary>Either Meta key is pressed.</summary>
    Meta = LeftMeta | RightMeta,
}

/// <summary>
/// Explicit US QWERTY Linux <c>evdev</c> keycode constants (<c>&lt;linux/input-event-codes.h&gt;</c>)
/// and character translation tables.
/// </summary>
public static class UsKeyMap
{
    // Linux KEY_* codes from <linux/input-event-codes.h>
    /// <summary><c>KEY_ESC</c> (1).</summary>
    public const ushort KeyEsc = 1;
    /// <summary><c>KEY_1</c> (2).</summary>
    public const ushort Key1 = 2;
    /// <summary><c>KEY_BACKSPACE</c> (14).</summary>
    public const ushort KeyBackspace = 14;
    /// <summary><c>KEY_TAB</c> (15).</summary>
    public const ushort KeyTab = 15;
    /// <summary><c>KEY_ENTER</c> (28).</summary>
    public const ushort KeyEnter = 28;
    /// <summary><c>KEY_LEFTCTRL</c> (29).</summary>
    public const ushort KeyLeftCtrl = 29;
    /// <summary><c>KEY_LEFTSHIFT</c> (42).</summary>
    public const ushort KeyLeftShift = 42;
    /// <summary><c>KEY_RIGHTSHIFT</c> (54).</summary>
    public const ushort KeyRightShift = 54;
    /// <summary><c>KEY_LEFTALT</c> (56).</summary>
    public const ushort KeyLeftAlt = 56;
    /// <summary><c>KEY_SPACE</c> (57).</summary>
    public const ushort KeySpace = 57;
    /// <summary><c>KEY_CAPSLOCK</c> (58).</summary>
    public const ushort KeyCapsLock = 58;
    /// <summary><c>KEY_KPENTER</c> (96).</summary>
    public const ushort KeyKpEnter = 96;
    /// <summary><c>KEY_RIGHTCTRL</c> (97).</summary>
    public const ushort KeyRightCtrl = 97;
    /// <summary><c>KEY_RIGHTALT</c> (100).</summary>
    public const ushort KeyRightAlt = 100;
    /// <summary><c>KEY_POWER</c> (116), also of the power button of the machine.</summary>
    public const ushort KeyPower = 116;
    /// <summary><c>KEY_LEFTMETA</c> (125).</summary>
    public const ushort KeyLeftMeta = 125;
    /// <summary><c>KEY_RIGHTMETA</c> (126).</summary>
    public const ushort KeyRightMeta = 126;

    // Pointer button codes from <linux/input-event-codes.h>
    /// <summary><c>BTN_LEFT</c> (0x110).</summary>
    public const ushort BtnLeft = 0x110;
    /// <summary><c>BTN_RIGHT</c> (0x111).</summary>
    public const ushort BtnRight = 0x111;
    /// <summary><c>BTN_MIDDLE</c> (0x112).</summary>
    public const ushort BtnMiddle = 0x112;

    /// <summary>
    /// Determines whether <paramref name="keyCode"/> represents a mouse/pointer button (<c>BTN_MOUSE..BTN_TASK</c>).
    /// </summary>
    public static bool IsPointerButton(ushort keyCode) => keyCode is >= 0x110 and <= 0x117;

    /// <summary>
    /// Translates a Linux <c>KEY_*</c> code and active <see cref="KeyModifiers"/> into a US QWERTY character.
    /// Returns <see langword="false"/> for non-character keys (modifiers, arrows, function keys) or when Ctrl/Alt/Meta is held.
    /// </summary>
    /// <param name="keyCode">Linux <c>evdev</c> keycode.</param>
    /// <param name="modifiers">Active keyboard modifiers.</param>
    /// <param name="ch">Receives the mapped character on success.</param>
    /// <returns><see langword="true"/> if mapped to a character; otherwise <see langword="false"/>.</returns>
    public static bool TryMapToChar(ushort keyCode, KeyModifiers modifiers, out char ch)
    {
        ch = '\0';
        if ((modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
        {
            return false;
        }

        bool shift = (modifiers & KeyModifiers.Shift) != 0;
        bool caps = (modifiers & KeyModifiers.CapsLock) != 0;
        bool upperAlpha = shift ^ caps;

        // Letters (affected by Shift XOR CapsLock)
        char letter = keyCode switch
        {
            16 => 'q',
            17 => 'w',
            18 => 'e',
            19 => 'r',
            20 => 't',
            21 => 'y',
            22 => 'u',
            23 => 'i',
            24 => 'o',
            25 => 'p',
            30 => 'a',
            31 => 's',
            32 => 'd',
            33 => 'f',
            34 => 'g',
            35 => 'h',
            36 => 'j',
            37 => 'k',
            38 => 'l',
            44 => 'z',
            45 => 'x',
            46 => 'c',
            47 => 'v',
            48 => 'b',
            49 => 'n',
            50 => 'm',
            _ => '\0',
        };

        if (letter != '\0')
        {
            ch = upperAlpha ? (char)(letter - 32) : letter;
            return true;
        }

        // Digits, symbols, and whitespace (affected only by Shift, not CapsLock)
        ch = keyCode switch
        {
            2 => shift ? '!' : '1',
            3 => shift ? '@' : '2',
            4 => shift ? '#' : '3',
            5 => shift ? '$' : '4',
            6 => shift ? '%' : '5',
            7 => shift ? '^' : '6',
            8 => shift ? '&' : '7',
            9 => shift ? '*' : '8',
            10 => shift ? '(' : '9',
            11 => shift ? ')' : '0',
            12 => shift ? '_' : '-',
            13 => shift ? '+' : '=',
            15 => '\t',
            26 => shift ? '{' : '[',
            27 => shift ? '}' : ']',
            28 or 96 => '\n',
            39 => shift ? ':' : ';',
            40 => shift ? '"' : '\'',
            41 => shift ? '~' : '`',
            43 => shift ? '|' : '\\',
            51 => shift ? '<' : ',',
            52 => shift ? '>' : '.',
            53 => shift ? '?' : '/',
            57 => ' ',
            _ => '\0',
        };

        return ch != '\0';
    }
}
