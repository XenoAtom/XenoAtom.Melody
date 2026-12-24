// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Something that somebody has set, and that does not count.</summary>
/// <param name="Path">The setting, an entry or a member of one. Empty for all that the source sets.</param>
/// <param name="Text">What is wrong, in a sentence for a person.</param>
/// <param name="Source">Who has set it, such as <see cref="SettingsLayers.Machine"/>.</param>
/// <param name="IsFromService">Whether the service has written the text. Nobody knows whether it repeats a value, so it does not go to the log.</param>
internal sealed record LeftOutSetting(string Path, string Text, string Source, bool IsFromService);

/// <summary>
/// The values of a group that count. What is wrong is left out: a whole setting, or a whole entry of a dictionary. Then the value of the source below counts, and at the end the default of the service.
/// </summary>
internal sealed class MergedSettings
{
    /// <summary>More characters than each path that a group can have.</summary>
    internal const int MaxPathLength = 1000;

    // As the sources give them, and what is left of them.
    private readonly SettingsLayer[] _sources;
    private readonly List<SettingsLayer> _layers;
    private readonly List<LeftOutSetting> _leftOut;

    /// <summary>Merges the values of all sources.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="layers">The values of the sources, the weakest first. They are not changed.</param>
    /// <param name="leftOut">What was already wrong in them.</param>
    internal MergedSettings(SettingsSchema schema, IEnumerable<SettingsLayer> layers, IEnumerable<LeftOutSetting> leftOut)
    {
        Schema = schema;
        _sources = [.. layers];
        _layers = [.. _sources.Select(static layer => layer with { Values = layer.Values.DeepClone().AsObject() })];
        _leftOut = [.. leftOut];
        Values = Merge();
    }

    /// <summary>Gets the group.</summary>
    internal SettingsSchema Schema { get; }

    /// <summary>Gets the values that count. A default is not among them, because the service has it.</summary>
    internal JsonObject Values { get; private set; }

    /// <summary>Gets what does not count although somebody has set it.</summary>
    internal IReadOnlyList<LeftOutSetting> LeftOut => _leftOut;

    /// <summary>Lists each value that counts, also the defaults.</summary>
    internal List<LayeredValue> List() => SettingsLayers.List(Schema, [.. _layers]);

    /// <summary>Gets what counts for a setting, or for an entry as a whole.</summary>
    /// <param name="target">The name of the setting, and the key of the entry if it is only about this one.</param>
    /// <returns>The value, or <see langword="null"/> when there is no such entry.</returns>
    internal SettingValue? Find(string[] target) => SettingsLayers.FindValue(Schema, target, [.. _layers]) is { } value ? new SettingValue(value.Path, value.Value?.ToJsonString() ?? "null", value.Source) : null;

    /// <summary>Finds the settings and the entries that count with another value, or because of another source.</summary>
    /// <param name="other">The same group with other values.</param>
    /// <returns>For each one its name, and the key when it is an entry.</returns>
    internal IEnumerable<string[]> FindChanged(MergedSettings other)
    {
        List<LayeredValue> before = List(), after = other.List();
        HashSet<(string, string?, string)> first = [.. before.Select(Describe)], second = [.. after.Select(Describe)];
        return before.Where(value => !second.Contains(Describe(value))).Concat(after.Where(value => !first.Contains(Describe(value)))).Select(static value => SettingPath.Parse(value.Path)!)
            .Select(static names => names.Length > 1 ? names[..2] : names).DistinctBy(SettingPath.Join);

        static (string, string?, string) Describe(LayeredValue value) => (value.Path, value.Value?.ToJsonString(), value.Source);
    }

    /// <summary>
    /// Leaves out what the service refuses. The value of the strongest source goes for each setting and each entry that a problem names, and everything of the strongest source when no problem names one.
    /// So each call takes something away, until only the defaults are left.
    /// </summary>
    /// <param name="problems">The answer of the service, which can be anything.</param>
    internal void Refuse(SettingProblem?[] problems)
    {
        LeaveOut([.. problems.Where(static problem => problem is not null).Take(SettingProblems.MaxCount)
            .Select(static problem => new SettingProblem(SettingProblems.Shorten(problem!.Path ?? string.Empty, MaxPathLength), SettingProblems.Shorten(problem.Text ?? string.Empty, SettingProblems.MaxTextLength)))], isFromService: true);
        Values = Merge();
    }

    /// <summary>Leaves out again what the service has refused in earlier values, as far as the same source still sets the same. So a change elsewhere does not try it again.</summary>
    /// <param name="earlier">The values that the service has now.</param>
    internal void RefuseAgain(MergedSettings earlier)
    {
        bool hasChanged = false;
        foreach (LeftOutSetting item in earlier._leftOut.Where(static item => item.IsFromService))
        {
            string[]? target = FindTarget(item.Path);
            if (_layers.Find(layer => layer.Source == item.Source) is not { } layer || !TryGet(_sources, out string? now) || !TryGet(earlier._sources, out string? before) || now != before) continue;
            if (target is null) _layers.Remove(layer);
            else Remove(layer, target);
            _leftOut.Add(item);
            hasChanged = true;

            bool TryGet(SettingsLayer[] sources, out string? text)
            {
                text = null;
                JsonNode? node = Array.Find(sources, source => source.Source == item.Source)?.Values;
                foreach (string name in target ?? [])
                {
                    if (node is not JsonObject members || !members.TryGetPropertyValue(name, out node)) return false;
                }
                text = node?.ToJsonString();
                return true;
            }
        }
        if (hasChanged) Values = Merge();
    }

