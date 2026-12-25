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
/// <param name="Conversion">The conversion that has failed, or that has made the refused value from old settings. Otherwise <see langword="null"/>.</param>
/// <param name="LostBinding">For a lost password, what it belongs to now. A change to that is a new problem, even when the reason stays the same.</param>
internal sealed record LeftOutSetting(string Path, string Text, string Source, bool IsFromService, SettingConversion? Conversion = null, string? LostBinding = null);

/// <summary>
/// The values of a group that count. What is wrong is left out: a whole setting, or a whole entry of a dictionary. Then the value of the source below counts, and at the end the default of the service.
/// </summary>
/// <remarks>
/// A newer setting can replace old ones. Each source that has only the old ones needs a conversion, which only the service can do. Until its result is known, <see cref="Pending"/> has the conversion, and
/// nobody knows the value of the newer setting. After the conversion, the newer setting counts as if the source had set it.
/// <para>A password never becomes "none" by itself, because the service would go on as if a person had chosen that. When System has no text for it, a setting gets the mark of <see cref="SecretReference.IsLost"/>,
/// and an entry does not count. The one of the image with the same key does not count either, because it has no password.</para>
/// </remarks>
internal sealed class MergedSettings
{
    /// <summary>More characters than each path that a group can have.</summary>
    internal const int MaxPathLength = 1000;

    // As the sources give them, and what is left of them.
    private readonly SettingsLayer[] _sources;
    private readonly List<SettingsLayer> _layers;
    private readonly List<LeftOutSetting> _leftOut;

    // The results of all conversions, which other values of the same group use too, and those that count here.
    private readonly ConvertedSettings _results;
    private readonly List<(SettingConversion Conversion, JsonNode? Value)> _converted = [];
    private readonly List<SettingConversion> _pending = [];

    // The passwords that System can give to the service, the settings that have to have one, and those of them that System does not have.
    private readonly StoredSecrets _secrets;
    private readonly string[] _expected;
    private readonly List<LeftOutSetting> _lost = [];

    // Entries of a converted dictionary that do not count. The source does not have them, so they cannot be removed there.
    private readonly HashSet<(string Source, string Name, string Key)> _refused = [];

    // What is left of the sources with newer settings only.
    private SettingsLayer[] _current = [];

    /// <summary>Merges the values of all sources.</summary>
    /// <param name="schema">The group.</param>
    /// <param name="layers">The values of the sources, the weakest first. They are not changed.</param>
    /// <param name="leftOut">What was already wrong in them.</param>
    /// <param name="results">The conversions that the service has done.</param>
    /// <param name="secrets">The passwords that the service can get.</param>
    /// <param name="expected">The settings that are passwords and that this machine has set, although <paramref name="layers"/> can be without them.</param>
    internal MergedSettings(SettingsSchema schema, IEnumerable<SettingsLayer> layers, IEnumerable<LeftOutSetting> leftOut, ConvertedSettings results, StoredSecrets secrets, IEnumerable<string> expected)
    {
        Schema = schema;
        _results = results;
        _secrets = secrets;
        _expected = [.. expected];
        _sources = [.. layers];
        _layers = [.. _sources.Select(static layer => layer with { Values = layer.Values.DeepClone().AsObject() })];
        _leftOut = [.. leftOut];
        Update();
    }

    /// <summary>Copies values that still need conversions, so that nobody sees them before all are done.</summary>
    /// <param name="other">The values. They are not changed.</param>
    internal MergedSettings(MergedSettings other)
    {
        Schema = other.Schema;
        _results = other._results;
        _secrets = other._secrets;
        _expected = other._expected;
        _sources = other._sources;
        _layers = [.. other._layers.Select(static layer => layer with { Values = layer.Values.DeepClone().AsObject() })];
        _leftOut = [.. other._leftOut];
        _refused = [.. other._refused];
        Update();
    }

    /// <summary>Gets the group.</summary>
    internal SettingsSchema Schema { get; }

    /// <summary>Gets the values that count. A default is not among them, because the service has it. A password is only a <see cref="SecretReference"/> with its number, which nobody outside of System gets.</summary>
    internal JsonObject Values { get; private set; } = [];

    /// <summary>Gets <see cref="Values"/> for everybody outside of System, also for the service while it checks them. They tell only whether there is a password.</summary>
    internal string PublicValues => SettingsLayers.HideSecrets(Schema, Values).ToJsonString();

