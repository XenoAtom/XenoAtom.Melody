// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;

namespace XenoAtom.Melody.InputService.Tests;

[TestClass]
public sealed class KeyMapTests
{
    [TestMethod]
    public void EachCharacterOfTheKeyboard_IsTypedByItsStroke()
    {
        foreach (KeyModifiers locks in new[] { KeyModifiers.None, KeyModifiers.CapsLock, KeyModifiers.NumLock, KeyModifiers.CapsLock | KeyModifiers.NumLock })
        {
            foreach (char character in Enumerable.Range(' ', '~' - ' ' + 1).Select(static c => (char)c).Append('\n').Append('\t'))
            {
                Assert.IsTrue(KeyMap.TryFindStroke(character, locks, out int code, out bool isShifted), $"{character}");
                Assert.AreEqual(character.ToString(), KeyMap.GetText(code, locks | (isShifted ? KeyModifiers.Shift : 0)), $"{character} with {locks}");
            }
        }

        foreach (char character in "\r\b\0\u001b\u007fé€") Assert.IsFalse(KeyMap.TryFindStroke(character, KeyModifiers.None, out _, out _));
    }

    [TestMethod]
    public void Text_IsNothingWithCtrlAltOrMeta()
    {
        foreach (KeyModifiers modifier in new[] { KeyModifiers.Ctrl, KeyModifiers.Alt, KeyModifiers.Meta }) Assert.IsNull(KeyMap.GetText(Codes.KeyA, modifier | KeyModifiers.Shift));
        Assert.AreEqual("A", KeyMap.GetText(Codes.KeyA, KeyModifiers.Shift));
        Assert.AreEqual("a", KeyMap.GetText(Codes.KeyA, KeyModifiers.Shift | KeyModifiers.CapsLock));
        Assert.AreEqual("1", KeyMap.GetText(2, KeyModifiers.CapsLock), "Caps Lock is only for letters.");
        foreach (int code in new[] { 1, 14, 59, 103, Codes.KeyPower, 200, 0x110, 100_000, -1 }) Assert.IsNull(KeyMap.GetText(code, KeyModifiers.None), $"{code}");
    }

    [TestMethod]
    public void Keypad_TypesDigitsOnlyWithItsLock()
    {
        foreach ((int code, string text) in new[] { (71, "7"), (76, "5"), (82, "0"), (83, ".") })
        {
            Assert.IsNull(KeyMap.GetText(code, KeyModifiers.None));
            Assert.AreEqual(text, KeyMap.GetText(code, KeyModifiers.NumLock));
        }

        foreach ((int code, string text) in new[] { (55, "*"), (74, "-"), (78, "+"), (96, "\n"), (98, "/") }) Assert.AreEqual(text, KeyMap.GetText(code, KeyModifiers.None));
    }

    [TestMethod]
    public void EachNameOfTheContract_IsAKey()
    {
        string[] names =
        [
            .. typeof(KeyNames).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static field => (string)field.GetValue(null)!),
            .. Enumerable.Range('A', 26).Select(static c => ((char)c).ToString()), .. Enumerable.Range(0, 10).Select(static i => $"{i}"),
            .. Enumerable.Range(1, 24).Select(static i => $"F{i}"), .. Enumerable.Range(0, 10).Select(static i => $"Keypad{i}"),
        ];
        foreach (string name in names)
        {
            Assert.IsTrue(KeyMap.TryFindKey(name, out int code), name);
            Assert.AreEqual(name, KeyMap.GetName(code));
        }

        // No key has a name that the contract does not know.
        Assert.HasCount(names.Length, Enumerable.Range(0, Codes.KeyCount).Select(KeyMap.GetName).Where(static name => name.Length > 0).ToArray());
        foreach ((string name, int code) in new[] { ("Escape", 1), ("A", 30), ("F11", 87), ("Up", 103), ("RightAlt", 100), ("Menu", 127), ("F13", 183), ("Ctrl", 29), ("shift", 42) })
        {
            Assert.IsTrue(KeyMap.TryFindKey(name, out int found));
            Assert.AreEqual(code, found, name);
        }

        Assert.AreEqual("", KeyMap.GetName(Codes.KeyPower));
        Assert.AreEqual("", KeyMap.GetName(-1));
    }
}