    /// <summary>Gets whether a source sets something that counts, unless a stronger one sets it too.</summary>
    /// <param name="source">The source, such as <see cref="SettingsLayers.CommandLine"/>.</param>
    /// <param name="target">The name of a setting, and the key of an entry if it is only about this one.</param>
    internal bool Has(string source, string[] target) => _layers.Find(layer => layer.Source == source) is { } layer && Contains(layer, target);

    /// <summary>Gets whether a client sees the same: the same values from the same sources, with the same problems.</summary>
    internal bool IsSameAs(MergedSettings other) =>
        _leftOut.SequenceEqual(other._leftOut) && _layers.Select(Describe).SequenceEqual(other._layers.Select(Describe));

    /// <summary>Gets whether the service gets the same, whoever sets it. A value that is equal to the default is the same as none.</summary>
    internal bool HasSameValues(MergedSettings other)
    {
        return Get(this).SetEquals(Get(other));

        static HashSet<(string, string?)> Get(MergedSettings settings) => [.. settings.List().Select(static value => (value.Path, value.Value?.ToJsonString()))];
    }

    private static (string Source, string Values) Describe(SettingsLayer layer) => (layer.Source, layer.Values.ToJsonString());

    /// <summary>Leaves out everything that somebody has set.</summary>
    /// <param name="reason">Why, in a sentence for a person.</param>
    internal void UseDefaults(string reason)
    {
        if (_layers.FindLast(HasValues) is { } top) _leftOut.Add(new LeftOutSetting(string.Empty, reason, top.Source, IsFromService: false));
        _layers.Clear();
        Values = Merge();
    }

    /// <summary>Merges the layers, and leaves out what only all of them together have, such as too many entries.</summary>
    private JsonObject Merge()
    {
        while (true)
        {
            JsonObject values = SettingsLayers.Merge(Schema, [.. _layers]);
            var problems = new List<SettingProblem>();
            SettingsChecker.Read(Schema, SettingsLayers.ToElement(values), isLayer: false, problems);
            if (problems.Count == 0) return values;
            LeaveOut(problems, isFromService: false);
        }
    }

    // An empty dictionary names a setting in the file but contributes no entries to the service.
    private static bool HasValues(SettingsLayer layer) => layer.Values.Any(static item => item.Value is not JsonObject { Count: 0 });

    private static bool Contains(SettingsLayer layer, string[] target) => target.Length == 1
        ? layer.Values.TryGetPropertyValue(target[0], out JsonNode? value) && value is not JsonObject { Count: 0 }
        : layer.Values[target[0]] is JsonObject entries && entries.ContainsKey(target[1]);

    private static void Remove(SettingsLayer layer, string[] target)
    {
        JsonObject values = layer.Values;
        if (target.Length == 1) values.Remove(target[0]);
        else if (values[target[0]] is JsonObject entries && entries.Remove(target[1]) && entries.Count == 0) values.Remove(target[0]);
    }

    private void LeaveOut(List<SettingProblem> problems, bool isFromService)
    {
        // Resolve every path before removing anything. A problem can name an entire dictionary and another one an entry of it.
        var removed = new List<(SettingsLayer Layer, string[] Target)>();
        foreach (SettingProblem problem in problems)
        {
            if (FindTarget(problem.Path) is not { } target) continue;
            SettingsLayer? layer = _layers.FindLast(layer => Contains(layer, target));
            if (layer is null) continue;
            removed.Add((layer, target));
            _leftOut.Add(new LeftOutSetting(problem.Path, problem.Text, layer.Source, isFromService));
        }
        foreach ((SettingsLayer layer, string[] target) in removed) Remove(layer, target);
        if (removed.Count > 0) return;

        // Nothing tells which value it is.
        int top = _layers.FindLastIndex(HasValues);
        if (top < 0) return;
        string text = problems.Count > 0 ? problems[0].Text : "The service refuses the values, and gives no reason.";
        _leftOut.Add(new LeftOutSetting(string.Empty, text, _layers[top].Source, isFromService));
        _layers.RemoveAt(top);
    }

    /// <summary>Finds the setting or the entry to which a path belongs.</summary>
    /// <returns>One or two names, or <see langword="null"/> when the group has no such setting.</returns>
    private string[]? FindTarget(string path)
    {
        if (SettingPath.Parse(path) is not { } names || Schema.Root.Find(names[0]) is not { } member) return null;
        if (member.Type.Shape != SettingShape.Dictionary || names.Length == 1) return [names[0]];
        return SettingsChecker.NormalizeKey(member.Type, names[1]) is { } key ? [names[0], key] : null;
    }
}
