// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Checks values against the <see cref="SettingsSchema"/> of their group, and writes each text in its usual spelling.
/// </summary>
/// <remarks>What passes here can be read into the record of the service. Its own <c>Check</c> can still refuse it.</remarks>
internal static class SettingsChecker
{
    /// <summary>The greatest size of the values of a group in bytes, without white space. They travel in messages of 64 KiB, with other things.</summary>
    internal const int MaxBytes = 48 * 1024;

    /// <summary>The greatest number of characters of a password.</summary>
    internal const int MaxSecretLength = 1024;

    // A name that nobody declared can have any length.
    private const int MaxShownNameLength = 40;

    /// <summary>Reads the values of a group.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">An object with the values.</param>
    /// <param name="isLayer">Whether these are the values of one layer, such as the ones of the machine. There, an entry can be <see langword="null"/>, which hides the one of the layer below, and only all layers together have a greatest number of entries.</param>
    /// <param name="problems">Gets what is wrong. The paths are in the usual spelling.</param>
    /// <returns>The values that are right. What is wrong is left out: a whole setting, or a whole entry of a dictionary.</returns>
    internal static JsonObject Read(SettingsSchema schema, JsonElement values, bool isLayer, List<SettingProblem> problems)
    {
        var result = new JsonObject();
        foreach ((string name, JsonElement value) in ReadMembers(values, string.Empty, keyFormat: null, problems))
        {
            string path = SettingPath.Append(string.Empty, name);
            if (schema.Root.Find(name) is not { } member) AddUnknown(string.Empty, name, "There is no such setting.", problems);
            else if (member.Type.Shape == SettingShape.Dictionary && value.ValueKind == JsonValueKind.Object)
            {
                // An explicitly empty dictionary names the setting, even though it contributes no entries to the merge.
                if (ReadEntries(member.Type, value, path, isLayer, problems, isTopLevel: true) is { } entries && (entries.Count > 0 || !value.EnumerateObject().Any())) result.Add(name, entries);
            }
            else if (TryRead(member.Type, value, path, problems, out JsonNode? node)) result.Add(name, node);
        }

        if (GetSize(result) is var size and > MaxBytes)
        {
            problems.Add(new SettingProblem(string.Empty, string.Format(CultureInfo.InvariantCulture, "The values have {0} bytes, and at most {1} are possible.", size, MaxBytes)));
            return [];
        }
        return result;
    }

    /// <summary>Gets the size of values as JSON without white space.</summary>
    internal static int GetSize(JsonNode values) => System.Text.Encoding.UTF8.GetByteCount(values.ToJsonString());

    /// <summary>Gets the size of values as a text in a message, where each quotation mark is an escape.</summary>
    internal static int GetSizeInMessage(JsonNode values) => JsonEncodedText.Encode(values.ToJsonString()).EncodedUtf8Bytes.Length;

    /// <summary>Counts the groups as they travel in StartInfo: an object whose values are JSON texts.</summary>
    internal static int GetMessageSize(IEnumerable<(string Name, string Values)> groups)
    {
        var settings = new JsonObject();
        foreach ((string name, string values) in groups) settings.Add(name, JsonValue.Create(values));
        return GetSize(settings);
    }

