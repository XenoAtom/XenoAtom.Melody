// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>
/// A group of settings as its service declares it. The build writes it from a record as a JSON Schema, which is in <c>service.json</c>.
/// </summary>
/// <remarks>
/// This is no complete reader of JSON Schema. It knows what the source generator writes and refuses everything else, because a rule that nobody checks would look as if it counted.
/// So a machine also refuses a package with settings that only a newer version of Melody understands.
/// </remarks>
internal sealed class SettingsSchema
{
    /// <summary>The greatest size of a schema in bytes, without white space. As a text in a message of 64 KiB it needs escapes.</summary>
    internal const int MaxBytes = 32 * 1024;

    /// <summary>How many records, dictionaries and lists can be inside of each other, with the group.</summary>
    internal const int MaxLevels = 6;

    private const string Draft = "http://json-schema.org/draft-07/schema#";

    // XenoAtom.JsonRpc marks its own schemas with this keyword.
    private const string Marker = "x-jsonrpc-schema";

    // The mark of its attribute [ReplacedBy]
    private const string Deprecated = "deprecated", ReplacedBy = "x-replaced-by";

    // The marks of a password: the type Secret has the first two, and the attribute [BelongsTo] the third one.
    private const string WriteOnly = "writeOnly", IsSecret = "x-secret", BelongsTo = "x-belongs-to";

    private SettingsSchema(string name, SettingRisk risk, bool isLive, SettingNode root)
    {
        Name = name;
        Risk = risk;
        IsLive = isLive;
        Root = root;
    }

    /// <summary>Gets the name of the group, such as <c>melody.network</c>.</summary>
    internal string Name { get; }

    /// <summary>Gets what the group is for.</summary>
    internal string Description => Root.Description;

    /// <summary>Gets what a change can break.</summary>
    internal SettingRisk Risk { get; }

    /// <summary>Gets whether the service can use other values while it runs. Without this, it starts again.</summary>
    internal bool IsLive { get; }

    /// <summary>Gets the settings.</summary>
    internal SettingNode Root { get; }

    /// <summary>Reads a schema.</summary>
    /// <param name="schema">The schema. The result does not need its document any more.</param>
    /// <exception cref="InvalidDataException">It is not possible, or this version of Melody does not know a part of it. The message is a part of a sentence, such as "'servers' has no description".</exception>
    internal static SettingsSchema Parse(JsonElement schema)
    {
        try
        {
            if (GetSize(schema) is var size and > MaxBytes) throw new InvalidDataException($"it has {size} bytes, and at most {MaxBytes} are possible");
            Keywords keywords = Keywords.Read(schema, "the group", "$schema", "title", Marker, "description", "type", "properties", "additionalProperties", "x-risk", "x-live");
            if (keywords.GetText("$schema") != Draft || keywords.Get(Marker).ValueKind != JsonValueKind.True) throw keywords.Fail("does not have the schema of a record");
            string name = keywords.GetText("title");
            if (!ServiceName.IsValid(name)) throw keywords.Fail($"has the name '{name}'. It needs {ServiceName.Rule}");

            var risk = SettingRisk.None;
            if (keywords.Find("x-risk") is not null) risk = keywords.GetEnum<SettingRisk>("x-risk");

            // The build writes the keyword only when a group is live.
            bool isLive = keywords.Find("x-live") is { } live && (live.ValueKind == JsonValueKind.True ? true : throw keywords.Fail("has an 'x-live' that is not true"));
            SettingNode root = ReadRecord(keywords, string.Empty, level: 1);
            VerifyReplacements(root);
            if (risk == SettingRisk.WeakensSecurity && HasSecret(root))
                throw keywords.Fail($"has a password and the risk {nameof(SettingRisk.WeakensSecurity)}. A person has to allow each change of such a group after a question, and a question never has a password, so nobody could set it");
            return new SettingsSchema(name, risk, isLive, root);
        }
        catch (InvalidOperationException exception)
        {
            // A text with half of a character
            throw new InvalidDataException($"it has a text that cannot be read: {exception.Message}", exception);
        }
    }

    /// <summary>Gets the size of JSON without white space.</summary>
    internal static int GetSize(JsonElement element) => WriteBytes(element).Length;

