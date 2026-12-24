// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>The values of old settings that a service has to convert, because one newer setting replaces them.</summary>
/// <param name="Name">The newer setting.</param>
/// <param name="Source">The strongest source that has only old settings. The result counts as its value.</param>
/// <param name="Old">The old settings that this source has, for a person: <c>'servers' and 'fallback'</c>.</param>
/// <param name="Values">The old settings up to this source as a JSON object. One that nobody has set is not in it.</param>
/// <param name="Problem">Why nobody can convert them, or <see langword="null"/>.</param>
internal sealed record SettingConversion(string Name, string Source, string Old, string Values, string? Problem);

// Settings with a newer name or another type. A source uses the newer setting or the old ones, never both. A source counts as having a setting when it names it, also when the value is empty or null.
internal static partial class SettingsLayers
{
    /// <summary>Gets the old settings that a newer one replaces.</summary>
    internal static IEnumerable<SettingMember> GetOld(SettingsSchema schema, string name) => schema.Root.Members.Where(member => member.ReplacedBy == name);

    /// <summary>Removes the old settings of a source that also has the newer one. They have no effect, also when the value of the newer one is wrong.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values of the source, as <see cref="SettingsChecker.Read"/> returns them for a layer.</param>
    /// <param name="isNamed">Tells whether the source has a setting, whatever its value is.</param>
    /// <returns>The names of the settings that were removed.</returns>
    internal static string[] RemoveIgnored(SettingsSchema schema, JsonObject values, Func<string, bool> isNamed) =>
        [.. schema.Root.Members.Where(member => member.ReplacedBy is { } name && isNamed(name) && values.Remove(member.Name)).Select(static member => member.Name)];

    /// <summary>Finds the conversion that a setting needs. There is one at most: that of the strongest source with only old settings, whose result replaces the weaker sources as a whole.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="name">The newer setting.</param>
    /// <param name="layers">The sources, the weakest first, after <see cref="RemoveIgnored"/>.</param>
    internal static SettingConversion? FindConversion(SettingsSchema schema, string name, params ReadOnlySpan<SettingsLayer> layers)
    {
        SettingMember[] all = [.. GetOld(schema, name)];
        for (int i = layers.Length - 1; i >= 0 && all.Length > 0; i--)
        {
            JsonObject own = layers[i].Values;
            if (own.ContainsKey(name))
            {
                // Only the entries of a dictionary come from several sources.
                if (schema.Root.Find(name)!.Type.Shape != SettingShape.Dictionary) return null;
                continue;
            }
            string[] old = [.. all.Where(member => own.ContainsKey(member.Name)).Select(static member => $"'{member.Name}'")];
            if (old.Length == 0) continue;

            var values = new JsonObject();
            ReadOnlySpan<SettingsLayer> counting = layers[..(i + 1)];
            foreach (SettingMember member in all)
            {
                if (Find(member.Name, counting) is not { } layer) continue;
                values.Add(member.Name, member.Type.Shape == SettingShape.Dictionary
                    ? new JsonObject(MergeEntries(member.Name, counting).Select(static entry => KeyValuePair.Create(entry.Key, entry.Entry?.DeepClone())))
                    : layer.Values[member.Name]?.DeepClone());
            }

            // All sources together can have too many entries.
            var problems = new List<SettingProblem>();
            SettingsChecker.Read(schema, ToElement(values), isLayer: false, problems);
            return new SettingConversion(name, layers[i].Source, string.Join(" and ", old), values.ToJsonString(), problems.Count > 0 ? problems[0].Text : null);
        }
        return null;
    }

    /// <summary>Reads what a service has made of old settings. The answer can be anything.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="name">The newer setting. Everything else in the answer is ignored.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="value">The value of the newer setting in its usual spelling.</param>
    /// <returns>What is wrong with it, in a sentence without a value or a key, or <see langword="null"/>.</returns>
    internal static string? ReadConverted(SettingsSchema schema, string name, string? answer, out JsonNode? value)
    {
        value = null;
        JsonElement[] found;
        try
        {
            found = Parse(answer) is { ValueKind: JsonValueKind.Object } members ? [.. members.EnumerateObject().Where(member => member.NameEquals(name)).Select(static member => member.Value)] : [];
        }
        catch (InvalidOperationException)
        {
            // A name with half of a character
            found = [];
        }
        if (found.Length != 1) return $"The service has not converted this to '{name}'.";

        var problems = new List<SettingProblem>();
        if (!SettingsChecker.TryRead(schema.Root.Find(name)!.Type, found[0], name, problems, out JsonNode? result)) return $"The service has converted this to something that '{name}' cannot have. {problems[0].Text}";
        if (result is not null && SettingsChecker.GetSizeInMessage(result) > SettingsChecker.MaxBytes) return $"The service has converted this to more than the {SettingsChecker.MaxBytes} bytes that it can get at its start.";
        value = result;
        return null;
    }

