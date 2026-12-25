// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>
/// What a person can change on this page, and how the text of an editor becomes a value. All that System would refuse without looking at the value is known here before, so nobody types something for nothing.
/// </summary>
internal static class SettingEditor
{
    /// <summary>The greatest number of characters of a field. No setting needs that many, and all values of a group have to fit into a message.</summary>
    internal const int MaxLength = 4096;

    /// <summary>Whether others can read the memory of this page, because System has started it with the diagnostics of .NET. System would not take a password from it then.</summary>
    private static readonly bool s_isObserved = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics") == "1";

    /// <summary>Finds out why this page cannot change any setting of a group.</summary>
    /// <returns>The reason in a sentence, or <see langword="null"/>. It is empty when the page has it already in the words of System.</returns>
    internal static string? FindObstacle(ValuesPage page) => page switch
    {
        { Fault: not null } or { State: null } => string.Empty,
        { Schema: null } => "This version of the page does not know everything about these settings, so it cannot change them.",
        { Schema.Risk: SettingRisk.WeakensSecurity } => "A change of this group can make the machine less safe. So this page does not begin one, and only asks you when a program or a PC wants to.",
        { State.IsReadOnly: true } => string.Empty,
        EditPage { Setting: { } setting } editor when setting.Type.Shape != editor.Shape => "The type of this setting has changed. Close this editor and open it again.",
        _ => null,
    };

    /// <summary>Finds out why this page has no editor for a setting.</summary>
    /// <returns>The reason for a person, or <see langword="null"/>.</returns>
    internal static string? FindObstacle(SettingMember setting, SettingsSchema schema, SettingsState state) => FindObstacle(setting, schema, state, s_isObserved);

    /// <inheritdoc cref="FindObstacle(SettingMember, SettingsSchema, SettingsState)"/>
    /// <param name="setting">The setting.</param>
    /// <param name="schema">Its group.</param>
    /// <param name="state">What counts now.</param>
    /// <param name="isObserved">Whether others can read the memory of this page.</param>
    internal static string? FindObstacle(SettingMember setting, SettingsSchema schema, SettingsState state, bool isObserved)
    {
        SettingValue? value = Find(setting, state);
        return setting.Type switch
        {
            _ when setting.ReplacedBy is { } newer => $"'{newer}' replaces this setting.",
            { Shape: SettingShape.Dictionary or SettingShape.Record } => "This page cannot change entries. Use 'melody settings set' on a paired PC.",
            { Shape: SettingShape.Secret } when state.NoPasswords is { } reason => reason,
            { Shape: SettingShape.Secret, MinLength: > SettingsChecker.MaxSecretLength } or { Shape: SettingShape.Secret, MaxLength: 0 } =>
                "No password length meets both the limits of this setting and those of System.",
            { Shape: SettingShape.Secret } when isObserved => "The diagnostics of .NET are open for this page, so others could read a password in its memory. Start the page again to close them.",
            { Shape: SettingShape.Secret } when setting.BelongsTo.Any(name => Find(schema.Root.Find(name)!, state) is null or { Source: "command-line" }) =>
                "What this password belongs to is unknown or set by the kernel command line. Check the settings before setting a password.",
            { Shape: SettingShape.Text, CanBeNull: true } when value?.Value == "\"\"" => "This setting has an empty text. An empty field would set it to null instead. Use 'melody settings set' on a paired PC.",
            _ when value?.Source == "command-line" => "The kernel command line sets this, so a change would have no effect.",
            _ when FindPassword(setting, schema, state) is { } password => $"The password '{password.Name}' belongs to this. Reset the password first, change this, and then set the password again.",
            { Shape: SettingShape.List } when value is not null && JsonNode.Parse(value.Value) is JsonArray list && list.Any(static item => SettingText.Write(item).Length == 0) => "This list has an empty value, which this page cannot write. Use 'melody settings set' on a paired PC.",
            _ => null,
        };
    }

    /// <summary>Finds a password of this machine that belongs to a setting, also one that is lost. System does not change the setting without a new password, and this page cannot send both together.</summary>
    private static SettingMember? FindPassword(SettingMember setting, SettingsSchema schema, SettingsState state) =>
        Array.Find(schema.Root.Members, member => member.BelongsTo.Contains(setting.Name) && SecretReference.IsMark(JsonNode.Parse(state.Overrides)?[member.Name]));

    /// <summary>Gets the present value, or <see langword="null"/> when there is none.</summary>
    internal static SettingValue? Find(SettingMember setting, SettingsState state) => Array.Find(state.Values, value => SettingPath.Parse(value.Path) is [var name] && name == setting.Name);

