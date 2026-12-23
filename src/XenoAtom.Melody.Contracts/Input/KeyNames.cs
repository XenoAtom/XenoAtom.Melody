// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Contracts;

/// <summary>
/// The names of the keys in <see cref="KeyEvent.Key"/> and <see cref="IInput.PressKeysAsync"/>. A name is the place of a key on a US keyboard: the letters <c>A</c> to <c>Z</c>, the digits
/// <c>0</c> to <c>9</c>, <c>F1</c> to <c>F24</c>, and those of this class. What a key types is in <see cref="KeyEvent.Text"/>.
/// </summary>
public static class KeyNames
{
    /// <summary>Ends something.</summary>
    public const string Escape = "Escape";

    /// <summary>Ends a line. The one of the keypad is <see cref="KeypadEnter"/>.</summary>
    public const string Enter = "Enter";

    /// <summary>The tabulator.</summary>
    public const string Tab = "Tab";

    /// <summary>The space bar.</summary>
    public const string Space = "Space";

    /// <summary>Deletes the character before.</summary>
    public const string Backspace = "Backspace";

    /// <summary>Deletes the character after.</summary>
    public const string Delete = "Delete";

    /// <summary>Changes between inserting and overwriting.</summary>
    public const string Insert = "Insert";

    /// <summary>Goes to the begin.</summary>
    public const string Home = "Home";

    /// <summary>Goes to the end.</summary>
    public const string End = "End";

    /// <summary>One page up.</summary>
    public const string PageUp = "PageUp";

    /// <summary>One page down.</summary>
    public const string PageDown = "PageDown";

    /// <summary>The arrow to the left.</summary>
    public const string Left = "Left";

    /// <summary>The arrow to the right.</summary>
    public const string Right = "Right";

    /// <summary>The arrow up.</summary>
    public const string Up = "Up";

    /// <summary>The arrow down.</summary>
    public const string Down = "Down";

    /// <summary>The left shift key.</summary>
    public const string LeftShift = "LeftShift";

    /// <summary>The right shift key.</summary>
    public const string RightShift = "RightShift";

    /// <summary>The left control key.</summary>
    public const string LeftCtrl = "LeftCtrl";

    /// <summary>The right control key.</summary>
    public const string RightCtrl = "RightCtrl";

    /// <summary>The left alt key.</summary>
    public const string LeftAlt = "LeftAlt";

    /// <summary>The right alt key.</summary>
    public const string RightAlt = "RightAlt";

    /// <summary>The left key with a logo.</summary>
    public const string LeftMeta = "LeftMeta";

    /// <summary>The right key with a logo.</summary>
    public const string RightMeta = "RightMeta";

    /// <summary>Changes between small and capital letters.</summary>
    public const string CapsLock = "CapsLock";

    /// <summary>Changes the keypad between digits and arrows.</summary>
    public const string NumLock = "NumLock";

    /// <summary>The scroll lock key.</summary>
    public const string ScrollLock = "ScrollLock";

    /// <summary>The print screen key.</summary>
    public const string PrintScreen = "PrintScreen";

    /// <summary>The pause key.</summary>
    public const string Pause = "Pause";

    /// <summary>The menu key.</summary>
    public const string Menu = "Menu";

    /// <summary>The key with <c>-</c>.</summary>
    public const string Minus = "Minus";

    /// <summary>The key with <c>=</c>.</summary>
    public const string Equal = "Equal";

    /// <summary>The key with <c>[</c>.</summary>
    public const string LeftBracket = "LeftBracket";

    /// <summary>The key with <c>]</c>.</summary>
    public const string RightBracket = "RightBracket";

    /// <summary>The key with <c>\</c>.</summary>
    public const string Backslash = "Backslash";

    /// <summary>The key with <c>;</c>.</summary>
    public const string Semicolon = "Semicolon";

    /// <summary>The key with <c>'</c>.</summary>
    public const string Quote = "Quote";

    /// <summary>The key with <c>`</c>.</summary>
    public const string Backquote = "Backquote";

    /// <summary>The key with <c>,</c>.</summary>
    public const string Comma = "Comma";

    /// <summary>The key with <c>.</c>.</summary>
    public const string Period = "Period";

    /// <summary>The key with <c>/</c>.</summary>
    public const string Slash = "Slash";

    /// <summary>The key between the left shift key and <c>Z</c> of European keyboards.</summary>
    public const string IntlBackslash = "IntlBackslash";

    /// <summary>The enter key of the keypad. The others are <c>Keypad0</c> to <c>Keypad9</c>.</summary>
    public const string KeypadEnter = "KeypadEnter";

    /// <summary>The key of the keypad with <c>+</c>.</summary>
    public const string KeypadPlus = "KeypadPlus";

    /// <summary>The key of the keypad with <c>-</c>.</summary>
    public const string KeypadMinus = "KeypadMinus";

    /// <summary>The key of the keypad with <c>*</c>.</summary>
    public const string KeypadMultiply = "KeypadMultiply";

    /// <summary>The key of the keypad with <c>/</c>.</summary>
    public const string KeypadDivide = "KeypadDivide";

    /// <summary>The key of the keypad with <c>.</c>.</summary>
    public const string KeypadPeriod = "KeypadPeriod";
}
