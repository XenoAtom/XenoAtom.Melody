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

    /// <summary>Gets how many characters from the start of a text fit into a number of bytes. It does not end between the two halves of a character.</summary>
    /// <param name="text">The text.</param>
    /// <param name="maxBytes">The most bytes, without the quotation marks. It has to be enough for two characters.</param>
    internal static int GetFittingLength(ReadOnlySpan<char> text, int maxBytes)
    {
        int bytes = 0;
        for (int i = 0; i < text.Length; i++)
        {
            bytes += GetBytes(text[i]);
            if (bytes > maxBytes) return i > 0 && char.IsHighSurrogate(text[i - 1]) ? i - 1 : i;
        }

        return text.Length;
    }

    /// <summary>Gets where the end of a text starts to fit into a number of JSON bytes, without splitting a surrogate pair.</summary>
    /// <param name="text">The text.</param>
    /// <param name="maxBytes">The most bytes, without the quotation marks.</param>
    internal static int GetFittingStart(ReadOnlySpan<char> text, int maxBytes)
    {
        int bytes = 0;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            bytes += GetBytes(text[i]);
            if (bytes > maxBytes)
            {
                int start = i + 1;
                return start < text.Length && char.IsLowSurrogate(text[start]) ? start + 1 : start;
            }
        }
        return 0;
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
