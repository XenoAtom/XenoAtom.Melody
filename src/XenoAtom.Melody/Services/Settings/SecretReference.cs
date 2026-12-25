// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>
/// What stands in the place of a password among the values of a group. The text itself is only in a file of System, and in the message that a service gets at its start.
/// </summary>
/// <remarks>
/// <para><c>{ "$secret": 14 }</c> is the form of the file with the settings: the number says which text belongs there. Only System gives numbers, and only System sees them.</para>
/// <para>Everybody else sees <c>{ "$secret": true }</c>, or <c>{ "$secret": false }</c> when a password was set and cannot be used any more. A setting without a password is <see langword="null"/>.</para>
/// </remarks>
internal static class SecretReference
{
    /// <summary>The only member of the object. No setting can have this name.</summary>
    internal const string Name = "$secret";

    /// <summary>The highest number that a password can have. No machine gets there, but a damaged file can.</summary>
    internal const int MaxNumber = 1_000_000_000;

    /// <summary>Creates the form of the file.</summary>
    /// <param name="number">The number of the text, at least 1.</param>
    internal static JsonObject Create(int number) => new() { [Name] = number };

    /// <summary>Creates the form that everybody can see.</summary>
    /// <param name="isUsable">Whether System has the text.</param>
    internal static JsonObject CreateMark(bool isUsable) => new() { [Name] = isUsable };

    /// <summary>Reads one of the forms.</summary>
    /// <param name="value">The value.</param>
    /// <param name="number">The number, or 0 for a mark.</param>
    /// <param name="isUsable">What a mark says. A number says nothing about it, and gives <see langword="true"/>.</param>
    /// <returns><see langword="false"/> if it is something else, such as a text.</returns>
    internal static bool TryRead(JsonElement value, out int number, out bool isUsable)
    {
        number = 0;
        isUsable = false;
        if (value.ValueKind != JsonValueKind.Object) return false;
        JsonElement content = default;
        int count = 0;
        try
        {
            foreach (JsonProperty member in value.EnumerateObject())
            {
                if (++count > 1 || !member.NameEquals(Name)) return false;
                content = member.Value;
            }
        }
        catch (InvalidOperationException)
        {
            // A name with half of a character
            return false;
        }

        isUsable = content.ValueKind is JsonValueKind.True or JsonValueKind.Number;
        return content.ValueKind is JsonValueKind.True or JsonValueKind.False || (content.ValueKind == JsonValueKind.Number && content.TryGetInt32(out number) && number is > 0 and <= MaxNumber);
    }

    /// <summary>Gets whether a value is the mark of a password that was set and cannot be used any more.</summary>
    internal static bool IsLost(JsonNode? value) => IsMark(value) && value![Name]!.GetValueKind() == JsonValueKind.False;

    /// <summary>Gets whether a value only says that there is a password, without its number.</summary>
    internal static bool IsMark(JsonNode? value) => value is JsonObject { Count: 1 } reference && reference[Name] is JsonValue content && content.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    /// <summary>Puts the texts of passwords back where a value has only marks for them. No password has another place than before.</summary>
    /// <param name="value">The value with marks.</param>
    /// <param name="known">The same value from before, with the texts.</param>
    /// <returns>The value with the texts. A mark without a text stays.</returns>
    internal static JsonNode? RestoreTexts(JsonNode? value, JsonNode? known)
    {
        if (IsMark(value)) return !IsLost(value) && known?.GetValueKind() == JsonValueKind.String ? known.DeepClone() : value!.DeepClone();
        if (value is not JsonObject record) return value?.DeepClone();
        var result = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> member in record) result.Add(member.Key, RestoreTexts(member.Value, (known as JsonObject)?[member.Key]));
        return result;
    }

    /// <summary>Gets the number of a checked value in the form of the file.</summary>
    /// <returns>The number, or 0 when the value is a mark or no reference.</returns>
    internal static int GetNumber(JsonNode? value) => value is JsonObject { Count: 1 } reference && reference[Name] is JsonValue content && content.GetValueKind() == JsonValueKind.Number && content.TryGetValue(out int number)
        && number is > 0 and <= MaxNumber ? number : 0;
}
