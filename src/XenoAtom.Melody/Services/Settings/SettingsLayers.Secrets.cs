// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>A place among values where a password can be, and where something is.</summary>
/// <param name="Path">Its path, each key in its usual spelling.</param>
/// <param name="Member">The setting.</param>
/// <param name="Type">The record that has it: the group or an entry.</param>
/// <param name="Record">The values of this record.</param>
internal sealed record SecretPlace(string Path, SettingMember Member, SettingNode Type, JsonObject Record)
{
    /// <summary>Gets whether the place is in an entry, and not a setting itself.</summary>
    internal bool IsInEntry => Path.Contains('/');

    /// <summary>Gets or sets what is there, see <see cref="SecretReference"/>. A <see langword="null"/> says that there is no password.</summary>
    internal JsonNode? Value
    {
        get => Record[Member.Name];
        set => Record[Member.Name] = value;
    }

    /// <summary>Gets the number that is there, or 0.</summary>
    internal int Number => SecretReference.GetNumber(Value);

    /// <summary>Gets what the password is for: the values beside it that <see cref="SettingMember.BelongsTo"/> names, also the defaults. The same values always give the same text.</summary>
    /// <remarks>An entry has all of them itself. For a setting, <see cref="Record"/> has to be what counts, and not only what one source sets.</remarks>
    /// <returns>A JSON object.</returns>
    internal string GetBinding() => new JsonObject(Member.BelongsTo.Order(StringComparer.Ordinal).Select(name =>
        KeyValuePair.Create(name, Record.TryGetPropertyValue(name, out JsonNode? value) ? value?.DeepClone() : SettingsLayers.ToNode(Type.Find(name)!.Default)))).ToJsonString();

    /// <summary>Says that the password was set for something else than <see cref="GetBinding"/>.</summary>
    /// <returns>Sentences for a person, without a key or a value.</returns>
    internal string DescribeOtherBinding()
    {
        string names = string.Join(" and ", Member.BelongsTo.Select(static name => $"'{name}'"));
        return $"This password was set for another {names} than now. Set it again together with {names}, or set it to null if there is none.";
    }
}

// Passwords. The values of a group have only a SecretReference, and these methods are the only ones that put something else into its place.
internal static partial class SettingsLayers
{
    /// <summary>Finds all places of a password where something is, also something wrong.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values of one source, or of all together.</param>
    internal static List<SecretPlace> FindSecrets(SettingsSchema schema, JsonObject values)
    {
        var places = new List<SecretPlace>();
        if (SettingsSchema.HasSecret(schema.Root)) Add(schema.Root, values, string.Empty);
        return places;

        void Add(SettingNode type, JsonObject record, string path)
        {
            foreach (SettingMember member in type.Members)
            {
                if (record[member.Name] is not { } value) continue;
                string own = SettingPath.Append(path, member.Name);
                if (member.Type.Shape == SettingShape.Secret) places.Add(new SecretPlace(own, member, type, record));
                if (member.Type.Shape != SettingShape.Dictionary || value is not JsonObject entries) continue;
                foreach ((string key, JsonNode? entry) in entries)
                {
                    if (entry is JsonObject inner) Add(member.Type.Element!, inner, SettingPath.Append(own, SettingsChecker.NormalizeKey(member.Type, key) ?? key));
                }
            }
        }
    }

    /// <summary>Copies values for everybody outside of System: no number is in the result.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values. They are not changed.</param>
    /// <param name="isUsable">Tells whether System has the text for a number, or <see langword="null"/> when this is known.</param>
    internal static JsonObject HideSecrets(SettingsSchema schema, JsonObject values, Func<SecretPlace, bool>? isUsable = null)
    {
        JsonObject result = values.DeepClone().AsObject();
        foreach (SecretPlace place in FindSecrets(schema, result))
        {
            // Even a value from a version that had a plain text here is not for a client.
            if (place.Number > 0) place.Value = SecretReference.CreateMark(isUsable?.Invoke(place) ?? true);
            else if (!SecretReference.IsMark(place.Value)) place.Value = SecretReference.CreateMark(isUsable: false);
        }

        // Another version of the service can have more of them.
        HideNumbers(result);
        return result;
    }

    /// <inheritdoc cref="HideSecrets(SettingsSchema, JsonObject, Func{SecretPlace, bool}?)"/>
    internal static JsonNode? HideSecrets(JsonNode? value)
    {
        JsonNode? result = value?.DeepClone();
        if (SecretReference.GetNumber(result) > 0) return SecretReference.CreateMark(isUsable: true);
        HideNumbers(result);
        return result;
    }

