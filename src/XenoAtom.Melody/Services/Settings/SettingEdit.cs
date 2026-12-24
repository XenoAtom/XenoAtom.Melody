// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>A change of one setting of a group.</summary>
/// <param name="Path">The setting, such as <c>nameServers</c>, or an entry of a dictionary or one member of it, such as <c>cards/52:54:00:12:34:56/address</c>.</param>
/// <param name="Kind">What to do with it.</param>
/// <param name="Value">The value in JSON for <see cref="SettingEditKind.Set"/>, otherwise <see langword="null"/>.</param>
public sealed record SettingEdit(string Path, SettingEditKind Kind, string? Value = null);

/// <summary>What a <see cref="SettingEdit"/> does.</summary>
public enum SettingEditKind
{
    /// <summary>Gives a setting a value, an entry of a dictionary all its members, or one member of an entry a value.</summary>
    Set,

    /// <summary>Removes an entry of a dictionary, also when the image has it.</summary>
    Remove,

    /// <summary>Removes what this machine has set, so that the value of the image or the default counts again.</summary>
    Reset,
}