    /// <summary>Reads one value, or a complete entry of a dictionary.</summary>
    /// <param name="type">What it can be.</param>
    /// <param name="value">The value.</param>
    /// <param name="path">Its path, for the problems.</param>
    /// <param name="problems">Gets what is wrong.</param>
    /// <param name="result">The value in its usual spelling. It is <see langword="null"/> for a null of JSON too.</param>
    /// <param name="isLayer">Whether the record can have removals in a nested dictionary.</param>
    /// <returns><see langword="true"/> if nothing is wrong.</returns>
    internal static bool TryRead(SettingNode type, JsonElement value, string path, List<SettingProblem> problems, out JsonNode? result, bool isLayer = false)
    {
        result = null;
        if (value.ValueKind == JsonValueKind.Null && type.CanBeNull) return true;
        int count = problems.Count;
        switch (type.Shape)
        {
            case SettingShape.Boolean:
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) result = JsonValue.Create(value.GetBoolean());
                else Add("This must be true or false.");
                break;

            case SettingShape.Integer or SettingShape.Number:
                if (!FitsType(type, value) || (type.Minimum is { } minimum && Compare(type, value, minimum) < 0) || (type.Maximum is { } maximum && Compare(type, value, maximum) > 0))
                    Add($"This must be a {(type.Shape == SettingShape.Integer ? "whole number" : "number")}{DescribeLimits(type)}.");
                else result = JsonValue.Create(value.Clone());
                break;

            case SettingShape.Text or SettingShape.Choice:
                result = GetText(value) is { } text ? ReadText(type, text, Add) : null;
                if (result is null && problems.Count == count) Add("This must be a text.");
                break;

            case SettingShape.Secret:
                if (SecretReference.TryRead(value, out int number, out bool isUsable)) result = number > 0 ? SecretReference.Create(number) : SecretReference.CreateMark(isUsable);
                else Add("This is a password. Its text cannot be here: only the method for passwords accepts it, for example with 'melody settings set'.");
                break;

            case SettingShape.List:
                result = ReadList(type, value, path, problems);
                break;

            case SettingShape.Dictionary:
                result = value.ValueKind == JsonValueKind.Object ? ReadEntries(type, value, path, isLayer, problems, isTopLevel: false) : null;
                if (result is null && problems.Count == count) Add("This must be an object with an entry for each key. It cannot be null.");
                break;

            case SettingShape.Record:
                result = ReadRecord(type, value, path, problems, isLayer);
                break;
        }
        return problems.Count == count;

