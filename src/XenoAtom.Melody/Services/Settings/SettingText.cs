// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The value of a setting as a person writes it: <c>true</c>, <c>4.5</c>, <c>LosesScreen</c>, or <c>10.0.0.1,10.0.0.2</c> for a list. The schema decides the type, and every culture has the same result.
/// </summary>
internal static class SettingText
{
    /// <summary>Reads a text. Only its type is checked here, and the rest by <see cref="SettingsChecker"/>.</summary>
    /// <param name="type">What the setting can have.</param>
    /// <param name="text">The text. An empty one is an empty list, or null where the type allows it.</param>
    /// <param name="value">The value, which is <see langword="null"/> for a null of JSON too.</param>
    /// <param name="problem">What is wrong, in a sentence, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if nothing is wrong.</returns>
    internal static bool TryParse(SettingNode type, string text, out JsonNode? value, out string? problem)
    {
        value = null;
        problem = null;
        if (type.Shape is SettingShape.Dictionary or SettingShape.Record)
        {
            problem = type.Shape == SettingShape.Record ? $"This is an entry with several members. Set one of them: {string.Join(", ", type.Members.Select(static member => member.Name))}." : "This has entries. Set a member of one of them, with its key in the path.";
            return false;
        }
        if (type.Shape == SettingShape.List)
        {
            var list = new JsonArray();
            string[] items = string.IsNullOrWhiteSpace(text) ? [] : text.Split(',', StringSplitOptions.TrimEntries);
            foreach (string item in items)
            {
                if (item.Length == 0) problem = "The list has an empty value.";
                else if (TryParse(type.Element!, item, out JsonNode? node, out problem)) list.Add(node);
                if (problem is not null) return false;
            }
            value = list;
            return true;
        }

        if (text.Length == 0 && type.CanBeNull) return true;
        if (type.Shape == SettingShape.Secret)
        {
            problem = "This is a password. Whoever sets it types it at a terminal that does not show it, so leave its text out here.";
            return false;
        }
        value = type.Shape switch
        {
            SettingShape.Text or SettingShape.Choice => JsonValue.Create(text),
            SettingShape.Boolean => text.Trim() switch { "true" => JsonValue.Create(true), "false" => JsonValue.Create(false), _ => null },
            _ => ReadNumber(type, text.Trim()),
        };
        if (value is null) problem = type.Shape switch
        {
            SettingShape.Boolean => "This must be true or false.",
            SettingShape.Integer => "This must be a whole number such as 42.",
            _ => "This must be a number such as 4.5, with a point.",
        };
        return problem is null;
    }

    /// <summary>Writes a value. <see cref="TryParse"/> reads it again, except for a list with a text that has a comma, and for an object: these are written in JSON.</summary>
    internal static string Write(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonArray list when list.All(static item => item is JsonValue && Write(item) is { Length: > 0 } text && !text.Contains(',') && text.Trim() == text) => string.Join(',', list.Select(Write)),
        JsonValue single when single.TryGetValue(out string? text) => text,
        _ => value.ToJsonString(),
    };

    private static JsonNode? ReadNumber(SettingNode type, string text)
    {
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        const NumberStyles real = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        CultureInfo culture = CultureInfo.InvariantCulture;
        return type switch
        {
            { Shape: SettingShape.Integer, NumberFormat: SettingNode.UInt64 } => ulong.TryParse(text, integer, culture, out ulong value) ? JsonValue.Create(value) : null,
            { Shape: SettingShape.Integer } => long.TryParse(text, integer, culture, out long value) ? JsonValue.Create(value) : null,
            { NumberFormat: SettingNode.Decimal } => decimal.TryParse(text, real, culture, out decimal value) ? JsonValue.Create(value) : null,
            _ => double.TryParse(text, real, culture, out double value) && double.IsFinite(value) ? JsonValue.Create(value) : null,
        };
    }
}
