// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>A change that a service makes in its own settings, see <see cref="ServiceContext.ChangeSettingsAsync"/>.</summary>
/// <param name="Edits">The edits of one group, at most 64. They count together, or none of them does.</param>
public sealed record ServiceSettingsChange(params IReadOnlyList<SettingEdit> Edits)
{
    /// <summary>
    /// Gets the id of the change that the client of the service has chosen: 128 random bits as 32 hexadecimal digits in lower case. Whoever knows it can follow the change with <c>melody.settings</c> and confirm it, so
    /// the service must not write it into a log. It is <see langword="null"/> when nobody else asks for the change. Then no change is possible that needs a confirmation.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>Gets the reason in one line of at most 200 characters, for the history of the machine, or <see langword="null"/>.</summary>
    public string? Reason { get; init; }
}
