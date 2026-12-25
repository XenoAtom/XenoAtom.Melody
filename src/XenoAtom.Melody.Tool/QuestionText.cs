// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// The words in which a person is asked about a change of settings: both what this machine would set, and what would count then. The command <c>melody settings allow</c> and the settings page on the machine ask the same
/// question. Each of them decides how the words of others look, so that nobody takes them for words of the question.
/// </summary>
internal static class QuestionText
{
    /// <summary>Gets the lines of a question.</summary>
    /// <param name="question">The question.</param>
    /// <param name="onPc">Whether a new connection from this PC can confirm a network trial. On the machine itself only a person can.</param>
    internal static IEnumerable<QuestionLine> Describe(SettingsQuestion question, bool onPc)
    {
        yield return new QuestionLine(0, [.. DescribeWho(question.Proposal), " asks to change ", QuestionPart.Value(question.Proposal.Group), "."]);
        yield return new QuestionLine(0, [DescribeRisk(question.Proposal.Risk, onPc)]);
        yield return question.Reason is { } reason
            ? new QuestionLine(0, ["The requester's reason (not verified): ", QuestionPart.Quote(reason)])
            : new QuestionLine(0, ["The requester gave no reason."]);
        foreach (SettingDifference change in question.Changes)
        {
            yield return new QuestionLine(0, []);
            foreach (QuestionLine line in Describe(change)) yield return line;
        }
    }

    /// <summary>Says what a wrong value can break, and what System does about it.</summary>
    /// <param name="risk">The risk, as in <see cref="SettingsGroup.Risk"/>.</param>
    /// <param name="onPc">Whether a new connection from this PC can confirm a network trial.</param>
    internal static string DescribeRisk(string risk, bool onPc) => "The risk: " + risk switch
    {
        // A change of source alone needs no trial, even in a group that can cut the connection or the screen.
        nameof(SettingRisk.None) => "the service declares no risk to the network or screen.",
        nameof(SettingRisk.LosesConnection) when onPc => "a wrong value can cut the network. When System tries new values, they only stay if this PC can connect with them.",
        nameof(SettingRisk.LosesConnection) => "a wrong value can cut the network. When System tries new values, they only stay if you confirm them.",
        nameof(SettingRisk.LosesScreen) => "a wrong value can make the screen dark. When System tries new values, they only stay if you confirm them.",
        nameof(SettingRisk.WeakensSecurity) => "it can make the machine less safe.",
        _ => "this version of Melody does not know the risk.",
    };

    /// <summary>Says who asks. The name of a PC and the id of a service are names that others have chosen.</summary>
    internal static QuestionPart[] DescribeWho(SettingsProposal proposal) => proposal.For is { } pc ? ["The PC '", QuestionPart.Value(pc), "'"] : [QuestionPart.Value(proposal.By)];

    /// <summary>Quotes unusual paths as JSON. A key can contain spaces, punctuation or a literal backslash followed by a Unicode escape.</summary>
    internal static string DescribePath(string path) => path.All(static c => char.IsAsciiLetterOrDigit(c) || c is '/' or ':' or '-' or '_' or '.' or '~')
        ? path : JsonSerializer.Serialize(path, SettingsJson.Default.String);

    /// <summary>Gets the lines about one setting.</summary>
    internal static IEnumerable<QuestionLine> Describe(SettingDifference change)
    {
        bool isEntry = change.Path.Contains('/');
        yield return new QuestionLine(0, [QuestionPart.Value(DescribePath(change.Path)), " (", QuestionPart.Value(change.Action), ")"]);
        if (change.Description.Length > 0) yield return new QuestionLine(1, ["The service says about it: ", QuestionPart.Quote(change.Description)]);
        yield return new QuestionLine(1, ["Now:  ", .. Describe(change.Before, change.OverrideBefore, isEntry)]);
        yield return new QuestionLine(1, ["Then: ", .. Describe(change.After, change.OverrideAfter, isEntry)]);

        static QuestionPart[] Describe(SettingValue? value, string? set, bool isEntry)
        {
            QuestionPart[] effective = value is null ? ["nothing"] : [DescribeValue(value.Value), ", from: ", QuestionPart.Value(value.Source)];
            QuestionPart[] stored = set switch
            {
                null => ["sets nothing"],
                "null" when isEntry => ["removes it"],
                _ => ["sets ", DescribeValue(set)],
            };
            return [.. effective, ". This machine ", .. stored, "."];
        }

        static QuestionPart DescribeValue(string json) => FindPassword(json) is { } password ? password : QuestionPart.Value(json);
    }

    /// <summary>Describes a password in words, or gets <see langword="null"/> for each other value.</summary>
    internal static string? FindPassword(string json) => JsonNode.Parse(json) is var value && !SecretReference.IsMark(value) ? null : SecretReference.IsLost(value) ? "password that cannot be used any more" : "password";
}

/// <summary>A line of a question.</summary>
/// <param name="Indent">How deep it is: 0 or 1.</param>
/// <param name="Parts">Its words. An empty line has none.</param>
internal sealed record QuestionLine(int Indent, QuestionPart[] Parts);

/// <summary>Some words of a line that have one origin.</summary>
/// <param name="Text">The words as they came. Those of others can have each character.</param>
/// <param name="Origin">Who has written them.</param>
internal readonly record struct QuestionPart(string Text, QuestionOrigin Origin)
{
    /// <summary>Words of the question itself.</summary>
    public static implicit operator QuestionPart(string text) => new(text, QuestionOrigin.Question);

    /// <summary>A name, or a value in JSON.</summary>
    internal static QuestionPart Value(string text) => new(text, QuestionOrigin.Value);

    /// <summary>A free text, which needs quotation marks around it.</summary>
    internal static QuestionPart Quote(string text) => new(text, QuestionOrigin.Quote);
}

/// <summary>Who has written some words of a question.</summary>
internal enum QuestionOrigin
{
    /// <summary>The question itself.</summary>
    Question,

    /// <summary>Others: a name, or a value in JSON, which has its own quotation marks.</summary>
    Value,

    /// <summary>Others: a free text.</summary>
    Quote,
}
