// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>The values that one source gives to a group.</summary>
/// <param name="Source">One of the names in <see cref="SettingsLayers"/>.</param>
/// <param name="Values">The values, as <see cref="SettingsChecker.Read"/> returns them for a layer.</param>
internal sealed record SettingsLayer(string Source, JsonObject Values)
{
    /// <summary>Gets the old settings of the source that have no effect, see <see cref="SettingsLayers.RemoveIgnored"/>.</summary>
    internal string[] Ignored { get; init; } = [];
}

/// <summary>A value that counts.</summary>
/// <param name="Path">The setting, or a member of an entry.</param>
/// <param name="Value">The value.</param>
/// <param name="Source">Where it comes from, such as <see cref="SettingsLayers.Machine"/>.</param>
internal sealed record LayeredValue(string Path, JsonNode? Value, string Source);

/// <summary>
/// Puts the values of several sources together, and changes the ones of this machine. The last source that has a setting wins. A setting comes from one source as a whole, and so does an entry of a
/// dictionary: a router of the image never meets an address of the machine.
/// </summary>
internal static partial class SettingsLayers
{
    /// <summary>The sources, from the weakest to the strongest: the record of the service, the image, the file of this machine, and the kernel command line.</summary>
    internal const string Default = "default", Image = "image", Machine = "machine", CommandLine = "command-line";

    /// <summary>Gets the values that count. A default is not among them, because the record of the service has it.</summary>
    internal static JsonObject Merge(SettingsSchema schema, params ReadOnlySpan<SettingsLayer> layers)
    {
        var result = new JsonObject();
        foreach (SettingMember member in schema.Root.Members)
        {
            if (member.Type.Shape == SettingShape.Dictionary)
            {
                var entries = new JsonObject();
                foreach ((string key, JsonNode? entry, _) in MergeEntries(member.Name, layers)) entries.Add(key, entry!.DeepClone());
                if (entries.Count > 0) result.Add(member.Name, entries);
            }
            else if (Find(member.Name, layers) is { } layer)
            {
                result.Add(member.Name, layer.Values[member.Name]?.DeepClone());
            }
        }
        return result;
    }

    /// <summary>Lists each value that counts, also the defaults, with its source. A dictionary without an entry has none, and neither has a setting that a newer one replaces.</summary>
    internal static List<LayeredValue> List(SettingsSchema schema, params ReadOnlySpan<SettingsLayer> layers)
    {
        var values = new List<LayeredValue>();
        foreach (SettingMember member in schema.Root.Members.Where(static member => member.ReplacedBy is null))
        {
            string path = SettingPath.Append(string.Empty, member.Name);
            if (member.Type.Shape == SettingShape.Dictionary)
            {
                foreach ((string key, JsonNode? entry, string source) in MergeEntries(member.Name, layers)) AddRecord(member.Type.Element!, entry!.AsObject(), SettingPath.Append(path, key), source);
            }
            else if (Find(member.Name, layers) is { } layer)
            {
                values.Add(new LayeredValue(path, layer.Values[member.Name], layer.Source));
            }
            else
            {
                values.Add(new LayeredValue(path, ToNode(member.Default), Default));
            }
        }
        return values;

        void AddRecord(SettingNode type, JsonObject record, string path, string source)
        {
            int before = values.Count;
            foreach (SettingMember member in type.Members)
            {
                string memberPath = SettingPath.Append(path, member.Name);
                if (member.Type.Shape != SettingShape.Dictionary)
                {
                    bool isSet = record.TryGetPropertyValue(member.Name, out JsonNode? value);
                    values.Add(new LayeredValue(memberPath, isSet ? value : ToNode(member.Default), isSet ? source : Default));
                }
                else if (record[member.Name] is JsonObject entries)
                {
                    foreach ((string key, JsonNode? entry) in entries) AddRecord(member.Type.Element!, entry!.AsObject(), SettingPath.Append(memberPath, key), source);
                }
            }

            // Even an entry without a single leaf changes which keys the service sees.
            if (values.Count == before) values.Add(new LayeredValue(path, new JsonObject(), source));
        }
    }

