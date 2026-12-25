// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

// The texts of the settings. Reasons and descriptions come from other programs and other people. They are shown on one line and with their source, so that none of them looks like a word of this command.
internal static partial class ToolText
{
    public static string Format(SettingsGroup[] groups) => groups.Length == 0
        ? "No service of this machine has settings."
        : Clean($"{FormatTable(["GROUP", "RISK", "DESCRIPTION"], groups.Select(static group => new[] { group.Name, group.Risk == nameof(SettingRisk.None) ? "" : group.Risk, group.Description }))}\n'melody settings get <group>' shows the settings of one.");

    public static string Format(SettingsView view)
    {
        SettingsState state = view.State;
        SettingsSchema? schema = FindSchema(view.Schema);
        var text = new StringBuilder();
        text.AppendLine(state.Revision == 0 ? $"{state.Group}: this machine has not changed anything." : $"{state.Group}: version {state.Revision} of this machine.");
        if (state.Trial is { } trial)
        {
            text.AppendLine($"{trial.For ?? trial.By} tries other settings now, and these are them. They go back in {trial.SecondsLeft} seconds at most when they are not confirmed.");
            if (trial.Reason is { } reason) text.AppendLine($"  The reason in the words of {trial.For ?? trial.By}: {Quote(reason)}");
        }
        text.AppendLine().AppendLine(FormatTable(["SETTING", "VALUE", "FROM", "DESCRIPTION"], state.Values.Select(value => new[] { value.Path, FormatValue(value.Value), value.Source, FindDescription(schema, value.Path) }), maxPadding: 80));
        if (state.Overrides != "{}" && (state.Notice is not null || state.Trial is not null || state.Problems.Length > 0 || state.Values.Any(static value => value.Source == "command-line")))
            text.AppendLine().AppendLine($"Saved on this machine: {state.Overrides}");
        if (FindRemoved(schema, state.Overrides) is { Length: > 0 } removed) text.AppendLine().AppendLine($"This machine has removed: {string.Join(", ", removed)}.");
        if (state.Problems.Length > 0) text.AppendLine().AppendLine("This does not count:").AppendLine(Format(state.Problems));
        if (state.Notice is { } notice) text.AppendLine().AppendLine(notice);
        return Clean(text.ToString().TrimEnd());
    }

    public static string Format(SettingsRevision[] history) => Clean(FormatTable(["VERSION", "TIME", "BY", "CHANGED", "REASON"], history.Select(static revision => new[]
    {
        revision.Revision.ToString(CultureInfo.InvariantCulture),
        // Nobody has made the version from before the first change.
        revision.Revision == 0 ? "" : FormatTime(revision.Time),
        revision.Revision == 0 ? "" : $"{revision.For ?? revision.By}{(revision.AllowedBy is { } person ? $", allowed by {person}" : "")}",
        string.Join(", ", revision.Changed),
        revision.Reason is { } reason ? Quote(reason) : "",
    })));

    public static string Format(SettingsProposal[] proposals) => proposals.Length == 0
        ? "Nobody asks for a change."
        : Clean($"{FormatTable(["NUMBER", "WHO", "GROUP", "RISK"], proposals.Select(static proposal => new[] { proposal.Number.ToString(CultureInfo.InvariantCulture), FormatWho(proposal), proposal.Group, proposal.Risk }))}\n'melody settings allow <number>' shows what would change, and asks. 'melody settings refuse <number>' ends the question.");

    /// <summary>Shows a person what somebody asks for: both what this machine would set, and what would count then.</summary>
    public static string Format(SettingsQuestion question)
    {
        SettingsProposal proposal = question.Proposal;
        var text = new StringBuilder();
        text.AppendLine($"{FormatWho(proposal)} asks to change {proposal.Group}.");
        text.AppendLine($"The risk: {DescribeRisk(proposal.Risk)}");
        text.AppendLine(question.Reason is { } reason ? $"The reason in the words of who asks, which nobody has checked: {Quote(reason)}" : "Who asks has given no reason.");
        foreach (SettingDifference change in question.Changes) text.AppendLine().AppendLine(Format(change));
        return Clean(text.ToString());
    }

