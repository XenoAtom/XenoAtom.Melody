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

    /// <summary>Gets the requests that have arrived, also those that are the same.</summary>
    internal List<SettingsRequest> Requests { get; } = [];

    /// <summary>Gets the ids that were confirmed, with the connection of each one.</summary>
    internal List<(string Id, JsonRpcConnection Connection)> Confirmed { get; } = [];

    /// <summary>Gets the connections that have followed a change.</summary>
    internal List<JsonRpcConnection> Watching { get; } = [];

    /// <summary>Gets or sets what counts before a change, and while it is tried.</summary>
    internal (SettingValue[] Before, SettingValue[] Tried) Values { get; set; } = ([], []);

    internal string View { get; set; } = "1-1";

    /// <summary>Gets or sets the answer to a request, which comes after it was stored.</summary>
    internal Func<SettingsRequest, Task<SettingProblem[]>> Answer { get; set; } = static _ => Task.FromResult<SettingProblem[]>([]);

    /// <summary>Gets or sets what happens when a client follows a change, such as an error. It gets the number of the call, from 1.</summary>
    internal Func<int, Task> OnWatch { get; set; } = static _ => Task.CompletedTask;

    /// <summary>Gets or sets what happens when the service gets the new values.</summary>
    internal Func<Task> OnTry { get; set; } = static () => Task.CompletedTask;

    /// <summary>Lets the time for a confirmation end.</summary>
    internal void Expire() => _expired.TrySetResult();

    public Task<SettingsGroup[]> ListAsync(string? after, CancellationToken cancellationToken) => Task.FromResult<SettingsGroup[]>(after switch
    {
        null => [new(Display, Display, "The screen.", "LosesScreen", false), new(Network, Network, "The network.", "LosesConnection", false)],
        Network => [new(Time, Time, "The time.", "None", false)],
        _ => [],
    });

    public async IAsyncEnumerable<SettingsState> WatchAsync(string group, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (group is not (Network or Display or Time)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no group '{group}'.");
        SettingsChange now = _now.Value;
        bool isTried = now is { Result: SettingsResult.Running, Step: not "checking" } or { Result: SettingsResult.Saved };
        yield return new SettingsState(group, now.Revision ?? 12, View, "{}", isTried ? Values.Tried : Values.Before, []);
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public async Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        SettingProblem[] problems = await Answer(request);
        if (problems.Length == 0) _running ??= RunAsync(request.Group);
        return problems;
    }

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

    public async IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int count;
        lock (Watching)
        {
            Watching.Add(JsonRpcConnection.Current!);
            count = Watching.Count;
        }
        await OnWatch(count).WaitAsync(cancellationToken);
        Assert.AreEqual(Requests[^1].Id, id);
        await foreach (SettingsChange state in _now.WatchAsync(cancellationToken))
        {
            yield return state;
            if (state.Result != SettingsResult.Running) yield break;
        }
    }

    public Task ConfirmAsync(string id, CancellationToken cancellationToken)
    {
        if (_expired.Task.IsCompleted) throw new JsonRpcException(SettingsErrorCodes.Undone, "The change is undone already.");
        lock (Confirmed) Confirmed.Add((id, JsonRpcConnection.Current!));
        _confirmed.TrySetResult();
        return Task.CompletedTask;
    }

    public Task<string> DescribeAsync(string group, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RefuseAsync(int proposal, string view, CancellationToken cancellationToken) => throw new NotSupportedException();
}