    /// <summary>Gets what counts for a setting, or for an entry as the source sets it.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="target">The name of the setting, and the key of the entry if it is only about this one, as <see cref="FindChanged"/> returns them.</param>
    /// <param name="layers">The sources, the weakest first.</param>
    /// <returns>The value, or <see langword="null"/> when there is no such setting or no entry.</returns>
    internal static LayeredValue? FindValue(SettingsSchema schema, string[] target, params ReadOnlySpan<SettingsLayer> layers)
    {
        if (schema.Root.Find(target[0]) is not { } member) return null;
        string path = SettingPath.Join(target);
        if (member.Type.Shape != SettingShape.Dictionary) return List(schema, layers).Find(value => value.Path == path);
        (string Key, JsonNode? Entry, string Source)[] entries = [.. MergeEntries(member.Name, layers).Where(entry => target.Length == 1 || entry.Key == target[1])];
        if (entries.Length == 0) return null;
        JsonNode? value = target.Length > 1 ? entries[0].Entry : new JsonObject(entries.Select(static entry => KeyValuePair.Create(entry.Key, entry.Entry?.DeepClone())));
        return new LayeredValue(path, value, entries[^1].Source);
    }

    /// <summary>Gets what one source sets for a setting or for an entry, as it is stored.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="values">The values of the source.</param>
    /// <param name="target">The name of the setting, and the key of the entry if it is only about this one, as <see cref="FindChanged"/> returns them.</param>
    /// <returns>JSON, or <see langword="null"/> when the source has nothing. An entry that it removes is <c>null</c> in JSON.</returns>
    internal static string? FindText(SettingsSchema schema, JsonObject values, string[] target)
    {
        if (!values.TryGetPropertyValue(target[0], out JsonNode? value)) return null;
        if (target.Length == 1) return Write(value);
        SettingNode? type = schema.Root.Find(target[0])?.Type;
        foreach ((string key, JsonNode? entry) in value as JsonObject ?? [])
        {
            if (key == target[1] || (type is not null && SettingsChecker.NormalizeKey(type, key) == target[1])) return Write(entry);
        }
        return null;

        static string Write(JsonNode? value) => value?.ToJsonString() ?? "null";
    }

    /// <summary>Puts the values together that a person has written as texts, such as those of the kernel command line.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="texts">The path and the text of each value. When there are several ones for the same path, the last one counts.</param>
    /// <param name="problems">Gets what is wrong. The paths are in the usual spelling as far as the group has them.</param>
    /// <returns>The values that are right. An entry with something wrong is left out as a whole.</returns>
    internal static JsonObject Assemble(SettingsSchema schema, IEnumerable<(string Path, string Text)> texts, List<SettingProblem> problems)
    {
        var result = new JsonObject();
        var last = new Dictionary<string, (Target Target, string Text)>(StringComparer.Ordinal);
        foreach ((string path, string text) in texts)
        {
            if (FindTarget(schema, path, out string? problem) is not { } target)
            {
                problems.Add(new SettingProblem(path, problem!));
                continue;
            }

            last[SettingPath.Join(target.Names)] = (target, text);
        }

        var wrong = new List<string[]>();
        foreach ((Target target, string text) in last.Values)
        {
            int count = problems.Count;
            if (CreateEdit(target, text, problems) is { } edit && ApplyOne(schema, result, below: [], converted: null, target, edit.Path, edit, problems) is { } refused) problems.Add(new SettingProblem(edit.Path, refused));
            if (problems.Count > count && target.Names.Length > 1) wrong.Add(target.Names);
        }
        foreach (string[] names in wrong)
        {
            if (result[names[0]] is JsonObject entries && entries.Remove(names[1]) && entries.Count == 0) result.Remove(names[0]);
        }

        // Only now an entry has all of its members.
        return SettingsChecker.Read(schema, ToElement(result), isLayer: true, problems);
    }

    /// <summary>Reads what a person has written to change a setting.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="path">The path of the setting.</param>
    /// <param name="text">The value as a text.</param>
    /// <param name="problems">Gets what is wrong.</param>
    /// <returns>The change for <see cref="Apply"/>, or <see langword="null"/> when something is wrong.</returns>
    internal static SettingEdit? CreateEdit(SettingsSchema schema, string path, string text, List<SettingProblem> problems)
    {
        Target? target = FindTarget(schema, path, out string? problem);
        if (target is not null)
        {
            problem = FindReplacement(schema, target);
            if (problem is null) return CreateEdit(target, text, problems);
            path = SettingPath.Join(target.Names);
        }
        problems.Add(new SettingProblem(path, problem!));
        return null;
    }