    /// <summary>Tells what has become of one group of a file, or what would become of it.</summary>
    /// <param name="result">The result.</param>
    /// <param name="before">What has counted before a change, or <see langword="null"/> when there was none.</param>
    public static string Format(AppliedSettings result, SettingsState? before)
    {
        string text = result switch
        {
            { Error: { } error } => $"{error.Error}\n{error.NextStep}",
            { Outcome: { } outcome } when before is not null => Format(outcome, before),
            { Preview: { Problems.Length: > 0 } preview } => $"This would not work:\n{Format(preview.Problems)}",
            { Preview.Changes: { Length: > 0 } changes } => $"This would change:\n{string.Join('\n', changes.Select(Format))}",
            _ => "Nothing would change.",
        };
        return Clean($"{result.Group}:\n  {text.TrimEnd().ReplaceLineEndings("\n  ")}");
    }

    /// <summary>Shows both what this machine would set, and what would count then.</summary>
    private static string Format(SettingDifference change)
    {
        bool isEntry = change.Path.Contains('/');
        string about = change.Description.Length > 0 ? $"\n  The service says about it: {Quote(change.Description)}" : "";
        return $"{Clean(change.Path)} ({Clean(change.Action)}){about}\n  Now:  {Describe(change.Before, change.OverrideBefore, isEntry)}\n  Then: {Describe(change.After, change.OverrideAfter, isEntry)}";

        static string Describe(SettingValue? value, string? set, bool isEntry)
        {
            string effective = value is null ? "nothing" : $"{FindPassword(value.Value) ?? Clean(value.Value.ReplaceLineEndings(" "))}, from: {Clean(value.Source)}";
            string stored = set switch
            {
                null => "sets nothing",
                "null" when isEntry => "removes it",
                _ => $"sets {FindPassword(set) ?? Clean(set.ReplaceLineEndings(" "))}",
            };
            return $"{effective}. This machine {stored}.";
        }
    }

    /// <summary>Tells what has become of a change.</summary>
    /// <param name="outcome">The end of the change.</param>
    /// <param name="before">What has counted before it.</param>
    /// <param name="passwords">The paths of its new passwords. The machine does not tell that a password is another one now.</param>
    public static string Format(SettingsOutcome outcome, SettingsState before, params string[] passwords)
    {
        string group = before.Group;
        if (outcome.Problems.Length > 0) return Clean($"Nothing was changed.\n{Format(outcome.Problems)}\n'melody settings get {group}' shows the settings.");
        if (outcome.Change is not { } change) return Clean($"It is not known what has become of the change of {group}. System may have restarted or forgotten the request. {FormatDifferences(before, outcome.State, [])}\nRead 'melody settings get {group}' before you change something again.");
        var text = new StringBuilder(change.Result switch
        {
            SettingsResult.Saved => $"The change of {group} is saved{(change.Revision is { } revision ? $", as version {revision}" : "")}. {FormatDifferences(before, outcome.State, passwords)}",
            SettingsResult.Undone => $"The change of {group} is undone. {change.Error}",
            SettingsResult.Refused => $"A person has refused the change of {group}. Nothing was changed.",
            SettingsResult.Expired => $"The question about {group} has ended without an answer that counts. Nothing was changed. {change.Error}",
            _ => $"The change of {group} has not ended: {change.Step}.{(change.NeedsConfirmation ? $" The settings from before come back in {change.SecondsLeft} seconds, unless a person confirms the new ones." : "")}",
        });
        if (outcome.ConfirmedAt is { } address) text.Append($"\nThis PC reaches the machine at {address} with it.");
        if (outcome.NotReached is { } problem) text.Append($"\n{problem}");
        if (change.Notice is { } notice) text.Append($"\n{notice}");
        return Clean(text.ToString());
    }

