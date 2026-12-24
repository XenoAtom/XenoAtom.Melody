// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What <see cref="ICheckSettings.Check"/> finds. A person sees the texts, and System leaves out what the paths name.</summary>
public sealed class SettingProblems
{
    /// <summary>The most problems, and the most characters of a text. All of them fit into one message to System, also when each character needs an escape.</summary>
    internal const int MaxCount = 16, MaxTextLength = 200;

    // An entry of a dictionary in an entry of a dictionary, and a list in it.
    private const int MaxNames = 5;

    private readonly List<SettingProblem> _problems = [];

    /// <summary>Gets how many problems there are.</summary>
    public int Count => _problems.Count;

    /// <summary>Gets the problems, for example in a test of <see cref="ICheckSettings.Check"/>.</summary>
    /// <returns>The problems in the order in which they were found.</returns>
    public SettingProblem[] ToArray() => [.. _problems];

    /// <summary>Adds a problem. After the first 16, further ones are left out: System asks again without the settings that are named so far.</summary>
    /// <param name="text">What is wrong, in a sentence for a person, such as <c>This is not a usable router.</c> It does not repeat the value, which can be private. Only 200 characters are kept.</param>
    /// <param name="path">
    /// Where it is: the name of the setting as in JSON, and for an entry its key and the name of its member, such as <c>"cards", card, "gateway"</c>. Without a name, the group is wrong as a whole.
    /// </param>
    /// <exception cref="ArgumentException">The text is empty, or one of the names cannot be one.</exception>
    public void Add(string text, params ReadOnlySpan<string> path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (path.Length > MaxNames) throw new ArgumentException($"A path has at most {MaxNames} names.", nameof(path));
        foreach (string name in path)
        {
            if (name is null || !SettingPath.IsName(name)) throw new ArgumentException($"A name in the path of a setting has {SettingPath.NameRule}.", nameof(path));
        }
        if (_problems.Count < MaxCount) _problems.Add(new SettingProblem(SettingPath.Join(path.ToArray()), Shorten(text, MaxTextLength)));
    }

    /// <summary>Makes one line of a text that is not too long and has no half of a character.</summary>
    internal static string Shorten(string text, int maxLength)
    {
        int length = Math.Min(text.Length, maxLength);
        return string.Create(length, text, static (line, text) =>
        {
            for (int i = 0; i < line.Length; i++)
            {
                char c = text[i];
                bool isPair = char.IsSurrogate(c) && ((i + 1 < line.Length && char.IsSurrogatePair(c, text[i + 1])) || (i > 0 && char.IsSurrogatePair(text[i - 1], c)));
                line[i] = char.IsControl(c) ? ' ' : char.IsSurrogate(c) && !isPair ? '?' : c;
            }
        });
    }
}