        void Add(string text) => problems.Add(new SettingProblem(path, text));
    }

    /// <summary>Gets whether the type in C# can have a number, without the limits of the setting.</summary>
    internal static bool FitsType(SettingNode type, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number) return false;
        return type.NumberFormat switch
        {
            SettingNode.SByte => value.TryGetSByte(out _),
            SettingNode.Byte => value.TryGetByte(out _),
            SettingNode.Int16 => value.TryGetInt16(out _),
            SettingNode.UInt16 => value.TryGetUInt16(out _),
            SettingNode.Int32 => value.TryGetInt32(out _),
            SettingNode.UInt32 => value.TryGetUInt32(out _),
            SettingNode.Int64 => value.TryGetInt64(out _),
            SettingNode.UInt64 => value.TryGetUInt64(out _),
            SettingNode.Decimal => value.TryGetDecimal(out _),
            SettingNode.Single => value.TryGetDouble(out double number) && !float.IsInfinity((float)number),
            _ => value.TryGetDouble(out double number) && !double.IsInfinity(number),
        };
    }

    /// <summary>Compares two numbers that the type can have.</summary>
    internal static int Compare(SettingNode type, JsonElement first, JsonElement second) =>
        type.NumberFormat is SettingNode.Single or SettingNode.Double ? first.GetDouble().CompareTo(second.GetDouble()) : first.GetDecimal().CompareTo(second.GetDecimal());

    /// <summary>Gets the usual spelling of a key.</summary>
    /// <returns>The key, or <see langword="null"/> if the dictionary cannot have it.</returns>
    internal static string? NormalizeKey(SettingNode dictionary, string key)
    {
        if (!SettingPath.IsName(key)) return null;
        return dictionary.KeyFormat is not { } format ? key : TextFormats.TryNormalize(format, key, out string normalized) ? normalized : null;
    }

    /// <summary>Says which keys a dictionary can have, for error messages.</summary>
    internal static string DescribeKey(SettingNode dictionary) => dictionary.KeyFormat is { } format ? $"The key must be {TextFormats.Describe(format)}." : $"A key has {SettingPath.NameRule}.";

    /// <summary>Says how long a text can be, or nothing when it has no limit.</summary>
    internal static string DescribeLength(SettingNode type) => string.Format(CultureInfo.InvariantCulture, (type.MinLength, type.MaxLength) switch
    {
        (null, null) => string.Empty,
        (null, _) => "at most {1} characters",
        (_, null) => "at least {0} characters",
        _ => "{0} to {1} characters",
    }, type.MinLength, type.MaxLength);

    /// <summary>Says which numbers are possible, as the end of a sentence, or nothing when there is no limit.</summary>
    internal static string DescribeLimits(SettingNode type) => (type.Minimum, type.Maximum) switch
    {
        ({ } minimum, { } maximum) => $" from {minimum.GetRawText()} to {maximum.GetRawText()}",
        ({ } minimum, null) => $", at least {minimum.GetRawText()}",
        (null, { } maximum) => $", at most {maximum.GetRawText()}",
        _ => string.Empty,
    };

    /// <summary>Checks the text of a password.</summary>
    /// <param name="type">The setting, or <see langword="null"/> when reading a file without its schema.</param>
    /// <param name="text">The text.</param>
    /// <returns>What is wrong, in a sentence that does not repeat the text or tell its length, or <see langword="null"/>.</returns>
    internal static string? FindSecretProblem(SettingNode? type, ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsControl(text[i])) return "A password cannot have a control character.";
            if (!char.IsSurrogate(text[i])) continue;
            if (i + 1 == text.Length || !char.IsSurrogatePair(text[i], text[i + 1])) return "A password cannot have half of a character.";
            i++;
        }
        if (text.Length == 0) return "A password cannot be empty. Set it to null when there is none.";
        int length = CountCharacters(text);
        if (type is not null && (length < type.MinLength || length > type.MaxLength)) return $"This password must have {DescribeLength(type)}.";
        return length > MaxSecretLength ? string.Format(CultureInfo.InvariantCulture, "A password can have at most {0} characters.", MaxSecretLength) : null;
    }

    private static JsonNode? ReadText(SettingNode type, string text, Action<string> add)
    {
        if (type.Shape == SettingShape.Choice)
        {
            if (Array.Exists(type.Choices, choice => choice.Name == text)) return JsonValue.Create(text);
            add($"This must be one of: {string.Join(", ", type.Choices.Select(static choice => choice.Name))}.");
            return null;
        }

        string value = text;
        if (type.Format is { } format && !TextFormats.TryNormalize(format, text, out value))
        {
            add($"This must be {TextFormats.Describe(format)}.");
            return null;
        }

        int length = CountCharacters(value);
        if (length < type.MinLength || length > type.MaxLength)
        {
            add($"This must have {DescribeLength(type)}.");
            return null;
        }
        return JsonValue.Create(value);
    }

    private static JsonArray? ReadList(SettingNode type, JsonElement value, string path, List<SettingProblem> problems)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            problems.Add(new SettingProblem(path, "This must be a list. An empty one is []."));
            return null;
        }
        if (value.GetArrayLength() > type.MaxCount)
        {
            problems.Add(new SettingProblem(path, string.Format(CultureInfo.InvariantCulture, "This can have at most {0} values.", type.MaxCount)));
            return null;
        }

        var list = new JsonArray();
        int position = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            position++;
            var found = new List<SettingProblem>();
            if (TryRead(type.Element!, item, path, found, out JsonNode? node)) list.Add(node);
            else problems.AddRange(found.Select(problem => problem with { Text = string.Format(CultureInfo.InvariantCulture, "Value {0} of the list is wrong. {1}", position, problem.Text) }));
        }
        return list;
    }

    /// <summary>Reads the entries of a dictionary. A wrong one is left out.</summary>
    /// <returns>The entries, or <see langword="null"/> when there are too many.</returns>
    private static JsonObject? ReadEntries(SettingNode type, JsonElement value, string path, bool isLayer, List<SettingProblem> problems, bool isTopLevel)
    {
        var entries = new JsonObject();
        foreach ((string key, JsonElement entry) in ReadMembers(value, path, type, problems))
        {
            if (isLayer && entry.ValueKind == JsonValueKind.Null)
            {
                // Only a top-level dictionary merges entries from different layers. A nested removal is complete here.
                if (isTopLevel) entries.Add(key, null);
            }
            else if (TryRead(type.Element!, entry, SettingPath.Append(path, key), problems, out JsonNode? node, isLayer)) entries.Add(key, node);
        }
        if ((isLayer && isTopLevel) || !(entries.Count > type.MaxCount)) return entries;
        problems.Add(new SettingProblem(path, string.Format(CultureInfo.InvariantCulture, "This can have at most {0} entries.", type.MaxCount)));
        return null;
    }

    private static JsonObject? ReadRecord(SettingNode type, JsonElement value, string path, List<SettingProblem> problems, bool isLayer)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new SettingProblem(path, "This must be an object with the members of the entry."));
            return null;
        }

        var record = new JsonObject();
        foreach ((string name, JsonElement member) in ReadMembers(value, path, keyFormat: null, problems))
        {
            if (type.Find(name) is not { } known) AddUnknown(path, name, "An entry has no such member.", problems);
            else if (TryRead(known.Type, member, SettingPath.Append(path, name), problems, out JsonNode? node, isLayer)) record.Add(name, node);
        }
        foreach (SettingMember missing in type.Members.Where(member => member.IsRequired && !value.TryGetProperty(member.Name, out _)))
            problems.Add(new SettingProblem(SettingPath.Append(path, missing.Name), "This is missing. Each entry needs it."));
        return record;
    }

    /// <summary>Reads the names of an object. One that is there twice is left out completely, because nobody knows which one counts.</summary>
    /// <param name="value">The object.</param>
    /// <param name="path">Its path.</param>
    /// <param name="keyFormat">The dictionary whose keys these are, or <see langword="null"/> for the members of a record.</param>
    /// <param name="problems">Gets what is wrong.</param>
    private static List<(string Name, JsonElement Value)> ReadMembers(JsonElement value, string path, SettingNode? keyFormat, List<SettingProblem> problems)
    {
        var members = new List<(string Name, JsonElement Value)>();
        if (value.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new SettingProblem(path, "The values must be an object."));
            return members;
        }

        var twice = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            string? name = GetName(property);
            if (name is not null && keyFormat is not null)
            {
                if (NormalizeKey(keyFormat, name) is not { } key)
                {
                    AddUnknown(path, name, DescribeKey(keyFormat), problems);
                    continue;
                }
                name = key;
            }

            if (name is null) problems.Add(new SettingProblem(path, "This has a name that cannot be read."));
            else if (names.Add(name)) members.Add((name, property.Value));
            else if (twice.Add(name)) AddUnknown(path, name, "This is there twice.", problems);
        }
        members.RemoveAll(member => twice.Contains(member.Name));
        return members;
    }

    /// <summary>Adds a problem with a name that can have any length and any character.</summary>
    private static void AddUnknown(string path, string name, string text, List<SettingProblem> problems)
    {
        if (!SettingPath.IsName(name))
        {
            string shown = new([.. name.Take(MaxShownNameLength).Select(static c => char.IsControl(c) || char.IsSurrogate(c) ? '?' : c)]);
            name = name.Length > MaxShownNameLength ? shown + "…" : shown;
        }
        problems.Add(new SettingProblem(SettingPath.Append(path, name), text));
    }

    // JSON can have half of a character as an escape, and .NET throws for it.
    private static string? GetName(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? GetText(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Counts as JSON Schema does: a character outside of the first 65,536 is one, and not two as in C#.</summary>
    private static int CountCharacters(ReadOnlySpan<char> text)
    {
        int count = text.Length;
        for (int i = 1; i < text.Length; i++)
        {
            if (!char.IsSurrogatePair(text[i - 1], text[i])) continue;
            count--;
            i++;
        }
        return count;
    }
}