    /// <summary>Gets whether this machine sets a value, also one that does not count, or one with the old name of the setting.</summary>
    internal static bool IsSet(SettingMember setting, SettingsState state) =>
        Find(setting, state)?.Source == "machine" || (JsonNode.Parse(state.Overrides) is JsonObject overrides && overrides.ContainsKey(setting.Name));

    /// <summary>Gets the first texts of the fields: the present value.</summary>
    internal static string[] GetTexts(SettingMember setting, SettingsState state)
    {
        if (setting.Type.Shape == SettingShape.Secret) return [];
        JsonNode? value = Find(setting, state) is { } found ? JsonNode.Parse(found.Value) : null;
        return AddEmptyField(setting.Type, value is JsonArray list ? [.. list.Select(SettingText.Write)] : setting.Type.Shape == SettingShape.List ? [] : [SettingText.Write(value)]);
    }

    /// <summary>Gets the possible values when there are only a few. An empty name stands for nothing.</summary>
    internal static SettingChoice[] GetChoices(SettingNode type)
    {
        SettingChoice[] choices = type.Shape switch
        {
            SettingShape.Boolean => [new("true", string.Empty), new("false", string.Empty)],
            SettingShape.Choice => type.Choices,
            _ => [],
        };
        return type.CanBeNull && choices.Length > 0 ? [new(string.Empty, "Nothing."), .. choices] : choices;
    }

    /// <summary>Adds the field for another value of a list, when the last one is not empty any more.</summary>
    internal static string[] AddEmptyField(SettingNode type, string[] texts) =>
        type.Shape == SettingShape.List && !(texts.Length >= type.MaxCount) && texts is [] or [.., { Length: > 0 }] ? [.. texts, string.Empty] : texts;

    /// <summary>Makes the change from the texts. Empty fields of a list do not count.</summary>
    /// <param name="setting">The setting.</param>
    /// <param name="texts">The texts of the fields.</param>
    /// <param name="edit">The change, or <see langword="null"/> when something is wrong.</param>
    /// <returns>What is wrong with which field, or <see langword="null"/>.</returns>
    internal static (int Field, string Text)? FindProblem(SettingMember setting, string[] texts, out SettingEdit? edit)
    {
        edit = null;
        bool isList = setting.Type.Shape == SettingShape.List;
        if (!isList && texts.Length != 1) return (0, "This setting needs one value.");
        SettingNode type = isList ? setting.Type.Element! : setting.Type;
        var list = new JsonArray();
        JsonNode? value = null;
        for (int i = 0; i < texts.Length; i++)
        {
            if (isList && texts[i].Length == 0) continue;
            if (!SettingText.TryParse(type, texts[i], out value, out string? problem) || Check(type, value) is { } found && (problem = found) is not null) return (i, problem!);
            if (isList) list.Add(value);
        }
        if (isList) value = list;
        if (Check(setting.Type, value) is { } wrong) return (0, wrong);
        edit = new SettingEdit(SettingPath.Append(string.Empty, setting.Name), SettingEditKind.Set, value?.ToJsonString() ?? "null");
        return null;

        string? Check(SettingNode type, JsonNode? value)
        {
            using JsonDocument json = JsonDocument.Parse(value?.ToJsonString() ?? "null");
            var problems = new List<SettingProblem>();
            return SettingsChecker.TryRead(type, json.RootElement, setting.Name, problems, out _) ? null : problems[0].Text;
        }
    }

    /// <summary>Says in short which values are possible, or nothing when each text is.</summary>
    internal static string Describe(SettingNode type) => type switch
    {
        { Shape: SettingShape.List, Element: { } element } => $"Each value has a field of its own.{(type.MaxCount is { } count ? string.Create(CultureInfo.InvariantCulture, $" There can be at most {count}.") : string.Empty)} {DescribeValue(element)}".TrimEnd(),
        { CanBeNull: true, Shape: not SettingShape.Secret } => $"{DescribeValue(type)} An empty field stands for nothing.".TrimStart(),
        _ => DescribeValue(type),
    };

    private static string DescribeValue(SettingNode type) => type switch
    {
        { Shape: SettingShape.Integer } => $"A whole number{SettingsChecker.DescribeLimits(type)}.",
        { Shape: SettingShape.Number } => $"A number{SettingsChecker.DescribeLimits(type)}, with a point.",
        { Shape: SettingShape.Choice } => $"One of: {string.Join(", ", type.Choices.Select(static choice => choice.Name))}.",
        { Shape: SettingShape.Boolean } => "true or false.",
        { Format: { } format } => $"This is {TextFormats.Describe(format)}.",
        _ when SettingsChecker.DescribeLength(type) is { Length: > 0 } length => $"It has {length}.",
        _ => string.Empty,
    };
}