    /// <summary>Gets whether nobody sets anything, so that the service has only its defaults, which it knows. It can also get the mark of a lost password, which it cannot refuse.</summary>
    internal bool IsDefault => Values.All(static item => SecretReference.IsLost(item.Value));

    /// <summary>Gets the numbers of the passwords that count.</summary>
    internal IEnumerable<int> Secrets => SettingsLayers.FindSecrets(Schema, Values).Select(static place => place.Number).Where(static number => number > 0);

    /// <summary>Gets the bytes that the texts of the passwords need in the message for the service.</summary>
    internal int SecretsSize => Secrets.Sum(_secrets.GetSize);

    /// <summary>Gets the bytes that all values need there.</summary>
    internal int Size => SettingsChecker.GetSizeInMessage(Values) + SecretsSize;

    /// <summary>Gets whether the service has accepted the values as they are now.</summary>
    internal bool IsAccepted { get; private set; }

    /// <summary>Gets what does not count although somebody has set it.</summary>
    internal IReadOnlyList<LeftOutSetting> LeftOut => _lost.Count == 0 ? _leftOut : [.. _leftOut, .. _lost];

    /// <summary>Gets the conversions that the service has to do before the values are complete.</summary>
    internal IReadOnlyList<SettingConversion> Pending => _pending;

    /// <summary>Gets the conversions whose results count.</summary>
    internal IEnumerable<SettingConversion> Converted => _converted.Select(static item => item.Conversion);

    /// <summary>Gets the old settings that have no effect, because the same source has the newer one too.</summary>
    internal IEnumerable<(string Name, string Source)> Ignored => _sources.SelectMany(static layer => layer.Ignored, static (layer, name) => (name, layer.Source));

    /// <summary>Gets the old settings that the sources use, with and without an effect.</summary>
    internal IEnumerable<(SettingMember Member, string Source)> Old =>
        _sources.SelectMany(layer => Schema.Root.Members.Where(member => member.ReplacedBy is not null && (layer.Values.ContainsKey(member.Name) || layer.Ignored.Contains(member.Name))), static (layer, member) => (member, layer.Source));

    /// <summary>Gets whether the service has something to convert or to check. It knows its defaults.</summary>
    internal bool NeedsCheck => !IsAccepted && (!IsDefault || _pending.Count > 0);

    /// <summary>The service has checked the values, and nothing is wrong.</summary>
    internal void Accept() => IsAccepted = true;

    /// <summary>Merges again when the service has converted something meanwhile.</summary>
    /// <returns>Whether anything is different.</returns>
    internal bool Refresh()
    {
        if (!_pending.Exists(conversion => _results.TryGet(conversion, out _, out _))) return false;
        Update();
        return true;
    }

    /// <summary>Lists each value that counts, also the defaults. A setting that still needs a conversion is not among them. A password is there with its number, see <see cref="Values"/>.</summary>
    internal List<LayeredValue> List()
    {
        List<LayeredValue> values = SettingsLayers.List(Schema, _current);
        if (_pending.Count > 0) values.RemoveAll(value => IsPending(SettingPath.Parse(value.Path)![0]));
        return values;
    }

    /// <summary>Gets what counts for a setting, or for an entry as a whole, for everybody outside of System.</summary>
    /// <param name="target">The name of the setting, and the key of the entry if it is only about this one.</param>
    /// <returns>The value, or <see langword="null"/> when there is no such entry, or when it is not known yet.</returns>
    internal SettingValue? Find(string[] target) => !IsPending(target[0]) && SettingsLayers.FindValue(Schema, target, _current) is { } value
        ? new SettingValue(value.Path, SettingsLayers.HideSecrets(value.Value)?.ToJsonString() ?? "null", value.Source) : null;

    /// <summary>Gets whether System cannot give the password of a setting to the service, although this machine has set it.</summary>
    /// <param name="path">The setting.</param>
    private bool IsLost(string path) => LeftOut.Any(item => item.LostBinding is not null && item.Path == path);

