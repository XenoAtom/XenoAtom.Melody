// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// What the clients of melody.settings read: the declarations of all groups, and the values of one of them.
internal sealed partial class SettingsManager
{
    /// <summary>The greatest size of a <see cref="SettingsState"/> in a message.</summary>
    internal const int MaxStateBytes = 48 * 1024;

    /// <summary>The greatest number of results of a search, and the longest text to search for.</summary>
    internal const int MaxMatches = 20, MaxWordsLength = 200;

    private const int MaxPageBytes = 48 * 1024;

    // Views of an earlier System must not fit to this one.
    private readonly string _start = Guid.NewGuid().ToString("N")[..16];
    private int _lastView;

    // Counts whatever a client that watches has to look at.
    private readonly Watched<long> _changes = new(0);

    /// <inheritdoc />
    public Task<SettingsGroup[]> ListAsync(string? after = null, CancellationToken cancellationToken = default)
    {
        var page = new List<SettingsGroup>();
        int bytes = 0;
        foreach (SettingsGroup group in GetGroups().Select(static item => new SettingsGroup(item.Schema.Name, item.Holder.Id, item.Schema.Description, FindRisk(item.Holder, item.Schema).ToString(), item.Schema.IsLive)))
        {
            if (after is not null && string.CompareOrdinal(group.Name, after) <= 0) continue;
            bytes += GetMessageSize(group, SettingsJson.Default.SettingsGroup);
            if (bytes > MaxPageBytes && page.Count > 0) break;
            page.Add(group);
        }
        return Task.FromResult(page.ToArray());
    }

    /// <inheritdoc />
    public Task<string> DescribeAsync(string group, CancellationToken cancellationToken = default)
    {
        Holder holder = FindHolder(group) ?? throw NotFound(group);
        return Task.FromResult(SettingsSchema.Write(holder.Declared[group]));
    }