    /// <summary>Reads the schema of a group.</summary>
    /// <returns>The schema, or <see langword="null"/> when the machine has a later version of Melody, and this one does not understand it.</returns>
    internal static SettingsSchema? FindSchema(JsonElement schema)
    {
        try
        {
            return SettingsSchema.Parse(schema);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string Format(SettingProblem[] problems) => string.Join('\n', problems.Select(static problem => $"  {problem}"));

    /// <summary>Shows what counts in another way than before.</summary>
    private static string FormatDifferences(SettingsState before, SettingsState? after, string[] passwords)
    {
        if (after is null) return "The machine did not tell what counts now.";
        SettingValue[] values = [.. after.Values.Where(value => Array.IndexOf(passwords, value.Path) >= 0 || Array.Find(before.Values, other => other.Path == value.Path) != value)];
        string[] gone = [.. before.Values.Select(static value => value.Path).Except(after.Values.Select(static value => value.Path))];
        if (values.Length + gone.Length == 0) return "The same values count as before.";
        return $"This is different now:\n{string.Join('\n', [.. values.Select(value => $"  {value.Path} is {(Array.IndexOf(passwords, value.Path) >= 0 ? "the new " : "")}{FindPassword(value.Value) ?? (FormatValue(value.Value) is { Length: > 0 } text ? $"'{text}'" : "empty")}, from: {value.Source}."), .. gone.Select(static path => $"  {path} is gone.")])}";
    }

    private static string FormatWho(SettingsProposal proposal) => proposal.For is { } pc ? $"The PC '{pc}'" : proposal.By;

    private static string DescribeRisk(string risk) => risk switch
    {
        nameof(SettingRisk.None) => "a wrong value cuts neither the connection nor the screen.",
        nameof(SettingRisk.LosesConnection) => "a wrong value can cut the connection. The change goes back when this PC does not reach the machine with it.",
        nameof(SettingRisk.LosesScreen) => "a wrong value can make the screen dark. The change goes back unless you see the screen.",
        nameof(SettingRisk.WeakensSecurity) => "it can make the machine less safe.",
        _ => $"{risk}, which this version of 'melody' does not know.",
    };

    /// <summary>Writes a value as somebody types it for <c>melody settings set</c>. A password is only a word in brackets.</summary>
    private static string FormatValue(string json) => FindPassword(json) is { } password ? $"({password})" : SettingText.Write(JsonNode.Parse(json));

    /// <summary>Describes a password in words, or gets <see langword="null"/> for each other value.</summary>
    private static string? FindPassword(string json) => JsonNode.Parse(json) is var value && !SecretReference.IsMark(value) ? null : SecretReference.IsLost(value) ? "password that cannot be used any more" : "password";

    /// <summary>Quotes each field separately so an unfinished terminal sequence cannot hide the rest of the question.</summary>
    private static string Quote(string text) => $"\"{Clean(text.ReplaceLineEndings(" ")).Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    private static string FindDescription(SettingsSchema? schema, string path)
    {
        SettingNode? type = schema?.Root;
        foreach (string name in SettingPath.Parse(path) ?? [])
        {
            type = type?.Shape == SettingShape.Dictionary ? type.Element : type?.Find(name)?.Type;
        }
        return type?.Description ?? "";
    }

    /// <summary>Finds the entries that this machine removes. They are not among the values. Nobody can change those of an old setting.</summary>
    private static string[] FindRemoved(SettingsSchema? schema, string overrides) => JsonNode.Parse(overrides) is not JsonObject settings ? [] :
        [.. settings.Where(setting => schema?.Root.Find(setting.Key) is { ReplacedBy: null, Type.Shape: SettingShape.Dictionary } && setting.Value is JsonObject)
            .SelectMany(static setting => setting.Value!.AsObject().Where(static entry => entry.Value is null).Select(entry => SettingPath.Join([setting.Key, entry.Key])))];
}