    private static void HideNumbers(JsonNode? value)
    {
        if (value is JsonArray list)
        {
            foreach (JsonNode? item in list) HideNumbers(item);
        }
        if (value is not JsonObject members) return;
        foreach ((string name, JsonNode? member) in members.ToArray())
        {
            if (SecretReference.GetNumber(member) > 0) members[name] = SecretReference.CreateMark(isUsable: true);
            else HideNumbers(member);
        }
    }

    internal const string NoNumbers = "Only System uses the numbers of passwords. { \"$secret\": true } says that the present password stays.";

    /// <summary>Refuses numbers in edits from outside System, including whole entries.</summary>
    internal static List<SettingProblem> CheckSecretNumbers(SettingEdit[] edits) =>
        [.. edits.Where(static edit => HasSecretNumber(edit.Value)).Select(static edit => new SettingProblem(edit.Path, NoNumbers))];

    /// <summary>Gets whether a client names a password by the number that only System uses.</summary>
    internal static bool HasSecretNumber(string? json)
    {
        if (json is null) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return HasSecretNumber(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Whoever reads the value refuses it.
            return false;
        }
    }

    private static bool HasSecretNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => (SecretReference.TryRead(value, out int number, out _) && number > 0) || value.EnumerateObject().Any(static member => HasSecretNumber(member.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasSecretNumber),
        _ => false,
    };

    /// <summary>Finds the setting that is a password.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="path">Its path as somebody has written it.</param>
    /// <param name="problem">Why there is none, in sentences for a person.</param>
    /// <returns>The path in its usual spelling and the setting, or <see langword="null"/>.</returns>
    internal static (string Path, SettingNode Type)? FindSecret(SettingsSchema schema, string path, out string? problem)
    {
        if (FindTarget(schema, path, out problem) is not { } target) return null;
        if (target.Types[^1].Shape == SettingShape.Secret) return (SettingPath.Join(target.Names), target.Types[^1]);
        problem = "This is not a password, so everybody could read it later. Set it as each other setting.";
        return null;
    }

    /// <summary>
    /// Puts the numbers of the present passwords into values that only say where there is one: with a mark, as a client does, or with the number of an earlier version. Whether the password still fits there is another
    /// question.
    /// </summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values. They are changed.</param>
    /// <param name="present">What this machine sets now.</param>
    /// <param name="missing">What to say where no password is now.</param>
    /// <param name="problems">Gets what is wrong.</param>
    /// <returns>Whether a number was replaced by another one.</returns>
    internal static bool RestoreSecrets(SettingsSchema schema, JsonObject values, JsonObject present, string missing, List<SettingProblem> problems)
    {
        bool isOther = false;
        Restore(schema.Root, values, present, string.Empty);
        return isOther;

        void Restore(SettingNode? type, JsonNode? value, JsonNode? before, string path)
        {
            if (value is not JsonObject members) return;
            JsonObject earlier = before as JsonObject ?? [];
            foreach ((string name, JsonNode? member) in members.ToArray())
            {
                // Another version of the service can have a password where this one knows nothing.
                bool isEntry = type?.Shape == SettingShape.Dictionary;
                SettingNode? inner = isEntry ? type!.Element : type?.Find(name)?.Type;
                string usual = (isEntry ? SettingsChecker.NormalizeKey(type!, name) : null) ?? name, own = SettingPath.Append(path, usual);
                JsonNode? old = (isEntry ? FindKey(earlier, type!, usual) : name) is { } key ? earlier[key] : null;
                int number = SecretReference.GetNumber(member);
                if ((number == 0 && !SecretReference.IsMark(member)) || inner is not (null or { Shape: SettingShape.Secret })) Restore(inner, member, old, own);
                else if (SecretReference.GetNumber(old) is > 0 and var now)
                {
                    isOther |= number > 0 && number != now;
                    members[name] = SecretReference.Create(now);
                }
                else if (inner is not null && !SecretReference.IsMark(old)) problems.Add(new SettingProblem(own, missing));
            }
        }
    }

    /// <summary>Copies checked values for the start of the service, the only time when a text takes the place of its number.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values. They are not changed.</param>
    /// <param name="getText">Gets the text of a number.</param>
    internal static JsonObject RevealSecrets(SettingsSchema schema, JsonObject values, Func<int, string> getText)
    {
        JsonObject result = values.DeepClone().AsObject();
        foreach (SecretPlace place in FindSecrets(schema, result))
        {
            if (place.Number is > 0 and var number) place.Value = JsonValue.Create(getText(number));
        }
        return result;
    }
}
