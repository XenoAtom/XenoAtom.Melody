// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>
/// The settings of System without System, for one change. It goes through the steps of a real one, also when nobody follows it, and waits for its confirmation as long as the test wants.
/// </summary>
internal sealed class FakeSettings : ISettings
{
    internal const string Network = "melody.network", Display = "melody.display", Time = "melody.time";

    private readonly TaskCompletionSource _confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously), _expired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Watched<SettingsChange> _now = new(new(SettingsResult.Running, "checking"));
    private Task? _running;
    private string? _askedId;

    /// <summary>Gets the requests that have arrived, also those that are the same.</summary>
    internal List<SettingsRequest> Requests { get; } = [];

    /// <summary>Gets the ids that were confirmed, with the connection of each one.</summary>
    internal List<(string Id, JsonRpcConnection Connection)> Confirmed { get; } = [];

    /// <summary>Gets the connections that have followed a change.</summary>
    internal List<JsonRpcConnection> Watching { get; } = [];

    /// <summary>Gets or sets what counts before a change, and while it is tried.</summary>
    internal (SettingValue[] Before, SettingValue[] Tried) Values { get; set; } = ([], []);

    internal string View { get; set; } = "1-1";

    internal string NetworkRisk { get; set; } = "LosesConnection";

    /// <summary>Gets or sets what else a client reads of a group, such as its problems. The version, the view and the values are not from here.</summary>
    internal SettingsState More { get; set; } = new("", 0, "", "{}", [], []);

    /// <summary>Gets what the machine sets for a group, when it is not the one of <see cref="More"/>.</summary>
    internal Dictionary<string, string> Overrides { get; } = [];

    /// <summary>Gets or sets what the replacement of all that the machine sets would do, for the name of the group and its new values.</summary>
    internal Func<string, string, SettingsPreview> Preview { get; set; } = static (_, _) => new SettingsPreview([], []);

    /// <summary>Gets or sets the versions of each group, the current one first.</summary>
    internal SettingsRevision[] History { get; set; } = [];

    /// <summary>Gets or sets the answer to a request, which comes after it was stored.</summary>
    internal Func<SettingsRequest, Task<SettingProblem[]>> Answer { get; set; } = static _ => Task.FromResult<SettingProblem[]>([]);

    /// <summary>Gets or sets what refuses a direct change. It has no effect on a question, and on what a person allows.</summary>
    internal Action OnChange { get; set; } = static () => { };

    /// <summary>Gets or sets what happens when a client follows a change, such as an error. It gets the number of the call, from 1.</summary>
    internal Func<int, Task> OnWatch { get; set; } = static _ => Task.CompletedTask;

    /// <summary>Gets or sets what a client gets for a state of a change, with the number of the call of <see cref="OnWatch"/> that tells it.</summary>
    internal Func<SettingsChange, int, SettingsChange> OnState { get; set; } = static (state, _) => state;

    /// <summary>Gets or sets what happens when the service gets the new values.</summary>
    internal Func<Task> OnTry { get; set; } = static () => Task.CompletedTask;

    internal Func<Task> OnConfirm { get; set; } = static () => Task.CompletedTask;

    internal Func<Task> OnRead { get; set; } = static () => Task.CompletedTask;

    /// <summary>Lets the time for a confirmation end.</summary>
    internal void Expire() => _expired.TrySetResult();

    public Task<SettingsGroup[]> ListAsync(string? after, CancellationToken cancellationToken) => Task.FromResult<SettingsGroup[]>(after switch
    {
        null => [new(Display, Display, "The screen.", "LosesScreen", false), new(Network, Network, "The network.", NetworkRisk, false)],
        Network => [new(Time, Time, "The time.", "None", false)],
        _ => [],
    });

    public async IAsyncEnumerable<SettingsState> WatchAsync(string group, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (group is not (Network or Display or Time)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no group '{group}'.");
        await OnRead().WaitAsync(cancellationToken);
        SettingsChange now = _now.Value;
        bool isTried = now is { Result: SettingsResult.Running, Step: not "checking" } or { Result: SettingsResult.Saved };
        SettingsTrial? trial = now.NeedsConfirmation && Requests.LastOrDefault()?.Group == group ? new SettingsTrial("melody.devlink", "desk", null, now.SecondsLeft ?? 0) : More.Trial;
        yield return More with { Group = group, Overrides = Overrides.GetValueOrDefault(group, More.Overrides), Revision = now.Revision ?? 12, View = View, Values = isTried ? Values.Tried : Values.Before, Trial = trial };
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken)
    {
        OnChange();
        return BeginAsync(request);
    }

    private async Task<SettingProblem[]> BeginAsync(SettingsRequest request)
    {
        lock (Requests) Requests.Add(request);
        SettingProblem[] problems = await Answer(request);
        if (problems.Length == 0) _running ??= RunAsync(request.Group);
        return problems;
    }

    /// <summary>Gets or sets the question that is open. Its number is 7.</summary>
    internal SettingsQuestion? Question { get; set; }

    private async Task RunAsync(string group)
    {
        // Each step stays long enough for the one who follows. A real process needs this time to start.
        await Task.Delay(200);
        _now.Value = _now.Value with { Step = "starting", SecondsLeft = 10 };
        await Task.Delay(200);
        await OnTry();
        if (group != Time)
        {
            _now.Value = _now.Value with { Step = "confirming", NeedsConfirmation = true, SecondsLeft = 60 };
            if (await Task.WhenAny(_confirmed.Task, _expired.Task) != _confirmed.Task)
            {
                _now.Value = new SettingsChange(SettingsResult.Undone, "undone", Revision: 12, Error: "Nobody has confirmed the new settings within 60 seconds.");
                return;
            }
        }
        _now.Value = new SettingsChange(SettingsResult.Saved, "saved", Revision: 13);
    }

    public Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken cancellationToken) =>
        ChangeAsync(new SettingsRequest(request.Id, request.Group, request.View, [new SettingEdit($"{request.Earlier}", SettingEditKind.Reset)], request.Reason), cancellationToken);

    public Task<SettingProblem[]> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken) => ChangeAsync(ToRequest(request), cancellationToken);

    public Task<SettingsPreview> PreviewAsync(string group, string overrides, CancellationToken cancellationToken) => Task.FromResult(Preview(group, overrides));

    public Task<SettingProblem[]> ProposeApplyAsync(ApplyRequest request, CancellationToken cancellationToken) => ProposeAsync(ToRequest(request), cancellationToken);

    /// <summary>Keeps a replacement as one change of the whole group.</summary>
    private static SettingsRequest ToRequest(ApplyRequest request) => new(request.Id, request.Group, request.View, [new SettingEdit("", SettingEditKind.Set, request.Overrides)], request.Reason);

    public async IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int count;
        lock (Watching)
        {
            Watching.Add(JsonRpcConnection.Current!);
            count = Watching.Count;
        }
        await OnWatch(count).WaitAsync(cancellationToken);
        Assert.IsTrue(Requests.Exists(request => request.Id == id));
        await foreach (SettingsChange state in _now.WatchAsync(cancellationToken))
        {
            yield return OnState(id == _askedId ? state with { NeedsConfirmation = false } : state, count);
            if (state.Result != SettingsResult.Running) yield break;
        }
    }

    public Task ConfirmAsync(string id, CancellationToken cancellationToken)
    {
        if (_expired.Task.IsCompleted) throw new JsonRpcException(SettingsErrorCodes.Undone, "The change is undone already.");
        lock (Confirmed) Confirmed.Add((id, JsonRpcConnection.Current!));
        _confirmed.TrySetResult();
        return OnConfirm().WaitAsync(cancellationToken);
    }

    /// <summary>Describes each group in the same way: a list, a number, a password, networks with a password, and cards with an address.</summary>
    public Task<string> DescribeAsync(string group, CancellationToken cancellationToken) => Task.FromResult($$"""
        {
          "$schema": "http://json-schema.org/draft-07/schema#", "title": "{{group}}", "x-jsonrpc-schema": true, "description": "The network.", "type": "object",
          "properties": {
            "nameServers": { "description": "The name servers.", "type": "array", "maxItems": 3, "items": { "type": "string", "x-format": "IPAddress" }, "default": [] },
            "retries": { "description": "How often it tries.", "type": "integer", "format": "int32", "minimum": 1, "maximum": 10, "default": 3 },
            "password": { "description": "A password.", "type": ["string", "null"], "minLength": 8, "default": null, "writeOnly": true, "x-secret": true, "x-belongs-to": ["retries"] },
            "networks": {
              "description": "The networks.", "type": "object", "default": {},
              "additionalProperties": {
                "description": "A network.", "type": "object", "additionalProperties": false,
                "properties": { "password": { "description": "Its password.", "type": ["string", "null"], "default": null, "writeOnly": true, "x-secret": true } }
              }
            },
            "cards": {
              "description": "The cards.", "type": "object", "maxProperties": 4, "x-key-format": "HardwareAddress", "default": {},
              "additionalProperties": {
                "description": "A card.", "type": "object", "additionalProperties": false, "required": ["address"],
                "properties": { "address": { "description": "Its address.", "type": "string", "x-format": "IPv4Prefix" } }
              }
            },
            "adapters": {
              "description": "The cards of an earlier version.", "type": "object", "x-key-format": "HardwareAddress", "default": {}, "deprecated": true, "x-replaced-by": "cards",
              "additionalProperties": { "description": "A card.", "type": "object", "additionalProperties": false, "properties": { "ip": { "description": "Its address.", "type": "string", "default": "" } } }
            }
          },
          "additionalProperties": false, "x-risk": "LosesConnection"
        }
        """);

    public Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken) =>
        Task.FromResult<SettingMatch[]>(words == "name server" ? [new(Network, "nameServers", "The name servers.")] : []);

    public IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, CancellationToken cancellationToken) => History.ToAsyncEnumerable();

    public Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        SettingProblem[] problems = await Answer(request);
        if (problems.Length > 0) return problems;
        var proposal = new SettingsProposal(7, "melody.devlink", "desk", request.Group, "WeakensSecurity");
        _askedId = request.Id;
        Question = new SettingsQuestion(proposal, View, request.Reason, [.. request.Edits.Select(static edit => new SettingDifference(edit.Path, "A setting.", "set", null, null, null, edit.Value))]);
        _now.Value = new SettingsChange(SettingsResult.Running, "asking", SecondsLeft: 600, Proposal: 7);
        return [];
    }

    /// <summary>Gets the passwords that have arrived, with the edits beside them in <see cref="Requests"/>.</summary>
    internal List<SettingPassword> Passwords { get; } = [];

    public Task<SettingProblem[]> SetPasswordsAsync(PasswordsRequest request, CancellationToken cancellationToken)
    {
        lock (Requests) Passwords.AddRange(request.Passwords);
        return ChangeAsync(new SettingsRequest(request.Id, request.Group, request.View, request.Edits, request.Reason), cancellationToken);
    }

    public Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken cancellationToken) =>
        ProposeAsync(new SettingsRequest(request.Id, request.Group, request.View, [new SettingEdit($"{request.Earlier}", SettingEditKind.Reset)], request.Reason), cancellationToken);

    public async IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return Question is null ? [] : [Question.Proposal];
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken cancellationToken) => Task.FromResult(Find(proposal, View));

    public Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken cancellationToken) =>
        BeginAsync(new SettingsRequest(id, Requests.Exists(request => request.Id == id) ? Question!.Proposal.Group : Find(proposal, view).Proposal.Group, view, []));

    public Task RefuseAsync(int proposal, string view, CancellationToken cancellationToken)
    {
        _ = Find(proposal, view);
        Question = null;
        _now.Value = new SettingsChange(SettingsResult.Refused, "refused", Proposal: 7);
        return Task.CompletedTask;
    }

    private SettingsQuestion Find(int proposal, string view) =>
        Question is { } open && open.Proposal.Number == proposal && open.View == view ? open : throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The question {proposal} is not open any more.");
}
