// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>A key with its names.</summary>
/// <param name="Name">The one of <see cref="KeyNames"/>.</param>
/// <param name="QemuName">The one of QEMU, a <c>QKeyCode</c>.</param>
internal sealed record ScreenKey(string Name, string QemuName)
{
    private static readonly Dictionary<string, ScreenKey> s_keys = CreateKeys();

    /// <summary>Finds keys.</summary>
    /// <param name="names">The names, in upper or lower case. One text can also have several with a plus between them.</param>
    /// <returns>The keys in their order.</returns>
    /// <exception cref="MelodyDeviceException">There is no such key.</exception>
    internal static ScreenKey[] Parse(IEnumerable<string> names)
    {
        const string NextStep = "Use names such as Ctrl, Alt, Shift, Meta, Enter, Escape, Tab, Space, Backspace, Up, PageDown, F4, A or 1, with a plus between them, such as Ctrl+Shift+T.";
        string[] all = [.. names.SelectMany(static name => name.Split('+', StringSplitOptions.TrimEntries))];
        if (all.Length == 0) throw new MelodyDeviceException("There is no key.", NextStep);
        return [.. all.Select(static name => s_keys.TryGetValue(name, out ScreenKey? key) ? key : throw new MelodyDeviceException($"There is no key '{name}'.", NextStep))];
    }

    private static Dictionary<string, ScreenKey> CreateKeys()
    {
        var keys = new Dictionary<string, ScreenKey>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) Add(c.ToString(), char.ToLowerInvariant(c).ToString());
        for (char c = '0'; c <= '9'; c++)
        {
            Add(c.ToString(), c.ToString());
            Add($"Keypad{c}", $"kp_{c}");
        }
        for (int i = 1; i <= 24; i++) Add($"F{i}", $"f{i}");
        foreach ((string name, string qemuName) in (ReadOnlySpan<(string, string)>)
        [
            (KeyNames.Escape, "esc"), (KeyNames.Enter, "ret"), (KeyNames.Tab, "tab"), (KeyNames.Space, "spc"), (KeyNames.Backspace, "backspace"), (KeyNames.Delete, "delete"), (KeyNames.Insert, "insert"),
            (KeyNames.Home, "home"), (KeyNames.End, "end"), (KeyNames.PageUp, "pgup"), (KeyNames.PageDown, "pgdn"), (KeyNames.Left, "left"), (KeyNames.Right, "right"), (KeyNames.Up, "up"), (KeyNames.Down, "down"),
            (KeyNames.LeftShift, "shift"), (KeyNames.RightShift, "shift_r"), (KeyNames.LeftCtrl, "ctrl"), (KeyNames.RightCtrl, "ctrl_r"), (KeyNames.LeftAlt, "alt"), (KeyNames.RightAlt, "alt_r"),
            (KeyNames.LeftMeta, "meta_l"), (KeyNames.RightMeta, "meta_r"), (KeyNames.CapsLock, "caps_lock"), (KeyNames.NumLock, "num_lock"), (KeyNames.ScrollLock, "scroll_lock"),
            (KeyNames.PrintScreen, "sysrq"), (KeyNames.Pause, "pause"), (KeyNames.Menu, "compose"), (KeyNames.Minus, "minus"), (KeyNames.Equal, "equal"),
            (KeyNames.LeftBracket, "bracket_left"), (KeyNames.RightBracket, "bracket_right"), (KeyNames.Backslash, "backslash"), (KeyNames.Semicolon, "semicolon"), (KeyNames.Quote, "apostrophe"),
            (KeyNames.Backquote, "grave_accent"), (KeyNames.Comma, "comma"), (KeyNames.Period, "dot"), (KeyNames.Slash, "slash"), (KeyNames.IntlBackslash, "less"),
            (KeyNames.KeypadEnter, "kp_enter"), (KeyNames.KeypadPlus, "kp_add"), (KeyNames.KeypadMinus, "kp_subtract"), (KeyNames.KeypadMultiply, "kp_multiply"), (KeyNames.KeypadDivide, "kp_divide"), (KeyNames.KeypadPeriod, "kp_decimal"),
        ])
        {
            Add(name, qemuName);
        }

        // Without a side, it is the left one, as everywhere in Melody.
        foreach (string name in (string[])["Shift", "Ctrl", "Alt", "Meta"]) keys[name] = keys[$"Left{name}"];

        // Whoever knows QEMU uses its names.
        foreach (ScreenKey key in keys.Values.ToArray()) keys.TryAdd(key.QemuName, key);
        return keys;

        void Add(string name, string qemuName) => keys.Add(name, new ScreenKey(name, qemuName));
    }
}
