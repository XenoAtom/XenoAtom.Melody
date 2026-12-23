// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.UpdateService;

/// <summary>Shows text from a package in a message.</summary>
internal static class PackageText
{
    /// <summary>Shortens a text from outside and replaces what is not a visible letter, so that it cannot change how a message looks, in a terminal or for an agent.</summary>
    /// <param name="text">The text.</param>
    /// <param name="maxLength">The most characters that are shown.</param>
    /// <returns>The text, and an ellipsis when it was longer.</returns>
    public static string Show(string? text, int maxLength = 100)
    {
        text ??= string.Empty;
        string shown = string.Concat(text.Take(maxLength).Select(static c => IsVisible(c) ? c : '?'));
        return text.Length > maxLength ? shown + "…" : shown;

        // The class Format has the marks that turn the direction of the text.
        static bool IsVisible(char c) => CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);
    }
}
