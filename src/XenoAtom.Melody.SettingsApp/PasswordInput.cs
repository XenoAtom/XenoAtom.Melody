// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>
/// The password that a person types, twice. It is not a part of the <see cref="PageState"/>, so no picture can have anything of it. The garbage collector does not move the texts, so there is no copy of them, and
/// <see cref="Clear"/> overwrites them.
/// </summary>
/// <remarks>
/// It is only for the settings under which the person has typed the first character. System gives a password to the account or the server of the request, so with later settings it could go to another one than the person has
/// seen.
/// </remarks>
internal sealed class PasswordInput
{
    /// <summary>What the page says when the text is for other settings.</summary>
    internal const string OtherSettings = "The settings can have changed since you began to type. Look at them, and type the password again.";

    /// <summary>How often a person types it. Nobody sees a mistake otherwise.</summary>
    internal const int Fields = 2;

    // Two for each character, and one more: a text that is too long has to look like one.
    private const int MaxLength = 2 * SettingsChecker.MaxSecretLength + 1;

    private readonly char[][] _texts = [.. Enumerable.Range(0, Fields).Select(static _ => GC.AllocateArray<char>(MaxLength, pinned: true))];
    private readonly int[] _lengths = new int[Fields];
    private bool _overflowed;
    private SettingsState? _settings; // Null without a text.

    /// <summary>Gets whether somebody has typed something.</summary>
    internal bool HasText => _overflowed || _lengths.AsSpan().ContainsAnyExcept(0);

    /// <summary>Gets whether the text is for other settings than these. Equal values from a later message are other settings too, because something else can have counted in between.</summary>
    /// <param name="settings">What <see cref="EditPage.Before"/> has now.</param>
    internal bool IsForOther(SettingsState? settings) => !ReferenceEquals(_settings, settings);

    /// <summary>Adds what a key types.</summary>
    /// <param name="settings">What the page shows, from <see cref="EditPage.Before"/>. It counts for the first character.</param>
    /// <param name="field">The number of the field.</param>
    /// <param name="text">The text of the key.</param>
    internal void Add(SettingsState settings, int field, ReadOnlySpan<char> text)
    {
        if (!HasText) _settings = settings;
        // Once characters have been lost, Backspace cannot recover what the person typed.
        if (text.Length > MaxLength - _lengths[field]) _overflowed = true;
        if (_overflowed) return;
        text.CopyTo(_texts[field].AsSpan(_lengths[field]));
        _lengths[field] += text.Length;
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

    /// <summary>Finds out why the password cannot be set.</summary>
    /// <param name="type">What the service says about it.</param>
    /// <param name="settings">The settings that the request is for.</param>
    /// <returns>The reason in sentences that tell nothing of the text, or <see langword="null"/>.</returns>
    internal string? FindProblem(SettingNode type, SettingsState settings) =>
        !HasText ? "There is no password yet. Type it twice."
        : IsForOther(settings) ? OtherSettings
        : _overflowed ? "The password is too long. Type it again."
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
        _overflowed = false;
        _settings = null;
    }

    private ReadOnlySpan<char> GetText(int field) => _texts[field].AsSpan(0, _lengths[field]);
}