    /// <summary>Writes a schema without white space, so it has at most <see cref="MaxBytes"/>.</summary>
    internal static string Write(JsonElement schema) => Encoding.UTF8.GetString(WriteBytes(schema));

    private static byte[] WriteBytes(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) element.WriteTo(writer);
        return stream.ToArray();
    }

    /// <param name="keywords">The keywords of the record.</param>
    /// <param name="path">The names that lead to it.</param>
    /// <param name="level">How many records, dictionaries and lists there are down to this one.</param>
    private static SettingNode ReadRecord(Keywords keywords, string path, int level)
    {
        if (keywords.GetText("type") != "object") throw keywords.Fail("is not an object");
        if (keywords.Get("additionalProperties").ValueKind != JsonValueKind.False) throw keywords.Fail("must refuse what it does not know");
        string[] required = keywords.Find("required") is null ? [] : keywords.GetTexts("required");
        JsonElement properties = keywords.Get("properties");
        if (properties.ValueKind != JsonValueKind.Object) throw keywords.Fail("has no members");

        var members = new List<SettingMember>();
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            string name = property.Name;
            if (!SettingPath.IsName(name)) throw keywords.Fail($"has the member '{name}'. A name has {SettingPath.NameRule}");
            if (name == SecretReference.Name) throw keywords.Fail($"has the member '{name}'. This name stands for a password");
            if (members.Exists(member => member.Name == name)) throw keywords.Fail($"has the member '{name}' twice");
            members.Add(ReadMember(property.Value, SettingPath.Append(path, name), name, required.Contains(name), level));
        }
        if (Array.Find(required, name => !members.Exists(member => member.Name == name)) is { } missing) throw keywords.Fail($"requires '{missing}', which it does not have");
        VerifySecrets(members, path);
        return new SettingNode(SettingShape.Record, keywords.GetDescription()) { Members = [.. members] };
    }

    /// <summary>Checks what the passwords of a record belong to.</summary>
    private static void VerifySecrets(List<SettingMember> members, string path)
    {
        foreach (SettingMember secret in members)
        {
            string subject = $"'{SettingPath.Append(path, secret.Name)}' belongs to";
            foreach (string name in secret.BelongsTo)
            {
                if (name == secret.Name) throw new InvalidDataException($"{subject} itself");
                if (members.Find(member => member.Name == name) is not { } other) throw new InvalidDataException($"{subject} '{name}', which is not beside it");
                if (other.Type.Shape == SettingShape.Secret) throw new InvalidDataException($"{subject} '{name}', which is a password too");
                if (other.Type.Shape == SettingShape.Dictionary) throw new InvalidDataException($"{subject} '{name}', which has entries");

                // Only the service can convert an old value, so System would not know what the password is for.
                if (other.ReplacedBy is not null || members.Exists(member => member.ReplacedBy == name)) throw new InvalidDataException($"{subject} '{name}', which is replaced or replaces another one");
            }
        }
    }

    /// <summary>Checks which settings are replaced. The build of the service does this too, but a package can come from somewhere else.</summary>
    private static void VerifyReplacements(SettingNode root)
    {
        foreach (SettingMember member in root.Members)
        {
            if (member.ReplacedBy is not { } name) continue;
            string subject = $"'{member.Name}' is replaced by";
            if (name == member.Name) throw new InvalidDataException($"{subject} itself");
            if (root.Find(name) is not { } replacement) throw new InvalidDataException($"{subject} '{name}', which the group does not have");
            if (replacement.ReplacedBy is not null) throw new InvalidDataException($"{subject} '{name}', which is replaced too");

            // A conversion would need the text, and the newer setting would get the right to a password by its name alone.
            if (HasSecret(member.Type) || HasSecret(replacement.Type)) throw new InvalidDataException($"{subject} '{name}', and one of them has a password. A person has to enter it again, so only a new setting without this mark is possible");
        }
    }

    /// <summary>Gets whether a value is a password, or has one in an entry.</summary>
    internal static bool HasSecret(SettingNode type) => type.Shape == SettingShape.Secret || (type.Element is { } element && HasSecret(element)) || Array.Exists(type.Members, static member => HasSecret(member.Type));

    private static SettingMember ReadMember(JsonElement schema, string path, string name, bool isRequired, int level)
    {
        SettingNode type = ReadValue(schema, path, level, isMember: true);
        JsonElement? value = schema.TryGetProperty("default", out JsonElement found) ? found.Clone() : null;

        // System drops a password that does not fit any more. And nobody else than a person sets one, so the message does not repeat what is there.
        if (type.Shape == SettingShape.Secret && (isRequired || !type.CanBeNull || value is not { ValueKind: JsonValueKind.Null })) throw new InvalidDataException($"'{path}' is a password, so it cannot be required, and its default value can only be null");
        if (isRequired == value is not null) throw new InvalidDataException($"'{path}' {(isRequired ? "is required and has a default value" : "has no default value")}");
        if (value is { } json)
        {
            if (json.ValueKind == JsonValueKind.Array && json.GetArrayLength() > 0) throw new InvalidDataException($"the default value of '{path}' must be an empty list");
            if (json.ValueKind == JsonValueKind.Object && json.EnumerateObject().Any()) throw new InvalidDataException($"the default value of '{path}' must be an empty dictionary");
            var problems = new List<SettingProblem>();
            if (!SettingsChecker.TryRead(type, json, path, problems, out JsonNode? usual)) throw new InvalidDataException($"the default value of '{path}' is not possible. {problems[0].Text}");

            // System writes each other value like this, so a service sees only one spelling.
            if (json.ValueKind == JsonValueKind.String && json.GetString() != usual!.GetValue<string>()) throw new InvalidDataException($"the default value of '{path}' has another spelling than the usual one: {usual.ToJsonString()}");
        }
        return new SettingMember(name, type, value) { ReplacedBy = ReadReplacement(schema, path), BelongsTo = ReadBelongsTo(schema, path) };
    }

    /// <summary>Reads what a password belongs to. Only <see cref="ReadValue"/> knows whether the keyword can be there, and only <see cref="VerifySecrets"/> knows the other members.</summary>
    private static string[] ReadBelongsTo(JsonElement schema, string path)
    {
        if (!schema.TryGetProperty(BelongsTo, out JsonElement value)) return [];
        string[] names = value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(static item => item.ValueKind == JsonValueKind.String) ? [.. value.EnumerateArray().Select(static item => item.GetString()!)] : [];
        return names.Length > 0 && names.Distinct(StringComparer.Ordinal).Count() == names.Length ? names : throw new InvalidDataException($"'{path}' has a '{BelongsTo}' that is not a list of different names");
    }

    /// <summary>Reads the mark of a setting that a newer one replaces. Only <see cref="ReadValue"/> knows whether it can be there.</summary>
    private static string? ReadReplacement(JsonElement schema, string path)
    {
        bool isDeprecated = schema.TryGetProperty(Deprecated, out JsonElement deprecated);
        if (isDeprecated != schema.TryGetProperty(ReplacedBy, out JsonElement name)) throw new InvalidDataException($"'{path}' has only one of '{Deprecated}' and '{ReplacedBy}'");
        if (!isDeprecated) return null;
        if (deprecated.ValueKind != JsonValueKind.True) throw new InvalidDataException($"'{path}' has a '{Deprecated}' that is not true");
        return name.ValueKind == JsonValueKind.String ? name.GetString() : throw new InvalidDataException($"'{path}' has a '{ReplacedBy}' that is not a text");
    }

    private static SettingNode ReadValue(JsonElement schema, string path, int level, bool isMember)
    {
        string subject = isMember ? $"'{path}'" : $"a value of '{path}'";
        string type = Keywords.GetType(schema, subject, out bool canBeNull);
        bool isChoice = type == "string" && schema.TryGetProperty("enum", out _);
        bool isSecret = type == "string" && (schema.TryGetProperty(IsSecret, out _) || schema.TryGetProperty(WriteOnly, out _));
        string[] known = type switch
        {
            "boolean" => [],
            "integer" or "number" => ["format", "minimum", "maximum"],
            "string" when isSecret => ["minLength", "maxLength", WriteOnly, IsSecret, BelongsTo],
            "string" => isChoice ? ["enum", "x-enum-descriptions"] : ["minLength", "maxLength", "x-format"],
            "array" when isMember => ["items", "maxItems"],
            "object" when isMember => ["additionalProperties", "maxProperties", "x-key-format"],
            _ => throw new InvalidDataException($"{subject} has the type '{type}', which is not possible there"),
        };
        string[] common = !isMember ? ["type"] : level > 1 ? ["type", "description", "default"] : ["type", "description", "default", Deprecated, ReplacedBy];
        Keywords keywords = Keywords.Read(schema, subject, [.. common, .. known]);
        string description = isMember ? keywords.GetDescription() : string.Empty;
        switch (type)
        {
            case "boolean":
                return new SettingNode(SettingShape.Boolean, description) { CanBeNull = canBeNull };

            case "integer" or "number":
                return ReadNumber(keywords, type == "integer" ? SettingShape.Integer : SettingShape.Number, description, canBeNull);

            case "string" when isSecret:
                if (keywords.Get(WriteOnly).ValueKind != JsonValueKind.True || keywords.Get(IsSecret).ValueKind != JsonValueKind.True) throw keywords.Fail($"has a '{WriteOnly}' or a '{IsSecret}' that is not true");

                // A list is replaced as a whole, so nobody could say which of its passwords stays.
                if (!isMember) throw keywords.Fail("is a password, which a list cannot have. Use a dictionary whose entries have one");
                (int? shortest, int? longest) = GetLengths();
                return new SettingNode(SettingShape.Secret, description) { CanBeNull = canBeNull, MinLength = shortest, MaxLength = longest };

            case "string" when isChoice:
                return new SettingNode(SettingShape.Choice, description) { CanBeNull = canBeNull, Choices = ReadChoices(keywords, canBeNull) };

            case "string":
                (int? minLength, int? maxLength) = GetLengths();
                return new SettingNode(SettingShape.Text, description) { CanBeNull = canBeNull, MinLength = minLength, MaxLength = maxLength, Format = keywords.FindEnum<TextFormat>("x-format") };
        }

        if (canBeNull) throw keywords.Fail("is a list or a dictionary that can be null");
        bool isList = type == "array";
        int last = isList ? level + 1 : level + 2; // The dictionary and its records
        if (last > MaxLevels) throw keywords.Fail($"reaches the level {last}, and at most {MaxLevels} records, dictionaries and lists can be inside of each other");
        if (isList) return new SettingNode(SettingShape.List, description) { MaxCount = keywords.GetCount("maxItems"), Element = ReadValue(keywords.Get("items"), path, last, isMember: false) };

        Keywords entry = Keywords.Read(keywords.Get("additionalProperties"), $"an entry of '{path}'", "description", "type", "properties", "required", "additionalProperties");
        return new SettingNode(SettingShape.Dictionary, description)
        {
            MaxCount = keywords.GetCount("maxProperties"),
            KeyFormat = keywords.FindEnum<TextFormat>("x-key-format"),
            Element = ReadRecord(entry, $"{path}/*", last),
        };

        (int? Shortest, int? Longest) GetLengths()
        {
            (int? shortest, int? longest) = (keywords.GetCount("minLength"), keywords.GetCount("maxLength"));
            return shortest > longest ? throw keywords.Fail("has a minimum length above the maximum") : (shortest, longest);
        }
    }

    private static SettingNode ReadNumber(Keywords keywords, SettingShape shape, string description, bool canBeNull)
    {
        string format = keywords.GetText("format");
        bool isKnown = shape == SettingShape.Integer
            ? format is SettingNode.SByte or SettingNode.Byte or SettingNode.Int16 or SettingNode.UInt16 or SettingNode.Int32 or SettingNode.UInt32 or SettingNode.Int64 or SettingNode.UInt64
            : format is SettingNode.Single or SettingNode.Double or SettingNode.Decimal;
        if (!isKnown) throw keywords.Fail($"has the format '{format}', which this version of Melody does not know");
        (JsonElement? minimum, JsonElement? maximum) = (keywords.Find("minimum")?.Clone(), keywords.Find("maximum")?.Clone());
        var limits = new SettingNode(shape, description) { CanBeNull = canBeNull, NumberFormat = format, Minimum = minimum, Maximum = maximum };
        foreach (JsonElement? limit in new[] { minimum, maximum })
        {
            if (limit is { } number && !SettingsChecker.FitsType(limits, number)) throw keywords.Fail("has a limit that its type cannot have");
        }
        if (minimum is { } first && maximum is { } second && SettingsChecker.Compare(limits, first, second) > 0) throw keywords.Fail("has a minimum above the maximum");
        return limits;
    }

    private static SettingChoice[] ReadChoices(Keywords keywords, bool canBeNull)
    {
        JsonElement[] items = keywords.GetItems("enum");
        if (items.Any(static item => item.ValueKind == JsonValueKind.Null) != canBeNull) throw keywords.Fail("has a type and values that do not agree about null");
        string[] names = [.. items.Where(static item => item.ValueKind != JsonValueKind.Null).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw keywords.Fail("has a value that is not a text"))];
        if (names.Length == 0 || names.Length != names.Distinct(StringComparer.Ordinal).Count() || items.Length > names.Length + 1) throw keywords.Fail("has no values, or one of them twice");
        Keywords descriptions = Keywords.Read(keywords.Get("x-enum-descriptions"), keywords.Subject, names);
        return [.. names.Select(name => new SettingChoice(name, descriptions.GetDescription(name)))];
    }

    /// <summary>The keywords of a part of the schema.</summary>
    private sealed class Keywords
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

        private Keywords(string subject) => Subject = subject;

        /// <summary>Gets what the keywords describe, for error messages.</summary>
        internal string Subject { get; }

        /// <exception cref="InvalidDataException">There is another keyword than the known ones, or one of them twice.</exception>
        internal static Keywords Read(JsonElement schema, string subject, params string[] known)
        {
            var keywords = new Keywords(subject);
            if (schema.ValueKind != JsonValueKind.Object) throw keywords.Fail("is not an object");
            foreach (JsonProperty property in schema.EnumerateObject())
            {
                string name = property.Name;
                if (Array.IndexOf(known, name) < 0) throw keywords.Fail($"has '{name}', which this version of Melody does not know there");
                if (keywords._values.ContainsKey(name)) throw keywords.Fail($"has '{name}' twice");
                keywords._values.Add(name, property.Value);
            }
            return keywords;
        }

        /// <summary>Gets the type of a value, which is a text, or a list of a text and "null".</summary>
        internal static string GetType(JsonElement schema, string subject, out bool canBeNull)
        {
            canBeNull = false;
            if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out JsonElement type))
            {
                if (type.ValueKind == JsonValueKind.String) return type.GetString()!;
                canBeNull = true;
                if (type.ValueKind == JsonValueKind.Array && type.GetArrayLength() == 2 && type[0].ValueKind == JsonValueKind.String && type[1].ValueKind == JsonValueKind.String && type[1].GetString() == "null") return type[0].GetString()!;
            }
            throw new InvalidDataException($"{subject} has no type that this version of Melody knows");
        }

        internal InvalidDataException Fail(string problem) => new($"{Subject} {problem}");

        internal JsonElement? Find(string name) => _values.TryGetValue(name, out JsonElement value) ? value : null;

        internal JsonElement Get(string name) => Find(name) ?? throw Fail($"has no '{name}'");

        internal string GetText(string name) => Get(name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : throw Fail($"has a '{name}' that is not a text");

        internal string GetDescription(string name = "description") => GetText(name) is var text && !string.IsNullOrWhiteSpace(text) ? text : throw Fail("has no description");

        internal JsonElement[] GetItems(string name) => Get(name) is { ValueKind: JsonValueKind.Array } value ? [.. value.EnumerateArray()] : throw Fail($"has a '{name}' that is not a list");

        internal string[] GetTexts(string name) => [.. GetItems(name).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Fail($"has a value in '{name}' that is not a text"))];

        internal int? GetCount(string name)
        {
            if (Find(name) is not { } value) return null;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0 ? count : throw Fail($"has a '{name}' that is not possible");
        }

        internal T? FindEnum<T>(string name) where T : struct, Enum => Find(name) is null ? null : GetEnum<T>(name);

        /// <summary>Gets a value of an enum by its name. Its number is no name.</summary>
        internal T GetEnum<T>(string name) where T : struct, Enum
        {
            string text = GetText(name);
            return text.Length > 0 && char.IsLetter(text[0]) && Enum.TryParse(text, out T value) && value.ToString() == text ? value : throw Fail($"has '{text}' for '{name}', which this version of Melody does not know");
        }
    }
}
