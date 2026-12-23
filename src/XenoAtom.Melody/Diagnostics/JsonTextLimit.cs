// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>Cuts a text by the size that it has in JSON, so that it fits into one message of a service.</summary>
internal static class JsonTextLimit
{
    /// <summary>The most bytes of one <see cref="char"/> in JSON: <c>\u1234</c>.</summary>
    internal const int MaxBytesOfChar = 6;

    /// <summary>What a cut text says about it takes less.</summary>
    private const int NoteBytes = 64;

    /// <summary>Cuts a text that is too long, and adds how long it was.</summary>
    /// <param name="text">The text.</param>
    /// <param name="maxBytes">The most bytes of the result, without the quotation marks.</param>
    internal static string Cut(string text, int maxBytes)
    {
        // Most texts are short.
        if (text.Length <= maxBytes / MaxBytesOfChar) return text;
        int bytes = 0, end = 0;
        foreach (char c in text)
        {
            bytes += GetBytes(c);
            if (bytes > maxBytes)
            {
                // Not between the two halves of a character.
                if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
                return string.Create(CultureInfo.InvariantCulture, $"{text.AsSpan(0, end)}... [cut, {text.Length} characters in all]");
            }

            if (bytes <= maxBytes - NoteBytes) end++;
        }

        return text;
    }

    /// <summary>Gets the most bytes that a text has in JSON, without the quotation marks.</summary>
    internal static int GetBytes(string text)
    {
        int bytes = 0;
        foreach (char c in text) bytes += GetBytes(c);
        return bytes;
    }

    private static int GetBytes(char c) => char.IsAsciiLetterOrDigit(c) || (c is >= ' ' and <= '~' and not ('"' or '\\' or '<' or '>' or '&' or '\'' or '+' or '`')) ? 1 : MaxBytesOfChar;
}
