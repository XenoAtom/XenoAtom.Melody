// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Checks what the types of a group of settings cannot say, such as two values that do not fit together. A record with a <see cref="MelodySettingsAttribute"/> implements it when it needs this.
/// </summary>
public interface ICheckSettings
{
    /// <summary>Checks the values. System asks before the service starts, and before it tries a change.</summary>
    /// <param name="problems">Gets what is wrong. At the start, the service runs without the settings and the entries that are named there.</param>
    /// <remarks>
    /// The types, the limits and the formats are already right. The method looks only at the values: it uses no file, no network and no clock, and it is fast.
    /// An exception means that the group is wrong as a whole.
    /// </remarks>
    void Check(SettingProblems problems);
}
