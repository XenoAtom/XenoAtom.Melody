// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.LogService;

/// <summary>Cuts the texts of an entry, so that its JSON fits into one message of 64 KiB.</summary>
internal static class LogEntryLimits
{
    // Together with the names of the members, the numbers and the frame of the message, they stay below 64 KiB.
    private const int MaxNameBytes = 1_500;
    private const int MaxTextBytes = 60_000;

    /// <summary>What a cut text says about it takes less.</summary>
    private const int NoteBytes = 64;

    internal static LogEntry Apply(LogEntry entry)
    {
        // A long text leaves half of the space for the exception, which can also use what a short one leaves.
        string text = Cut(entry.Text, entry.Exception is null ? MaxTextBytes : MaxTextBytes / 2);
        return entry with
        {
            Component = Cut(entry.Component, MaxNameBytes),
            Logger = Cut(entry.Logger, MaxNameBytes),
            Text = text,
            Exception = entry.Exception is null ? null : Cut(entry.Exception, MaxTextBytes - GetBytes(text)),
        };
    }

    private static string Cut(string text, int maxBytes)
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

    private static int GetBytes(string text)
    {
        int bytes = 0;
        foreach (char c in text) bytes += GetBytes(c);
        return bytes;
    }

    /// <summary>Six bytes are <c>\u1234</c>, the longest form of a character in JSON.</summary>
    private const int MaxBytesOfChar = 6;

    private static int GetBytes(char c) => char.IsAsciiLetterOrDigit(c) || (c is >= ' ' and <= '~' and not ('"' or '\\' or '<' or '>' or '&' or '\'' or '+' or '`')) ? 1 : MaxBytesOfChar;
}
