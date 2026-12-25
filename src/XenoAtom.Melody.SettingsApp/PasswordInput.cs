// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>
/// The password that a person types, twice. It is not a part of the <see cref="PageState"/>, so no picture can have anything of it. The garbage collector does not move the texts, so there is no copy of them, and
/// <see cref="Clear"/> overwrites them.
/// </summary>
internal sealed class PasswordInput
{
    /// <summary>How often a person types it. Nobody sees a mistake otherwise.</summary>
    internal const int Fields = 2;

    // Two for each character, and one more: a text that is too long has to look like one.
    private const int MaxLength = 2 * SettingsChecker.MaxSecretLength + 1;

    private readonly char[][] _texts = [.. Enumerable.Range(0, Fields).Select(static _ => GC.AllocateArray<char>(MaxLength, pinned: true))];
    private readonly int[] _lengths = new int[Fields];

    /// <summary>Gets whether somebody has typed something.</summary>
    internal bool HasText => _lengths.AsSpan().ContainsAnyExcept(0);

    /// <summary>Adds what a key types.</summary>
    internal void Add(int field, ReadOnlySpan<char> text)
    {
        int count = Math.Min(text.Length, MaxLength - _lengths[field]);
        text[..count].CopyTo(_texts[field].AsSpan(_lengths[field]));
        _lengths[field] += count;
    }

    /// <summary>Removes the last character.</summary>
    internal void RemoveLast(int field)
    {
        ReadOnlySpan<char> text = GetText(field);
        if (text.IsEmpty) return;
        int count = text.Length > 1 && char.IsSurrogatePair(text[^2], text[^1]) ? 2 : 1;
        _lengths[field] -= count;
        _texts[field].AsSpan(_lengths[field], count).Clear();
    }

    /// <summary>Finds out what is wrong with the password.</summary>
    /// <returns>It in a sentence that tells nothing of the text, or <see langword="null"/>.</returns>
    internal string? FindProblem(SettingNode type) =>
        !HasText ? "There is no password yet. Type it twice."
        : !CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(GetText(0)), MemoryMarshal.AsBytes(GetText(1))) ? "The two texts are not the same. Type the password again, twice."
        : SettingsChecker.FindSecretProblem(type, GetText(0));

    /// <summary>Gets the text for the request, and forgets it here.</summary>
    internal string Take()
    {
        string text = new(GetText(0));
        Clear();
        return text;
    }

    /// <summary>Forgets what somebody has typed.</summary>
    internal void Clear()
    {
        foreach (char[] text in _texts) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(text.AsSpan()));
        Array.Clear(_lengths);
    }

    private ReadOnlySpan<char> GetText(int field) => _texts[field].AsSpan(0, _lengths[field]);
}
