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
    /// <param name="values">The record with the values, or <see langword="null"/> for <see cref="Record"/>. An entry has all of them itself. For a setting, this has to be what counts, and not only what one source sets.</param>
    /// <returns>A JSON object.</returns>
    internal string GetBinding(JsonObject? values = null) => new JsonObject(Member.BelongsTo.Order(StringComparer.Ordinal).Select(name =>
        KeyValuePair.Create(name, (values ?? Record).TryGetPropertyValue(name, out JsonNode? value) ? value?.DeepClone() : SettingsLayers.ToNode(Type.Find(name)!.Default)))).ToJsonString();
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
            if (place.Number > 0) place.Value = SecretReference.CreateMark(isUsable?.Invoke(place) ?? true);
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

    /// <summary>Finds out whether something from outside of System has the form that only the file of System has.</summary>
    internal static bool HasSecretNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => (SecretReference.TryRead(value, out int number, out _) && number > 0) || value.EnumerateObject().Any(static member => HasSecretNumber(member.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasSecretNumber),
        _ => false,
    };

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