    /// <summary>Gets the overrides as a client sees them, including the marks of lost passwords.</summary>
    internal JsonObject PublicOverrides(JsonObject overrides) => SettingsLayers.HideSecrets(Schema, overrides, place => !IsLost(place.Path));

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
        Update();
    }

    /// <summary>Leaves out again what the service has refused in earlier values, as far as the same source still sets the same. So a change elsewhere does not try it again.</summary>
    /// <param name="earlier">The values that the service has now.</param>
    /// <remarks>A refused result of a conversion is left out again only when it is there. So call this again after a conversion.</remarks>
    internal void RefuseAgain(MergedSettings earlier)
    {
        foreach (LeftOutSetting item in earlier._leftOut.Where(item => item.IsFromService && !_leftOut.Contains(item)))
        {
            string[]? target = FindTarget(item.Path);
            if (item.Conversion is { } conversion)
            {
                // The service has refused what it has made itself. The same old values give the same again.
                if (target is null || !_converted.Exists(own => own.Conversion == conversion)) continue;
                RemoveConverted(conversion, target);
            }
            else
            {
                if (_layers.Find(layer => layer.Source == item.Source) is not { } layer || !TryGet(_sources, out string? now) || !TryGet(earlier._sources, out string? before) || now != before) continue;
                if (target is null) _layers.Remove(layer);
                else Remove(layer, target);
            }
            _leftOut.Add(item);

            // Without this value, the one of a source below can need a conversion, whose result the service can have refused too.
            Update();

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
    }

    /// <summary>Finds what a source sets for a setting or an entry, unless a stronger one sets it too.</summary>
    /// <param name="source">The source, such as <see cref="SettingsLayers.CommandLine"/>.</param>
    /// <param name="target">The name of a setting, and the key of an entry if it is only about this one. For an old setting, this is about everything that the newer one has.</param>
    /// <returns>The settings that the source names, for a person, or <see langword="null"/> when it has nothing.</returns>
    internal string? FindNames(string source, string[] target)
    {
        if (_layers.Find(layer => layer.Source == source) is not { } layer) return null;
        if (Schema.Root.Find(target[0])?.ReplacedBy is { } name) target = [name];

        // The result of a conversion counts as a whole, whatever its entries are.
        string[] old = [.. SettingsLayers.GetOld(Schema, target[0]).Where(member => layer.Values.ContainsKey(member.Name)).Select(static member => $"'{member.Name}'")];
        return old.Length > 0 ? string.Join(" and ", old) : Contains(layer, target) ? $"'{target[0]}'" : null;
    }

    /// <summary>Gets the dictionaries that count for a source only because the service has converted its old settings.</summary>
    /// <param name="source">The source.</param>
    /// <returns>The entries of each one, by the name of the newer setting.</returns>
    internal JsonObject GetConverted(string source)
    {
        var result = new JsonObject();
        foreach (SettingConversion conversion in Converted.Where(conversion => conversion.Source == source))
        {
            if (Array.Find(_current, layer => layer.Source == source)!.Values[conversion.Name] is JsonObject entries) result.Add(conversion.Name, entries.DeepClone());
        }
        return result;
    }

    /// <summary>Gets whether a client sees the same: the same values from the same sources, with the same problems.</summary>
    internal bool IsSameAs(MergedSettings other) =>
        LeftOut.SequenceEqual(other.LeftOut) && _pending.SequenceEqual(other._pending) && _layers.Select(Describe).SequenceEqual(other._layers.Select(Describe)) && _current.Select(Describe).SequenceEqual(other._current.Select(Describe));

    /// <summary>Gets whether the service gets the same, whoever sets it. A value that is equal to the default is the same as none.</summary>
    internal bool HasSameValues(MergedSettings other)
    {
        return Get(this).SetEquals(Get(other));

        // Two conversions of the same old values have the same result.
        static HashSet<(string, string?)> Get(MergedSettings settings) =>
            [.. settings.List().Select(static value => (value.Path, value.Value?.ToJsonString())), .. settings._pending.Select(static conversion => (conversion.Name, (string?)$"from {conversion.Values}"))];
    }

    /// <summary>Gets whether the service gets the same passwords at the same places. A process gets their texts only at its start.</summary>
    internal bool HasSamePasswords(MergedSettings other)
    {
        return Get(this).SetEquals(Get(other));

        static HashSet<(string, int)> Get(MergedSettings settings) => [.. SettingsLayers.FindSecrets(settings.Schema, settings.Values).Where(static place => place.Number > 0).Select(static place => (place.Path, place.Number))];
    }

    private static (string Source, string Values, string Ignored) Describe(SettingsLayer layer) => (layer.Source, layer.Values.ToJsonString(), string.Join(' ', layer.Ignored));

    private bool IsPending(string name) => _pending.Exists(conversion => conversion.Name == name);

    /// <summary>Leaves out everything that somebody has set.</summary>
    /// <param name="reason">Why, in a sentence for a person.</param>
    internal void UseDefaults(string reason)
    {
        if (_layers.FindLast(HasValues) is { } top) _leftOut.Add(new LeftOutSetting(string.Empty, reason, top.Source, IsFromService: false));
        _layers.Clear();
        Update();
    }

    /// <summary>Gets the size of the largest value that comes from a conversion, or 0 when there is none.</summary>
    internal int ConvertedSize => _converted.Count == 0 ? 0 : _converted.Max(static item => GetSize(item.Value));

    /// <summary>Leaves out the largest value that comes from a conversion. A result can be larger than the old values, and then it must not take others with it.</summary>
    /// <param name="reason">Why, in a sentence for a person.</param>
    internal void LeaveOutConverted(string reason)
    {
        LeaveOut(_converted.MaxBy(static item => GetSize(item.Value)).Conversion, reason);
        Update();
    }

    private void Update()
    {
        Values = Merge();
        IsAccepted = false;
    }

    private static int GetSize(JsonNode? value) => value is null ? 1 : SettingsChecker.GetSizeInMessage(value);

    /// <summary>Merges the layers, and leaves out what only all of them together have, such as too many entries.</summary>
    private JsonObject Merge()
    {
        while (true)
        {
            Convert();
            JsonObject values = SettingsLayers.Merge(Schema, _current);
            foreach (SettingConversion conversion in _pending) values.Remove(conversion.Name);
            var problems = new List<SettingProblem>();
            SettingsChecker.Read(Schema, SettingsLayers.ToElement(values), isLayer: false, problems);
            if (problems.Count == 0)
            {
                if (LeaveOutPasswords(values)) continue;
                return values;
            }

            // No path means that all values together are too large.
            if (_converted.Count > 0 && problems.Find(static problem => problem.Path.Length == 0) is { } size) LeaveOut(_converted.MaxBy(static item => GetSize(item.Value)).Conversion, size.Text);
            else LeaveOut(problems, isFromService: false);
        }
    }

    /// <summary>Looks for each password that the values name. What System does not have is left out in a way that the service can see, see the remarks of this class.</summary>
    /// <param name="values">The values that count. A setting gets its mark here.</param>
    /// <returns>Whether something else counts now, so that the values have to be merged again.</returns>
    private bool LeaveOutPasswords(JsonObject values)
    {
        _lost.Clear();
        bool isDifferent = false;
        var problems = new List<SettingProblem>();
        foreach (SecretPlace place in SettingsLayers.FindSecrets(Schema, values))
        {
            string[] target = FindTarget(place.Path)!;
            if (Array.FindLast(_current, layer => Contains(layer, target))?.Source != SettingsLayers.Machine)
            {
                problems.Add(new SettingProblem(place.Path, "Only a person can set a password on the machine, with the method for passwords."));
                continue;
            }
            if (_secrets.FindProblem(place) is not { } reason) continue;
            var lost = new LeftOutSetting(place.Path, reason, SettingsLayers.Machine, IsFromService: false, LostBinding: place.GetBinding());
            if (place.IsInEntry)
            {
                _leftOut.Add(lost);
                _layers.Find(static layer => layer.Source == SettingsLayers.Machine)!.Values[target[0]]![target[1]] = null;
                isDifferent = true;
            }
            else
            {
                _lost.Add(lost);
                place.Value = null;
            }
        }
        if (problems.Count > 0) LeaveOut(problems, isFromService: false);
        if (isDifferent || problems.Count > 0) return true;

        // Also those that were left out for another reason, for example because the settings of this machine do not count at all in the rescue mode.
        string[] marked = [.. _expected.Concat(_lost.Select(static item => SettingPath.Parse(item.Path)![0])).Distinct().Where(name => values[name] is null)];
        if (marked.Length == 0) return false;
        JsonObject machine = Array.Find(_current, static layer => layer.Source == SettingsLayers.Machine)?.Values.DeepClone().AsObject() ?? [];
        foreach (string name in marked)
        {
            values[name] = SecretReference.CreateMark(isUsable: false);
            machine[name] = SecretReference.CreateMark(isUsable: false);
        }
        _current = [.. _current.Where(static layer => layer.Source == SettingsLayers.Image), new SettingsLayer(SettingsLayers.Machine, machine), .. _current.Where(static layer => layer.Source == SettingsLayers.CommandLine)];
        return false;
    }

    /// <summary>Uses the results that are known. What cannot be converted is left out, and then the source below can need a conversion.</summary>
    private void Convert()
    {
        _converted.Clear();
        _pending.Clear();
        foreach (string name in Schema.Root.Members.Select(static member => member.ReplacedBy).OfType<string>().Distinct())
        {
            while (SettingsLayers.FindConversion(Schema, name, [.. _layers]) is { } conversion)
            {
                if (!_results.TryGet(conversion, out JsonNode? value, out string? problem))
                {
                    _pending.Add(conversion);
                    break;
                }

                if (problem is not null)
                {
                    LeaveOut(conversion, problem);
                    continue;
                }

                value = value?.DeepClone();
                if (value is JsonObject { Count: > 0 } entries)
                {
                    foreach ((string source, string setting, string key) in _refused)
                    {
                        if (source == conversion.Source && setting == name) entries.Remove(key);
                    }

                    // The service refuses all of it, as one value.
                    if (entries.Count == 0)
                    {
                        RemoveOld(conversion);
                        continue;
                    }
                }
                _converted.Add((conversion, value));
                break;
            }
        }
        _current = SettingsLayers.Replace(Schema, _layers, _converted);
    }

    private void LeaveOut(SettingConversion conversion, string problem)
    {
        foreach (string old in RemoveOld(conversion)) _leftOut.Add(new LeftOutSetting(SettingPath.Append(string.Empty, old), problem, conversion.Source, IsFromService: false, conversion));
    }

    /// <summary>Removes the old settings of a conversion from its source.</summary>
    /// <returns>Their names.</returns>
    private string[] RemoveOld(SettingConversion conversion)
    {
        JsonObject values = _layers.Find(layer => layer.Source == conversion.Source)!.Values;
        return [.. SettingsLayers.GetOld(Schema, conversion.Name).Select(static old => old.Name).Where(values.Remove)];
    }

    private void RemoveConverted(SettingConversion conversion, string[] target)
    {
        if (target.Length == 1) RemoveOld(conversion);
        else _refused.Add((conversion.Source, target[0], target[1]));
    }

    // An empty dictionary names a setting in the file but contributes no entries to the service. An old one counts, because the service converts it.
    private bool HasValues(SettingsLayer layer) => layer.Values.Any(item => item.Value is not JsonObject { Count: 0 } || Schema.Root.Find(item.Key)?.ReplacedBy is not null);

    private static bool Contains(SettingsLayer layer, string[] target) => target.Length == 1
        ? layer.Values.TryGetPropertyValue(target[0], out JsonNode? value) && value is not JsonObject { Count: 0 }
        : layer.Values[target[0]] is JsonObject entries && entries.ContainsKey(target[1]);

    private SettingConversion? FindConversion(string source, string name) => _converted.Find(item => item.Conversion.Source == source && item.Conversion.Name == name).Conversion;

    private static void Remove(SettingsLayer layer, string[] target)
    {
        JsonObject values = layer.Values;
        if (target.Length == 1) values.Remove(target[0]);
        else if (values[target[0]] is JsonObject entries && entries.Remove(target[1]) && entries.Count == 0) values.Remove(target[0]);
    }

    private void LeaveOut(List<SettingProblem> problems, bool isFromService)
    {
        // Resolve every path before removing anything. A problem can name an entire dictionary and another one an entry of it.
        var removed = new List<(string Source, SettingConversion? Conversion, string[] Target)>();
        foreach (SettingProblem problem in problems)
        {
            if (FindTarget(problem.Path) is not { } target) continue;

            // Also an empty dictionary is what the service has made of an old value.
            if (Array.FindLast(_current, layer => Contains(layer, target) || (target.Length == 1 && FindConversion(layer.Source, target[0]) is not null)) is not { Source: var source }) continue;
            SettingConversion? conversion = FindConversion(source, target[0]);
            removed.Add((source, conversion, target));
            _leftOut.Add(new LeftOutSetting(problem.Path, problem.Text, source, isFromService, conversion));
        }
        foreach ((string source, SettingConversion? conversion, string[] target) in removed)
        {
            if (conversion is not null) RemoveConverted(conversion, target);
            else Remove(_layers.Find(layer => layer.Source == source)!, target);
        }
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