    private static SettingEdit? CreateEdit(Target target, string text, List<SettingProblem> problems)
    {
        string path = SettingPath.Join(target.Names);
        if (SettingText.TryParse(target.Types[^1], text, out JsonNode? value, out string? problem)) return new SettingEdit(path, SettingEditKind.Set, value?.ToJsonString() ?? "null");
        problems.Add(new SettingProblem(path, problem!));
        return null;
    }

    /// <summary>Changes the values of one source. All edits count together, or none does.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="overrides">The values of the source as they are stored, also with what this version of Melody does not know. They are not changed.</param>
    /// <param name="below">The values that count without this source, see <see cref="Merge"/>. A change of one member takes the other ones of the entry from here when the source does not have it.</param>
    /// <param name="edits">The changes.</param>
    /// <param name="problems">Gets what is wrong with the changes. What was wrong before is not among it.</param>
    /// <param name="converted">The dictionaries that the service has converted from old settings of this source, as they count now. A change of an entry needs them.</param>
    /// <returns>The new values of the source, or <see langword="null"/> when something is wrong.</returns>
    internal static JsonObject? Apply(SettingsSchema schema, JsonObject overrides, JsonObject below, IReadOnlyList<SettingEdit> edits, List<SettingProblem> problems, JsonObject? converted = null)
    {
        int count = problems.Count;
        JsonObject result = overrides.DeepClone().AsObject();
        var paths = new List<string[]>();
        var emptied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SettingEdit edit in edits)
        {
            if (FindTarget(schema, edit.Path, out string? unknown) is not { } target)
            {
                problems.Add(new SettingProblem(edit.Path, unknown!));
                continue;
            }

            string path = SettingPath.Join(target.Names), name = target.Names[0];
            bool wasEmpty = IsEmpty(name);
            if (paths.Exists(other => IsPrefix(other, target.Names) || IsPrefix(target.Names, other))) problems.Add(new SettingProblem(path, "Another edit changes the same."));
            else if ((FindReplacement(schema, target) ?? ApplyOne(schema, result, below, converted, target, path, edit, problems)) is { } problem) problems.Add(new SettingProblem(path, problem));
            if (!wasEmpty && IsEmpty(name)) emptied[name] = path;
            paths.Add(target.Names);
        }
        if (problems.Count > count) return null;

        // The reset of the last entry resets the whole setting, unless another edit has added an entry.
        foreach ((string name, string path) in emptied)
        {
            if (IsEmpty(name) && Reset(schema, result, name) is { } problem) problems.Add(new SettingProblem(path, problem));
        }
        if (problems.Count > count) return null;

        // The machine can have something wrong already, for example of another version. It does not stand in the way of a change elsewhere.
        CheckChanges(schema, overrides, result, problems);
        return problems.Count > count ? null : result;

