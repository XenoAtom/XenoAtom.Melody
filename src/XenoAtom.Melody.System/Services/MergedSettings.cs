// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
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
    // More than each path that a group can have.
    private const int MaxPathLength = 1000;

    private readonly List<SettingsLayer> _layers;
    private readonly List<LeftOutSetting> _leftOut;

    /// <summary>Merges the values of all sources.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="layers">The values of the sources, the weakest first. They are not changed.</param>
    /// <param name="leftOut">What was already wrong in them.</param>
    internal MergedSettings(SettingsSchema schema, IEnumerable<SettingsLayer> layers, IEnumerable<LeftOutSetting> leftOut)
    {
        Schema = schema;
        _layers = [.. layers.Select(static layer => layer with { Values = layer.Values.DeepClone().AsObject() })];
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

    /// <summary>Leaves out everything that somebody has set.</summary>
    /// <param name="reason">Why, in a sentence for a person.</param>
    internal void UseDefaults(string reason)
    {
        if (_layers.FindLast(static layer => layer.Values.Count > 0) is { } top) _leftOut.Add(new LeftOutSetting(string.Empty, reason, top.Source, IsFromService: false));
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

    private void LeaveOut(List<SettingProblem> problems, bool isFromService)
    {
        // Two problems can name the same entry, and only one source loses it.
        var removed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SettingProblem problem in problems)
        {
            if (FindTarget(problem.Path) is not { } target) continue;
            string path = SettingPath.Join(target);
            if (!removed.TryGetValue(path, out string? source))
            {
                source = Remove(target);
                if (source is null) continue;
                removed.Add(path, source);
            }
            _leftOut.Add(new LeftOutSetting(problem.Path, problem.Text, source, isFromService));
        }
        if (removed.Count > 0) return;

        // Nothing tells which value it is.
        int top = _layers.FindLastIndex(static layer => layer.Values.Count > 0);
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

    /// <summary>Takes a setting or an entry away from the strongest source that sets it.</summary>
    /// <returns>The source, or <see langword="null"/> when none sets it.</returns>
    private string? Remove(string[] target)
    {
        for (int i = _layers.Count - 1; i >= 0; i--)
        {
            JsonObject values = _layers[i].Values;
            if (target.Length == 1)
            {
                if (values.Remove(target[0])) return _layers[i].Source;
            }
            else if (values[target[0]] is JsonObject entries && entries.Remove(target[1]))
            {
                if (entries.Count == 0) values.Remove(target[0]);
                return _layers[i].Source;
            }
        }
        return null;
    }
}
