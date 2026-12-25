// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>What a text is, which decides its color.</summary>
internal enum Ink
{
    /// <summary>Words of this page.</summary>
    Normal,

    /// <summary>Words, names and values of others. On a question, nothing else has this color, so none of them looks like a part of the question.</summary>
    Foreign,
    Muted,
    Accent,
    Good,
    Bad,
}

/// <summary>Some words in one color.</summary>
/// <param name="Text">The words. The font has only the printable characters of ASCII, so the others are written as <c>\u00E9</c>: a question mark would hide them.</param>
/// <param name="Ink">What they are.</param>
internal readonly record struct TextRun(string Text, Ink Ink)
{
    public static implicit operator TextRun(string text) => new(text, Ink.Normal);

    /// <summary>Writes a text of somebody else.</summary>
    internal static TextRun Foreign(string text, Ink ink = Ink.Foreign) => new(Escape(text, isQuoted: false), ink);

    /// <summary>A field has plain text, not JSON. Distinguish a literal backslash from a character written as an escape.</summary>
    internal static TextRun Field(string text) => Foreign(text.Replace("\\", "\\\\", StringComparison.Ordinal));

    /// <summary>Writes a free text of somebody else between quotation marks. It cannot end them itself.</summary>
    internal static TextRun Quote(string text) => new($"\"{Escape(text, isQuoted: true)}\"", Ink.Foreign);

    /// <summary>Writes some words of a question.</summary>
    internal static TextRun From(QuestionPart part) => part.Origin switch
    {
        QuestionOrigin.Question => part.Text,
        QuestionOrigin.Quote => Quote(part.Text),
        _ => Foreign(part.Text),
    };

    private static string Escape(string text, bool isQuoted)
    {
        var result = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (isQuoted && character is '"' or '\\') result.Append('\\').Append(character);
            else if (character is >= ' ' and <= '~') result.Append(character);
            else result.Append($"\\u{(int)character:X4}");
        }
        return result.ToString();
    }
}

/// <summary>A line of a page, which has as many rows on the screen as it needs.</summary>
/// <param name="Indent">How many characters its first row is away from the left.</param>
/// <param name="Runs">Its words.</param>
internal sealed record PageLine(int Indent, params TextRun[] Runs)
{
    /// <summary>What the rows after the first one begin with, when they go on with words of somebody else. These words cannot begin a row that looks like one of the page.</summary>
    internal const string ForeignMark = "| ";

    /// <summary>Gets what happens when a person chooses the line, or <see langword="null"/>.</summary>
    internal PageAction? Action { get; init; }

    /// <summary>Gets the lines of a text that somebody else has written, such as an error of System.</summary>
    internal static IEnumerable<PageLine> FromText(string text, Ink ink = Ink.Foreign) => text.ReplaceLineEndings("\n").Split('\n').Select(line => new PageLine(0, TextRun.Foreign(line, ink)));

    /// <summary>Divides the line into rows.</summary>
    /// <param name="columns">How many characters a row can have.</param>
    internal IEnumerable<PageRow> Wrap(int columns)
    {
        string text = string.Concat(Runs.Select(static run => run.Text));
        Ink[] inks = [.. Runs.SelectMany(static run => Enumerable.Repeat(run.Ink, run.Text.Length))];
        for (int start = 0; start == 0 || start < text.Length;)
        {
            TextRun[] before = start == 0 ? [] : [inks[start] == Ink.Foreign && inks[start - 1] == Ink.Foreign ? new TextRun(ForeignMark, Ink.Foreign) : new string(' ', ForeignMark.Length)];
            int width = Math.Max(columns - Indent - (start == 0 ? 0 : ForeignMark.Length), 1);
            int end = Math.Min(start + width, text.Length);

            // Between two words, when the row does not get too short. The space stays, so nothing is lost.
            if (end < text.Length && text.LastIndexOf(' ', end - 1, end - start) is var space && space >= start + width / 2) end = space + 1;
            yield return new PageRow(Indent, [.. before, .. Split(text, inks, start, end)], Action);
            if (end == start) yield break;
            start = end;
        }
    }

    private static IEnumerable<TextRun> Split(string text, Ink[] inks, int start, int end)
    {
        while (start < end)
        {
            int next = start + 1;
            while (next < end && inks[next] == inks[start]) next++;
            yield return new TextRun(text[start..next], inks[start]);
            start = next;
        }
    }
}

/// <summary>A row of characters on the screen.</summary>
/// <param name="Indent">How many characters it is away from the left.</param>
/// <param name="Runs">Its words.</param>
/// <param name="Action">What happens when a person chooses it, or <see langword="null"/>.</param>
internal sealed record PageRow(int Indent, TextRun[] Runs, PageAction? Action);