        bool IsEmpty(string name) => result[name] is JsonObject { Count: 0 };
    }

    /// <summary>Checks an edit or an undo. A problem can stay only when the value that causes it stays too.</summary>
    internal static void CheckChanges(SettingsSchema schema, JsonObject before, JsonObject after, List<SettingProblem> problems)
    {
        var found = new List<SettingProblem>();
        SettingsChecker.Read(schema, ToElement(after), isLayer: true, found);
        if (found.Count == 0) return;

        var previous = new List<SettingProblem>();
        SettingsChecker.Read(schema, ToElement(before), isLayer: true, previous);
        var known = new HashSet<SettingProblem>(previous);
        foreach (SettingProblem problem in found)
        {
            if (!known.Contains(problem) || HasChanged(problem.Path)) problems.Add(problem);
        }

        bool HasChanged(string path)
        {
            if (SettingPath.Parse(path) is not { } names) return false;
            JsonObject first = before, second = after;
            foreach (string name in names.AsSpan(0, names.Length - 1))
            {
                if (first[name] is not JsonObject left || second[name] is not JsonObject right) return true;
                first = left;
                second = right;
            }
            return IsDifferent(first, second, names[^1]);
        }
    }

    /// <summary>Finds what is different between two versions of the values of one source, as they are stored.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="before">A version.</param>
    /// <param name="after">The other version.</param>
    /// <returns>For each difference the name of the setting, and the key of the entry when it is only one of a dictionary. The key is in its usual spelling if the group can have it.</returns>
    internal static List<string[]> FindChanged(SettingsSchema schema, JsonObject before, JsonObject after)
    {
        var changed = new List<string[]>();
        foreach (string name in before.Select(static item => item.Key).Union(after.Select(static item => item.Key), StringComparer.Ordinal))
        {
            if (!IsDifferent(before, after, name)) continue;
            SettingNode? type = schema.Root.Find(name)?.Type;
            if (type?.Shape != SettingShape.Dictionary || before[name] is not (null or JsonObject) || after[name] is not (null or JsonObject))
            {
                changed.Add([name]);
                continue;
            }

            JsonObject first = before[name] as JsonObject ?? [], second = after[name] as JsonObject ?? [];

            // One key cannot stand for two entries of a file that somebody has edited by hand.
            if (HasAmbiguousKey(first, type) || HasAmbiguousKey(second, type))
            {
                changed.Add([name]);
                continue;
            }
            string[] keys = [.. first.Select(static item => item.Key).Union(second.Select(static item => item.Key), StringComparer.Ordinal).Where(key => IsDifferent(first, second, key))
                .Select(key => SettingsChecker.NormalizeKey(type, key) ?? key).Distinct(StringComparer.Ordinal)];

            // An empty dictionary is not the same as none in the file.
            if (keys.Length == 0) changed.Add([name]);
            foreach (string key in keys) changed.Add([name, key]);
        }
        return changed;
    }

    /// <summary>Converts values to what <see cref="SettingsChecker"/> reads.</summary>
    internal static JsonElement ToElement(JsonNode values)
    {
        using JsonDocument document = JsonDocument.Parse(values.ToJsonString());
        return document.RootElement.Clone();
    }

    internal static JsonNode? ToNode(JsonElement? value) => value is { ValueKind: not JsonValueKind.Null } element ? JsonNode.Parse(element.GetRawText()) : null;

    private static SettingsLayer? Find(string name, ReadOnlySpan<SettingsLayer> layers)
    {
        for (int i = layers.Length - 1; i >= 0; i--)
        {
            if (layers[i].Values.ContainsKey(name)) return layers[i];
        }
        return null;
    }

    /// <summary>Gets the entries of a dictionary that count, in the order in which the layers name them first.</summary>
    private static IEnumerable<(string Key, JsonNode? Entry, string Source)> MergeEntries(string name, ReadOnlySpan<SettingsLayer> layers)
    {
        var entries = new OrderedDictionary<string, (JsonNode? Entry, string Source)>(StringComparer.Ordinal);
        foreach (SettingsLayer layer in layers)
        {
            if (layer.Values[name] is not JsonObject values) continue;
            foreach ((string key, JsonNode? entry) in values) entries[key] = (entry, layer.Source);
        }
        return entries.Where(static entry => entry.Value.Entry is not null).Select(static entry => (entry.Key, entry.Value.Entry, entry.Value.Source));
    }

    /// <summary>What an edit changes.</summary>
    /// <param name="Names">The names of its path, each key in its usual spelling.</param>
    /// <param name="Types">What each of the names leads to.</param>
    private sealed record Target(string[] Names, SettingNode[] Types);

    /// <summary>Finds what a path leads to.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="path">The path as somebody has written it.</param>
    /// <param name="problem">Why it leads to nothing, in sentences for a person. They have no key, because the log can get them.</param>
    private static Target? FindTarget(SettingsSchema schema, string path, out string? problem)
    {
        problem = null;
        if (SettingPath.Parse(path) is not { } names)
        {
            problem = $"This is not a path. Each name in it has {SettingPath.NameRule}.";
            return null;
        }
        var types = new SettingNode[names.Length];
        SettingNode parent = schema.Root;
        for (int i = 0; i < names.Length; i++)
        {
            if (parent.Shape == SettingShape.Dictionary)
            {
                if (SettingsChecker.NormalizeKey(parent, names[i]) is not { } key)
                {
                    problem = SettingsChecker.DescribeKey(parent);
                    return null;
                }
                names[i] = key;
                parent = parent.Element!;
            }
            else if (parent.Shape == SettingShape.Record && parent.Find(names[i]) is { } member)
            {
                parent = member.Type;
            }
            else
            {
                problem = parent.Shape != SettingShape.Record ? "There is no such setting, because a value has no members."
                    : $"{(i == 0 ? "There is no such setting" : "An entry has no such member")}. There are: {string.Join(", ", parent.Members.Select(static member => member.Name))}.";
                return null;
            }
            types[i] = parent;
        }
        return new Target(names, types);
    }

    private static bool IsPrefix(string[] first, string[] second) => first.Length <= second.Length && first.AsSpan().SequenceEqual(second.AsSpan(0, first.Length));

    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    private static string? ApplyOne(SettingsSchema schema, JsonObject result, JsonObject below, JsonObject? converted, Target target, string path, SettingEdit edit, List<SettingProblem> problems)
    {
        (string[] names, SettingNode[] types) = (target.Names, target.Types);
        SettingNode type = types[^1];
        JsonNode? value = null;
        if (edit.Kind == SettingEditKind.Set)
        {
            if (type.Shape == SettingShape.Dictionary) return "This has entries. Set each of them for itself.";
            if (Parse(edit.Value) is not { } json) return "The value is not JSON.";
            if (!SettingsChecker.TryRead(type, json, path, problems, out value)) return null;
        }
        else if (edit.Kind is not (SettingEditKind.Remove or SettingEditKind.Reset))
        {
            return "This kind of change is not known.";
        }
        else if (edit.Value is not null)
        {
            return "Only an edit that sets something has a value.";
        }

        // A setting, or all entries of a dictionary
        if (names.Length == 1)
        {
            if (edit.Kind == SettingEditKind.Remove) return "Only an entry can be removed. A reset brings back the value of the image or the default.";
            if (edit.Kind == SettingEditKind.Reset) return Reset(schema, result, names[0]);
            if (FindUnknown(type, result[names[0]]) is { } unknown) return WouldLose(unknown);
            result[names[0]] = value;
            return null;
        }

        if (converted?[names[0]] is JsonObject complete && HasOnlyOld(schema, result, names[0]))
        {
            // An entry hidden by the converted dictionary also belongs to this layer. Resetting it reveals the entry below.
            if (names.Length == 2 && edit.Kind == SettingEditKind.Reset && !complete.ContainsKey(names[1]) && (below[names[0]] as JsonObject)?.ContainsKey(names[1]) != true) return null;
            WriteConverted(result, names[0], complete, below);
        }

        // Somebody has written something else there. It counts for nothing, but it is not ours to remove.
        if (result[names[0]] is not (null or JsonObject)) return "The stored value is not an object with entries. Reset it first.";
        JsonObject entries = result[names[0]] as JsonObject ?? [];
        if (FindKey(entries, types[0], names[1]) is not { } key) return AmbiguousKey;
        bool isStored = entries.TryGetPropertyValue(key, out JsonNode? entry);
        if (names.Length == 2)
        {
            if (!isStored && edit.Kind == SettingEditKind.Reset) return null;
            if (FindUnknown(type, entry) is { } unknown) return WouldLose(unknown);
            if (edit.Kind == SettingEditKind.Reset) entries.Remove(key);
            else entries[key] = value;
        }
        else
        {
            if (edit.Kind == SettingEditKind.Reset) return "An entry comes from one place as a whole. Set this member to another value, or reset the entry.";
            if (entry is not (null or JsonObject)) return "The stored entry is not an object. Reset it first.";
            JsonObject record = entry as JsonObject ?? (isStored ? null : (below[names[0]] as JsonObject)?[names[1]]?.DeepClone() as JsonObject) ?? [];
            if (ChangeMember(record, target, edit.Kind, value) is { } problem) return problem;
            entries[key] = record;
        }

        if (entries.Parent is null) result[names[0]] = entries;
        return null;
    }

    /// <summary>Changes a member of an entry, or an entry of a dictionary in it.</summary>
    private static string? ChangeMember(JsonObject record, Target target, SettingEditKind kind, JsonNode? value)
    {
        (string[] names, SettingNode[] types) = (target.Names, target.Types);
        JsonObject parent = record;
        for (int i = 2; i < names.Length - 1; i++)
        {
            string? name = types[i - 1].Shape == SettingShape.Dictionary ? FindKey(parent, types[i - 1], names[i]) : names[i];
            if (name is null) return AmbiguousKey;
            if (parent[name] is not JsonObject child)
            {
                if (parent[name] is not null) return "The stored entry has another value there. Reset it first.";
                parent[name] = child = [];
            }
            parent = child;
        }

        SettingNode type = types[^1];
        bool isEntry = types[^2].Shape == SettingShape.Dictionary;
        string? last = isEntry ? FindKey(parent, types[^2], names[^1]) : names[^1];
        if (last is null) return AmbiguousKey;
        if (FindUnknown(type, parent[last]) is { } unknown) return WouldLose(unknown);
        if (kind == SettingEditKind.Remove && !isEntry) return "Only an entry can be removed. Set this member to another value.";
        parent[last] = value;
        return null;
    }

    private const string AmbiguousKey = "Two stored keys name this entry. Reset the dictionary first.";

    /// <summary>Gets whether two stored keys are spellings of the same one.</summary>
    private static bool HasAmbiguousKey(JsonObject entries, SettingNode dictionary) =>
        entries.Select(entry => SettingsChecker.NormalizeKey(dictionary, entry.Key) ?? entry.Key).Distinct(StringComparer.Ordinal).Count() != entries.Count;

    // The reader ignores both copies. Editing the first one could make the other one count.
    private static string? FindKey(JsonObject entries, SettingNode dictionary, string key)
    {
        if (dictionary.KeyFormat is null) return key;
        string? found = null;
        foreach ((string name, _) in entries)
        {
            if (SettingsChecker.NormalizeKey(dictionary, name) != key) continue;
            if (found is not null) return null;
            found = name;
        }
        return found ?? key;
    }

    private static string WouldLose(string name) => $"The stored value has '{name}', which this version of Melody does not know and would lose. The other copy of the system can change it.";

    /// <summary>Finds a member that the schema does not have. The other copy of the system can have written it.</summary>
    private static string? FindUnknown(SettingNode type, JsonNode? value) => FindUnknownDifference(type, value, other: null);

    /// <summary>
    /// Finds something that this version of Melody does not know, and that is not the same in two versions of the values of one source. Whoever replaces one version by the other would lose it, or would let
    /// the other copy of the system use it again.
    /// </summary>
    /// <param name="type">What the values are for, such as <see cref="SettingsSchema.Root"/>.</param>
    /// <param name="value">A version, as it is stored.</param>
    /// <param name="other">The other version.</param>
    /// <returns>The name of a member, or <see langword="null"/>.</returns>
    internal static string? FindUnknownDifference(SettingNode type, JsonNode? value, JsonNode? other)
    {
        JsonObject first = value as JsonObject ?? [], second = other as JsonObject ?? [];
        foreach (string name in first.Select(static item => item.Key).Union(second.Select(static item => item.Key), StringComparer.Ordinal))
        {
            SettingNode? inner = type.Shape == SettingShape.Record ? type.Find(name)?.Type : type.Element;
            if (inner is null && type.Shape == SettingShape.Record)
            {
                if (IsDifferent(first, second, name)) return name;
            }
            else if (inner is not null && FindUnknownDifference(inner, first[name], second[name]) is { } unknown)
            {
                return unknown;
            }
        }
        return null;
    }

    private static bool IsDifferent(JsonObject first, JsonObject second, string name) =>
        first.TryGetPropertyValue(name, out JsonNode? one) != second.TryGetPropertyValue(name, out JsonNode? other) || !SameValue(one, other);

    // Object members have no order. Array elements do. JsonNode.DeepEquals would also equate 1 and 1.0, but only one spelling fits an integer setting.
    private static bool SameValue(JsonNode? first, JsonNode? second)
    {
        if (first is JsonObject a && second is JsonObject b)
            return a.Count == b.Count && a.All(item => b.TryGetPropertyValue(item.Key, out JsonNode? other) && SameValue(item.Value, other));
        if (first is JsonArray left && second is JsonArray right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (!SameValue(left[i], right[i])) return false;
            }
            return true;
        }
        return first?.ToJsonString() == second?.ToJsonString();
    }

    private static JsonElement? Parse(string? json)
    {
        if (json is null) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