    /// <summary>Gets the sources as if each of them had used only newer settings.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="layers">The sources. They are not changed.</param>
    /// <param name="converted">The conversions of <see cref="FindConversion"/> with their results.</param>
    internal static SettingsLayer[] Replace(SettingsSchema schema, IEnumerable<SettingsLayer> layers, IEnumerable<(SettingConversion Conversion, JsonNode? Value)> converted)
    {
        SettingsLayer[] result = [.. layers.Select(static layer => layer with { Values = layer.Values.DeepClone().AsObject() })];
        foreach (SettingMember old in schema.Root.Members.Where(static member => member.ReplacedBy is not null))
        {
            foreach (SettingsLayer layer in result) layer.Values.Remove(old.Name);
        }
        foreach ((SettingConversion conversion, JsonNode? value) in converted)
        {
            foreach (SettingsLayer layer in result)
            {
                layer.Values.Remove(conversion.Name);
                if (layer.Source != conversion.Source) continue;
                layer.Values.Add(conversion.Name, value?.DeepClone());
                break;
            }
        }
        return result;
    }

    /// <summary>Gets whether a source has only old values for a setting.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="overrides">The values of the source as they are stored.</param>
    /// <param name="name">The newer setting.</param>
    internal static bool HasOnlyOld(SettingsSchema schema, JsonObject overrides, string name) => !overrides.ContainsKey(name) && GetOld(schema, name).Any(old => overrides.ContainsKey(old.Name));

    /// <summary>Refuses to change an old setting. Its value stays for the other copy of the system, which can be older.</summary>
    private static string? FindReplacement(SettingsSchema schema, Target target) =>
        schema.Root.Find(target.Names[0])?.ReplacedBy is { } name ? $"'{name}' replaces this setting. Change '{name}' instead." : null;

    /// <summary>Gets the values of a source as if it had used the newer names of its dictionaries, without the empty ones. So two versions of them can be compared entry by entry.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="overrides">The values of the source as they are stored. They are not changed.</param>
    /// <param name="converted">The dictionaries that the service has converted from old settings of this source.</param>
    /// <param name="below">The values that count without this source.</param>
    /// <param name="isPending">Tells whether the conversion to a newer setting is not done yet.</param>
    internal static JsonObject WriteConverted(SettingsSchema schema, JsonObject overrides, JsonObject converted, JsonObject below, Func<string, bool> isPending)
    {
        JsonObject result = overrides.DeepClone().AsObject();
        foreach ((string name, JsonNode? entries) in converted)
        {
            if (HasOnlyOld(schema, result, name)) WriteConverted(result, name, entries!.AsObject(), below);
        }

        // An old setting has no effect beside the newer one, and without entries when the service cannot convert it.
        foreach (SettingMember old in schema.Root.Members)
        {
            if (old.ReplacedBy is { } name && (result.ContainsKey(name) || (schema.Root.Find(name)!.Type.Shape == SettingShape.Dictionary && !isPending(name)))) result.Remove(old.Name);
        }

        // A source adds its entries to those of the others, so an empty dictionary changes nothing. The service can make something of an old one.
        foreach (SettingMember member in schema.Root.Members)
        {
            if (member.ReplacedBy is null && member.Type.Shape == SettingShape.Dictionary && result[member.Name] is null or JsonObject { Count: 0 }) result.Remove(member.Name);
        }
        return result;
    }

    /// <summary>
    /// Writes the converted entries into a source that has only old settings, so that one of them can change. The entries of a weaker source that this hides now are hidden by a <see langword="null"/>
    /// then. So everything else counts as before.
    /// </summary>
    private static void WriteConverted(JsonObject result, string name, JsonObject converted, JsonObject below)
    {
        JsonObject entries = converted.DeepClone().AsObject();
        foreach ((string key, _) in below[name] as JsonObject ?? []) entries.TryAdd(key, null);
        result[name] = entries;
    }

    /// <summary>Removes a setting, and the old ones that it replaces: they would count again at once.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private static string? Reset(SettingsSchema schema, JsonObject result, string name)
    {
        string[] names = [name, .. GetOld(schema, name).Select(static old => old.Name)];
        foreach (string own in names)
        {
            if (FindUnknown(schema.Root.Find(own)!.Type, result[own]) is { } unknown) return WouldLose(unknown);
        }
        foreach (string own in names) result.Remove(own);
        return null;
    }
}
