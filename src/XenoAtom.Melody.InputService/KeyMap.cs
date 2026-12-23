// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.InputService;

/// <summary>The names of the keys, and what they type on a US keyboard.</summary>
internal static class KeyMap
{
    private static readonly string?[] s_names = CreateNames();

    /// <summary>What a key types without and with shift. The letters only have the small one.</summary>
    private static readonly string?[] s_texts = CreateTexts();

    /// <summary>One text for each character, so that a key needs no new one.</summary>
    private static readonly string[] s_characters = [.. Enumerable.Range(0, 128).Select(static c => ((char)c).ToString())];

    private static readonly Dictionary<string, int> s_codes = CreateCodes();

    private static readonly Dictionary<char, (int Code, bool IsShifted)> s_strokes = CreateStrokes();

    /// <summary>Gets one of <see cref="KeyNames"/>, or an empty text for a key without a name.</summary>
    internal static string GetName(int code) => (uint)code < (uint)s_names.Length ? s_names[code] ?? string.Empty : string.Empty;

    /// <summary>Gets what a key types, or <see langword="null"/>.</summary>
    internal static string? GetText(int code, KeyModifiers modifiers)
    {
        if ((modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return null;
        if ((uint)code >= (uint)s_texts.Length || s_texts[code] is not { } texts) return null;

        bool isShifted = (modifiers & KeyModifiers.Shift) != 0;
        if (IsLetter(texts)) return s_characters[isShifted ^ ((modifiers & KeyModifiers.CapsLock) != 0) ? char.ToUpperInvariant(texts[0]) : texts[0]];

        // Without the lock, these keys are arrows and the like.
        if (IsKeypadDigit(code) && (modifiers & KeyModifiers.NumLock) == 0) return null;
        return s_characters[texts[isShifted && texts.Length > 1 ? 1 : 0]];
    }

    /// <summary>Finds a key by its name. <c>Ctrl</c>, <c>Shift</c>, <c>Alt</c> and <c>Meta</c> are the left ones.</summary>
    internal static bool TryFindKey(string name, out int code) => s_codes.TryGetValue(name, out code);

    /// <summary>Finds the key that types a character, and whether it needs shift.</summary>
    internal static bool TryFindStroke(char character, KeyModifiers locks, out int code, out bool isShifted)
    {
        bool isKnown = s_strokes.TryGetValue(character, out (int Code, bool IsShifted) stroke);
        code = stroke.Code;
        isShifted = stroke.IsShifted ^ (char.IsAsciiLetter(character) && (locks & KeyModifiers.CapsLock) != 0);
        return isKnown;
    }

    private static bool IsLetter(string texts) => char.IsAsciiLetterLower(texts[0]);

    private static bool IsKeypadDigit(int code) => code is (>= 71 and <= 83) and not (74 or 78);

    private static string?[] CreateNames()
    {
        var names = new string?[256];
        Set(1, KeyNames.Escape, "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", KeyNames.Minus, KeyNames.Equal, KeyNames.Backspace, KeyNames.Tab);
        Set(16, "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P", KeyNames.LeftBracket, KeyNames.RightBracket, KeyNames.Enter, KeyNames.LeftCtrl);
        Set(30, "A", "S", "D", "F", "G", "H", "J", "K", "L", KeyNames.Semicolon, KeyNames.Quote, KeyNames.Backquote, KeyNames.LeftShift, KeyNames.Backslash);
        Set(44, "Z", "X", "C", "V", "B", "N", "M", KeyNames.Comma, KeyNames.Period, KeyNames.Slash, KeyNames.RightShift, KeyNames.KeypadMultiply, KeyNames.LeftAlt, KeyNames.Space, KeyNames.CapsLock);
        Set(59, "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", KeyNames.NumLock, KeyNames.ScrollLock);
        Set(71, "Keypad7", "Keypad8", "Keypad9", KeyNames.KeypadMinus, "Keypad4", "Keypad5", "Keypad6", KeyNames.KeypadPlus, "Keypad1", "Keypad2", "Keypad3", "Keypad0", KeyNames.KeypadPeriod);
        Set(86, KeyNames.IntlBackslash, "F11", "F12");
        Set(96, KeyNames.KeypadEnter, KeyNames.RightCtrl, KeyNames.KeypadDivide, KeyNames.PrintScreen, KeyNames.RightAlt);
        Set(102, KeyNames.Home, KeyNames.Up, KeyNames.PageUp, KeyNames.Left, KeyNames.Right, KeyNames.End, KeyNames.Down, KeyNames.PageDown, KeyNames.Insert, KeyNames.Delete);
        Set(119, KeyNames.Pause);
        Set(125, KeyNames.LeftMeta, KeyNames.RightMeta, KeyNames.Menu);
        Set(183, "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24");
        return names;

        void Set(int first, params ReadOnlySpan<string> values) => values.CopyTo(names.AsSpan(first)!);
    }

    private static string?[] CreateTexts()
    {
        var texts = new string?[128];
        Set(2, "1!", "2@", "3#", "4$", "5%", "6^", "7&", "8*", "9(", "0)", "-_", "=+");
        Set(15, "\t", "q", "w", "e", "r", "t", "y", "u", "i", "o", "p", "[{", "]}", "\n");
        Set(30, "a", "s", "d", "f", "g", "h", "j", "k", "l", ";:", "'\"", "`~");
        Set(43, "\\|", "z", "x", "c", "v", "b", "n", "m", ",<", ".>", "/?");
        Set(55, "*");
        Set(57, " ");
        Set(71, "7", "8", "9", "-", "4", "5", "6", "+", "1", "2", "3", "0", ".");
        Set(86, "<>");
        Set(96, "\n");
        Set(98, "/");
        return texts;

        void Set(int first, params ReadOnlySpan<string> values) => values.CopyTo(texts.AsSpan(first)!);
    }

    private static Dictionary<string, int> CreateCodes()
    {
        var codes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Ctrl"] = Codes.KeyLeftCtrl, ["Shift"] = Codes.KeyLeftShift, ["Alt"] = Codes.KeyLeftAlt, ["Meta"] = Codes.KeyLeftMeta };
        for (int code = 0; code < s_names.Length; code++)
        {
            if (s_names[code] is { } name) codes.Add(name, code);
        }

        return codes;
    }

    private static Dictionary<char, (int Code, bool IsShifted)> CreateStrokes()
    {
        // The keypad comes later, so the main part of the keyboard is used.
        var strokes = new Dictionary<char, (int, bool)>();
        for (int code = 0; code < s_texts.Length; code++)
        {
            if (GetText(code, KeyModifiers.None) is { } plain) strokes.TryAdd(plain[0], (code, false));
            if (GetText(code, KeyModifiers.Shift) is { } shifted) strokes.TryAdd(shifted[0], (code, true));
        }

        return strokes;
    }
}