    /// <inheritdoc />
    public Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken = default)
    {
        string[] all = words.Length <= MaxWordsLength ? words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : [];
        if (all.Length == 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A search needs one or more words, with at most {MaxWordsLength} characters together.");
        var matches = new Dictionary<(string Group, string Path), (int Score, SettingMatch Match)>();
        foreach ((_, SettingsSchema schema) in GetGroups())
        {
            AddMembers(schema, schema.Root.Members.Where(static member => member.ReplacedBy is null), string.Empty, old: null);

            // Whoever looks for an old setting finds the newer one.
            foreach (SettingMember old in schema.Root.Members.Where(static member => member.ReplacedBy is not null)) AddMembers(schema, [old], string.Empty, old);
        }
        return Task.FromResult(matches.Values.OrderByDescending(static item => item.Score).ThenBy(static item => item.Match.Group, StringComparer.Ordinal).ThenBy(static item => item.Match.Path, StringComparer.Ordinal)
            .Take(MaxMatches).Select(static item => item.Match).ToArray());

        void AddMembers(SettingsSchema schema, IEnumerable<SettingMember> members, string path, SettingMember? old)
        {
            foreach (SettingMember member in members)
            {
                SettingNode type = member.Type;
                string own = SettingPath.Append(path, member.Name);
                int score = 0;
                foreach (string word in all)
                {
                    // The name of the setting says more than a text about it.
                    if (own.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 3;
                    else if (schema.Name.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 2;
                    else if (type.Description.Contains(word, StringComparison.OrdinalIgnoreCase) || schema.Description.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || Array.Exists(type.Choices, choice => choice.Name.Contains(word, StringComparison.OrdinalIgnoreCase))) score++;
                    else
                    {
                        score = 0;
                        break;
                    }
                }
                if (score > 0) Add(score, old is null ? new SettingMatch(schema.Name, own, type.Description)
                    : new SettingMatch(schema.Name, SettingPath.Append(string.Empty, old.ReplacedBy!), $"This replaces '{old.Name}'. {schema.Root.Find(old.ReplacedBy!)!.Type.Description}"));
                if (type is { Shape: SettingShape.Dictionary, Element: { } entry }) AddMembers(schema, entry.Members, $"{own}/*", old);
            }
        }

        void Add(int score, SettingMatch match)
        {
            if (matches.TryGetValue((match.Group, match.Path), out var other) && other.Score >= score) return;
            matches[(match.Group, match.Path)] = (score, match with { Description = SettingProblems.Shorten(match.Description, SettingProblems.MaxTextLength) });
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SettingsState> WatchAsync(string group, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? signer = (FindHolder(group) ?? throw NotFound(group)).Owner.Signer;
        (string, Step?)? seen = null;
        await foreach (long _ in _changes.WatchAsync(cancellationToken))
        {
            Loaded loaded = await LoadAsync(group);
            if (loaded.Owner.Signer != signer) throw new JsonRpcException(SettingsErrorCodes.OldRevision, $"{group} belongs to another owner now, and so do its settings. Read them again.");
            Group found = loaded.Find(group);
            Trial? trial = _trial?.Group == found ? _trial : null;
            if ((found.View, trial?.Operation.Step) == seen) continue;
            seen = (found.View, trial?.Operation.Step);
            yield return CreateState(loaded, found, trial);
        }
    }

    /// <summary>Reads the settings of the service that has a group. The plan still has this service when the call returns.</summary>
    /// <exception cref="JsonRpcException">No service has the group (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    private async Task<Loaded> LoadAsync(string group)
    {
        while (true)
        {
            Loaded loaded = await LoadAsync(FindHolder(group) ?? throw NotFound(group));
            if (IsCurrent(loaded)) return loaded;
        }
    }

    /// <summary>Describes what counts for a group now.</summary>
    private SettingsState CreateState(Loaded loaded, Group group, Trial? trial)
    {
        MergedSettings current = trial is { Operation.Step: Step.Starting or Step.Using or Step.Watching or Step.Confirming or Step.Saving } ? trial.Candidate.Merged : group.Merged;
        SettingsState state = CreateState(loaded, group, group.Overrides, current);
        if (trial is { Author: var author }) state = state with { Trial = new SettingsTrial(author.By, author.For, author.Reason, GetSecondsLeft(trial.Operation.State.Value.End) ?? 0) };
        if (GetSize(state) <= MaxStateBytes) return state;

        // No change of System leads here, but a file can come from elsewhere. A client can still reset what it does not see.
        return state with { Overrides = "{}", Values = [], IsUncertain = true, Problems = [new SettingProblem(string.Empty, $"The settings have more than the {MaxStateBytes} bytes that an answer can have, so they are not shown. Reset some of them.")] };
    }

    /// <summary>Describes what would count for a group with other values.</summary>
    private SettingsState CreateState(Loaded loaded, Group group, JsonObject overrides, MergedSettings merged) => new(group.Schema.Name, group.Stored.Current?.Revision ?? 0, group.View,
        merged.PublicOverrides(overrides).ToJsonString(),
        [.. merged.List().Select(static value => new SettingValue(value.Path, SettingsLayers.HideSecrets(value.Value)?.ToJsonString() ?? "null", value.Source))],
        [.. DescribeProblems(group.Uncertainty ?? group.Stored.Problem, merged).OrderBy(static problem => problem.Key, StringComparer.Ordinal).Select(static problem => new SettingProblem(problem.Key, problem.Value))],
        Notice: string.Join(' ', DescribeState(loaded).Concat(DescribeOld(merged))) is { Length: > 0 } notice ? notice : null,
        IsUncertain: (group.Uncertainty ?? group.Stored.Problem) is not null,
        IsReadOnly: Mode != SettingsMode.Normal || loaded.Owner.IsTemporary || loaded.Owner.Signer is null, // An uncertain group is not: only a tried change reads the disk again.
        NoPasswords: SettingsSchema.HasSecret(group.Schema.Root) ? FindPasswordObstacle(loaded.Holder, group, 1) : null);

    private IEnumerable<string> DescribeState(Loaded loaded)
    {
        if (Mode != SettingsMode.Normal) yield return DescribeMode();
        else if (loaded.Owner.IsTemporary) yield return DescribeTemporary(loaded.Holder.Id);
    }

    /// <summary>Tells what the old settings do. They are not among the values.</summary>
    private static IEnumerable<string> DescribeOld(MergedSettings merged)
    {
        IEnumerable<string> texts =
        [
            .. merged.Pending.Select(static conversion => $"'{conversion.Name}' replaces {conversion.Old}, which {Describe(conversion.Source)} sets. The service has not converted this yet, so the value of '{conversion.Name}' is known after its next start."),
            .. merged.Converted.Select(static conversion => $"'{conversion.Name}' replaces {conversion.Old}, which {Describe(conversion.Source)} sets, and has the converted value."),
            .. merged.Old.Where(item => merged.Ignored.Contains((item.Member.Name, item.Source))).Select(static item => $"'{item.Member.Name}', which {Describe(item.Source)} sets, has no effect, because '{item.Member.ReplacedBy}' is set there too."),
        ];
        return texts.Take(SettingProblems.MaxCount);
    }

    private static int GetSize(SettingsState state) => GetMessageSize(state, SettingsJson.Default.SettingsState);

    /// <summary>Tells what does not count, by its path. A lost file and a refusal of the service come before the single errors of a source.</summary>
    private static Dictionary<string, string> DescribeProblems(string? damage, MergedSettings merged)
    {
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        if (damage is not null) problems[string.Empty] = SettingProblems.Shorten(damage, SettingProblems.MaxTextLength);
        foreach (var items in merged.LeftOut.OrderByDescending(static item => item.IsFromService).GroupBy(static item => item.Path, StringComparer.Ordinal))
        {
            if (problems.Count == SettingProblems.MaxCount && !problems.ContainsKey(items.Key)) continue;
            string text = string.Join(' ', items.Select(static item => $"What {Describe(item.Source)} sets{(item.Conversion is { } made && GetFirstName(item.Path) == made.Name ? $" with {made.Old}" : string.Empty)} does not count: {item.Text}").Distinct());
            if (problems.TryGetValue(items.Key, out string? other)) text = $"{other} {text}";
            problems[items.Key] = SettingProblems.Shorten(text, SettingProblems.MaxTextLength);
        }
        return problems;
    }

    private static string DescribeTemporary(string service) =>
        $"The version of {service} that runs was deployed from the PC, and is gone after the next start of the machine. Its settings cannot be saved. Install the service first.";

    private string DescribeMode() => Mode == SettingsMode.Rescue
        ? "This is the rescue mode, so what this machine sets does not count. It can only be reset, for the next normal start."
        : "The state of this system is only in the memory, so what this machine has set before does not count, and nothing can be saved.";

    /// <summary>Gets who calls a method, which also needs these permissions.</summary>
    private static SettingsCaller GetCaller(params ReadOnlySpan<string> permissions)
    {
        ServiceCaller caller = ServiceCaller.Current;
        foreach (string permission in permissions)
        {
            if (!caller.HasPermission(permission)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{caller.Component} does not have the permission '{permission}', which this needs too.");
        }
        return new SettingsCaller(caller.Component, caller.Pc?.Key, caller.Pc?.Name);
    }

    // The connection tells what was granted when it opened. A later plan may have taken that right away.
    private SettingsCaller GetEditor()
    {
        SettingsCaller caller = GetCaller(ReadPermission, ChangePermission);
        if (!HasPermissions(caller, ReadPermission, ChangePermission)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{caller.Component} may not change settings any more.");
        return caller;
    }

    /// <inheritdoc />
    public Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken = default) =>
        ChangeAsync(request, GetEditor(), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> SetPasswordsAsync(PasswordsRequest request, CancellationToken cancellationToken = default) =>
        SetPasswordsAsync(request, GetEditor(), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken cancellationToken = default) =>
        UndoAsync(request, GetEditor(), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default) =>
        ApplyAsync(request, GetEditor(), cancellationToken);

    /// <inheritdoc />
    public Task<SettingsPreview> PreviewAsync(string group, string overrides, CancellationToken cancellationToken = default) =>
        PreviewAsync(group, overrides, GetCaller(ReadPermission), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken cancellationToken = default) =>
        ProposeAsync(request, GetCaller(ReadPermission, ProposePermission), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken cancellationToken = default) =>
        ProposeUndoAsync(request, GetCaller(ReadPermission, ProposePermission), cancellationToken);

    /// <inheritdoc />
    public Task<SettingProblem[]> ProposeApplyAsync(ApplyRequest request, CancellationToken cancellationToken = default) =>
        ProposeApplyAsync(request, GetCaller(ReadPermission, ProposePermission), cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync(CancellationToken cancellationToken = default)
    {
        _ = GetEditor();
        CloseOldQuestions();
        return _proposals.WatchAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken cancellationToken = default)
    {
        _ = GetEditor();
        return Task.FromResult(GetQuestion(proposal));
    }

    /// <inheritdoc />
    public Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken cancellationToken = default) =>
        AllowAsync(proposal, view, id, GetEditor(), cancellationToken);

    /// <inheritdoc />
    public Task RefuseAsync(int proposal, string view, CancellationToken cancellationToken = default)
    {
        Refuse(proposal, view, GetEditor());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, CancellationToken cancellationToken = default)
    {
        if (IsOwnChange(id)) return WatchChangeAsync(id, GetCaller(), cancellationToken);

        // The same permissions as for the request, and without any of them nobody has sent one.
        SettingsCaller caller = GetCaller(ReadPermission, ServiceCaller.Current.HasPermission(ProposePermission) ? ProposePermission : ChangePermission);
        _ = GetCaller(IsQuestion(id, caller) ? ProposePermission : ChangePermission);
        return WatchChangeAsync(id, caller, cancellationToken);
    }

    /// <inheritdoc />
    public Task ConfirmAsync(string id, CancellationToken cancellationToken = default)
    {
        Confirm(id, IsOwnChange(id) ? GetCaller() : GetEditor());
        return Task.CompletedTask;
    }

    private IEnumerable<(Holder Holder, SettingsSchema Schema)> GetGroups() =>
        GetHolders().SelectMany(static holder => holder.Schemas, static (holder, schema) => (holder, schema)).OrderBy(static item => item.schema.Name, StringComparer.Ordinal);

    private void OnChanged()
    {
        CloseOldQuestions();
        _changes.Value++;
    }

    /// <summary>What a client has read of a group does not count any more.</summary>
    private void Renew(Group group)
    {
        group.View = string.Create(CultureInfo.InvariantCulture, $"{_start}-{++_lastView}");
        OnChanged();
    }

    /// <summary>The service has other values, or the same ones for the same reasons.</summary>
    private void Use(Group group, MergedSettings merged)
    {
        bool isSame = group.Merged.IsSameAs(merged);
        group.Merged = merged;
        if (!isSame) Renew(group);
    }

    /// <summary>Gets the size of a value in a message, where a quotation mark in a text needs one escape.</summary>
    private static int GetMessageSize<T>(T value, JsonTypeInfo<T> type)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) JsonSerializer.Serialize(writer, value, type);
        return buffer.WrittenCount;
    }
}
