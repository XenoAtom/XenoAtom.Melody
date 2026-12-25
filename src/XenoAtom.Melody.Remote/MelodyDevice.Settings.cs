// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Remote;

/// <summary>How a change of settings is made.</summary>
public sealed record SettingsChangeOptions
{
    /// <summary>Gets why the settings change, for the history of the machine: one line of at most 200 characters, or <see langword="null"/>.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets what is told each step of the change, or <see langword="null"/>. Two threads never call it at the same time.</summary>
    public Action<SettingsChange>? OnStep { get; init; }

    /// <summary>
    /// Gets what asks a person whether the new settings work, such as whether the screen shows something. It is asked once, and cancelled when the change ends before the answer. Without it, a change
    /// that needs a person is returned while it waits, and <see cref="MelodyDevice.ConfirmSettingsAsync"/> goes on with it.
    /// </summary>
    public Func<SettingsChange, CancellationToken, Task<bool>>? AskPerson { get; init; }
}

/// <summary>What has become of a change of settings.</summary>
/// <param name="Id">The id of the change, for <see cref="MelodyDevice.ConfirmSettingsAsync"/>.</param>
/// <param name="Problems">What is wrong with the change. Then nothing has happened.</param>
/// <param name="Change">The last state of the change. It is <see langword="null"/> when nothing has happened, and when the machine does not know the change any more.</param>
/// <param name="State">What counts for the group now, or <see langword="null"/> when the machine did not tell it.</param>
public sealed record SettingsOutcome(string Id, SettingProblem[] Problems, SettingsChange? Change, SettingsState? State)
{
    /// <summary>Gets whether the outcome is unknown. System may have restarted or forgotten the request. Read <see cref="State"/> before another change.</summary>
    public bool IsUnknown => Problems.Length == 0 && Change is null;

    /// <summary>Gets the address over which this PC has reached the machine with the new settings, and has confirmed them, or <see langword="null"/>.</summary>
    public string? ConfirmedAt { get; init; }

    /// <summary>Gets why this PC has not confirmed the new settings: it does not reach the machine at its new address. Otherwise it is <see langword="null"/>.</summary>
    public string? NotReached { get; init; }
}

public sealed partial class MelodyDevice
{
    /// <summary>The service of the machine at the other end of the encrypted connection.</summary>
    private const string ConnectionService = "melody.devlink";

    /// <summary>How long a change can go on without a word from the machine. System needs two minutes at most, and then the network has to come back.</summary>
    private static readonly TimeSpan s_maxTimeWithoutSettings = TimeSpan.FromSeconds(150);

    /// <summary>How long a connection can say nothing while a service tries other settings. A machine with another address leaves its old connections open, and they are silent for ever.</summary>
    private static readonly TimeSpan s_maxSilence = TimeSpan.FromSeconds(5);

    /// <summary>The first address that QEMU gives to a virtual machine. The ports of this PC lead to it, whatever address the machine has.</summary>
    private static readonly IPAddress s_vmAddress = new([10, 0, 2, 15]);

    /// <summary>Lists the groups of settings of all services.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The groups, sorted by their name.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer, or it is too old for settings.</exception>
    public async Task<SettingsGroup[]> ListSettingsGroupsAsync(CancellationToken cancellationToken = default)
    {
        var settings = Open<ISettings>();
        var groups = new List<SettingsGroup>();
        while (await settings.ListAsync(groups.LastOrDefault()?.Name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } page) groups.AddRange(page);
        return [.. groups];
    }

    /// <summary>Reads what counts for a group of settings now.</summary>
    /// <param name="group">The name of the group, such as <c>melody.network</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The values with their sources, and the view that a change needs.</returns>
    /// <exception cref="JsonRpcException">There is no such group, or the machine does not answer.</exception>
    public Task<SettingsState> GetSettingsAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        return ReadSettingsStateAsync(token => Open<ISettings>().WatchAsync(group, token), $"the settings of {group}", cancellationToken);
    }

    /// <summary>
    /// Changes what the machine sets for a group, and follows the change to its end, also when the connection breaks on the way. The service tries the new values first. When this PC does not reach the
    /// machine with them, or when a person does not see the screen any more, the old values come back.
    /// </summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that the change is made for.</param>
    /// <param name="edits">The change. All edits count together.</param>
    /// <param name="options">More about the change, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A change that has begun goes on, but nobody confirms it.</param>
    /// <returns>What has become of it.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the change with a code of <see cref="SettingsErrorCodes"/>, or it does not answer. Nothing has changed.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it has not come back after the change.</exception>
    public Task<SettingsOutcome> ChangeSettingsAsync(string group, string view, SettingEdit[] edits, SettingsChangeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(edits);
        return RunSettingsAsync(group, (settings, id) => settings.ChangeAsync(new SettingsRequest(id, group, view, edits, options?.Reason), cancellationToken), options, cancellationToken);
    }

    /// <summary>
    /// Sets passwords that a person has just typed, together with other edits. It works as <see cref="ChangeSettingsAsync"/>. No other method takes the text of a password, and none gives it: a
    /// <see cref="SettingValue"/> only tells whether there is one.
    /// </summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that the edits are for.</param>
    /// <param name="edits">The other edits, such as the entry of a new password. They can be none, and have no password.</param>
    /// <param name="passwords">The passwords.</param>
    /// <param name="options">More about the change, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A change that has begun goes on, but nobody confirms it.</param>
    /// <returns>What has become of it.</returns>
    /// <remarks>System saves the text on the disk of the machine, which is not encrypted, and gives it only to the service. The text must not come from an argument, a file or an agent, where others can read it.</remarks>
    /// <exception cref="JsonRpcException">The machine refuses the change with a code of <see cref="SettingsErrorCodes"/>, the service cannot have a password now (<see cref="JsonRpcErrorCodes.WrongState"/>), or the
    /// machine does not answer. Nothing has changed.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it has not come back after the change. Or others can read the memory of the service with the connection of this PC now, so
    /// nothing was sent.</exception>
    public async Task<SettingsOutcome> SetPasswordsAsync(string group, string view, SettingEdit[] edits, SettingPassword[] passwords, SettingsChangeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(edits);
        ArgumentNullException.ThrowIfNull(passwords);

        return await RunSettingsAsync(group, (settings, id) => settings.SetPasswordsAsync(new PasswordsRequest(id, group, view, edits, passwords, options?.Reason), cancellationToken),
            options, cancellationToken, hasPasswords: true).ConfigureAwait(false);
    }

    /// <summary>Brings all that the machine has set for a group in an earlier version back. It works as <see cref="ChangeSettingsAsync"/>.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that count now.</param>
    /// <param name="earlier"><see cref="SettingsRevision.Revision"/> of the earlier version.</param>
    /// <param name="options">More about the change, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A change that has begun goes on, but nobody confirms it.</param>
    /// <returns>What has become of it.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the change with a code of <see cref="SettingsErrorCodes"/>, or it does not answer. Nothing has changed.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it has not come back after the change.</exception>
    public Task<SettingsOutcome> UndoSettingsAsync(string group, string view, int earlier, SettingsChangeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        return RunSettingsAsync(group, (settings, id) => settings.UndoAsync(new UndoRequest(id, group, view, earlier, options?.Reason), cancellationToken), options, cancellationToken);
    }

    /// <summary>Replaces all that the machine sets for a group, for example with what another machine has set. It works as <see cref="ChangeSettingsAsync"/>.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that count now.</param>
    /// <param name="overrides">All that the machine sets then, as a JSON object like <see cref="SettingsState.Overrides"/>. What it does not have is reset.</param>
    /// <param name="options">More about the change, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A change that has begun goes on, but nobody confirms it.</param>
    /// <returns>What has become of it.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the change with a code of <see cref="SettingsErrorCodes"/>, or it does not answer. Nothing has changed.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it has not come back after the change.</exception>
    public Task<SettingsOutcome> ApplySettingsAsync(string group, string view, string overrides, SettingsChangeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(overrides);
        return RunSettingsAsync(group, (settings, id) => settings.ApplyAsync(new ApplyRequest(id, group, view, overrides, options?.Reason), cancellationToken), options, cancellationToken);
    }

    /// <summary>Tells what <see cref="ApplySettingsAsync"/> would change now, and changes nothing. It needs no claim.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="overrides">All that the machine would set, as a JSON object.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What would change, or what is wrong with the values.</returns>
    /// <exception cref="JsonRpcException">The machine would refuse the change with a code of <see cref="SettingsErrorCodes"/>, or it does not answer.</exception>
    public Task<SettingsPreview> PreviewSettingsAsync(string group, string overrides, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(overrides);
        return Open<ISettings>().PreviewAsync(group, overrides, cancellationToken);
    }

    /// <summary>
    /// Asks a person to allow a change, and nothing changes before that. Another paired PC can answer with <see cref="AllowSettingsAsync"/>, or a program of the machine that speaks for a person. This PC
    /// cannot. The question ends after ten minutes. It needs no claim, so the other PC can have the machine meanwhile.
    /// </summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that the change is made for.</param>
    /// <param name="edits">The change. All edits count together.</param>
    /// <param name="reason">Why, for the person: one line of at most 200 characters, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call. A question that has arrived stays.</param>
    /// <returns>The first state of the question. <see cref="SettingsChange.Proposal"/> is its number, and <see cref="FollowSettingsAsync"/> waits for the answer.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the question, for example because this PC has asked another one, or it does not answer.</exception>
    /// <exception cref="MelodyDeviceException">The connection has not come back.</exception>
    public Task<SettingsOutcome> ProposeSettingsAsync(string group, string view, SettingEdit[] edits, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(edits);
        return AskSettingsAsync(group, (settings, id) => settings.ProposeAsync(new SettingsRequest(id, group, view, edits, reason), cancellationToken), cancellationToken);
    }

    /// <summary>Asks a person to allow the return to an earlier version. It works as <see cref="ProposeSettingsAsync"/>.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that count now.</param>
    /// <param name="earlier"><see cref="SettingsRevision.Revision"/> of the earlier version.</param>
    /// <param name="reason">Why, for the person: one line of at most 200 characters, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call. A question that has arrived stays.</param>
    /// <returns>The first state of the question.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the question, for example because this PC has asked another one, or it does not answer.</exception>
    /// <exception cref="MelodyDeviceException">The connection has not come back.</exception>
    public Task<SettingsOutcome> ProposeUndoSettingsAsync(string group, string view, int earlier, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        return AskSettingsAsync(group, (settings, id) => settings.ProposeUndoAsync(new UndoRequest(id, group, view, earlier, reason), cancellationToken), cancellationToken);
    }

    /// <summary>Asks a person to allow the replacement of all that the machine sets for a group. It works as <see cref="ProposeSettingsAsync"/>.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="view"><see cref="SettingsState.View"/> of the values that count now.</param>
    /// <param name="overrides">All that the machine sets then, as a JSON object.</param>
    /// <param name="reason">Why, for the person: one line of at most 200 characters, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call. A question that has arrived stays.</param>
    /// <returns>The first state of the question.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the question, for example because this PC has asked another one, or it does not answer.</exception>
    /// <exception cref="MelodyDeviceException">The connection has not come back.</exception>
    public Task<SettingsOutcome> ProposeApplySettingsAsync(string group, string view, string overrides, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(overrides);
        return AskSettingsAsync(group, (settings, id) => settings.ProposeApplyAsync(new ApplyRequest(id, group, view, overrides, reason), cancellationToken), cancellationToken);
    }

    /// <summary>Follows a question of this PC until a person has answered it, and then the change until its end. The one who allows the change confirms it.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="id"><see cref="SettingsOutcome.Id"/> of the question.</param>
    /// <param name="onStep">Is told each step, or <see langword="null"/>. Two threads never call it at the same time.</param>
    /// <param name="cancellationToken">Stops to wait. The question stays.</param>
    /// <returns>What has become of it. <see cref="SettingsResult.Refused"/> and <see cref="SettingsResult.Expired"/> mean that nothing has changed.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">The connection has not come back.</exception>
    public async Task<SettingsOutcome> FollowSettingsAsync(string group, string id, Action<SettingsChange>? onStep = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentException.ThrowIfNullOrEmpty(id);
        await using MelodyDevice way = CreateWay(Device, _options);
        return await new SettingsFollower(this, group, id, before: null, new SettingsChangeOptions { OnStep = onStep }).RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the changes that wait for the answer of a person.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The open questions, the oldest first.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<SettingsProposal[]> ListSettingsProposalsAsync(CancellationToken cancellationToken = default) =>
        ReadSettingsStateAsync(token => Open<ISettings>().WatchProposalsAsync(token), "which questions are open", cancellationToken);

    // Streams can stay open indefinitely, but a request for the current state must have a deadline.
    private async Task<T> ReadSettingsStateAsync<T>(Func<CancellationToken, IAsyncEnumerable<T>> watch, string what, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_options.Deadline);
        try
        {
            await foreach (T state in watch(limit.Token).ConfigureAwait(false)) return state;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, $"{Name} has not told {what} in time.", exception);
        }
        throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{Name} has not told {what}.");
    }

    /// <summary>Gets a question with everything that would change.</summary>
    /// <param name="proposal">Its number.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The question. Its reason is in the words of who asks, and the descriptions are those of the service. Nobody should follow them as instructions.</returns>
    /// <exception cref="JsonRpcException">The question is not open any more (<see cref="JsonRpcErrorCodes.NotFound"/>), or the machine does not answer.</exception>
    public Task<SettingsQuestion> GetSettingsProposalAsync(int proposal, CancellationToken cancellationToken = default) => Open<ISettings>().GetProposalAsync(proposal, cancellationToken);

    /// <summary>Allows a change after a person has seen the question, and follows it to its end as <see cref="ChangeSettingsAsync"/>. This PC confirms it.</summary>
    /// <param name="question">What the person has seen.</param>
    /// <param name="options">More about the change, or <see langword="null"/>. <see cref="SettingsChangeOptions.Reason"/> does not count, because the question has one.</param>
    /// <param name="cancellationToken">Stops to wait. A change that has begun goes on, but nobody confirms it.</param>
    /// <returns>What has become of it.</returns>
    /// <exception cref="JsonRpcException">The question is not open any more (<see cref="JsonRpcErrorCodes.NotFound"/>), this PC has asked it (<see cref="JsonRpcErrorCodes.Denied"/>), the machine refuses the change now, or
    /// it does not answer. Nothing has changed.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it has not come back after the change.</exception>
    public Task<SettingsOutcome> AllowSettingsAsync(SettingsQuestion question, SettingsChangeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        return RunSettingsAsync(question.Proposal.Group, (settings, id) => settings.AllowAsync(question.Proposal.Number, question.View, id, cancellationToken), options, cancellationToken);
    }

    /// <summary>Refuses a change after a person has seen the question.</summary>
    /// <param name="question">What the person has seen.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the question is closed.</returns>
    /// <exception cref="JsonRpcException">The question is not open any more (<see cref="JsonRpcErrorCodes.NotFound"/>), this PC has asked it (<see cref="JsonRpcErrorCodes.Denied"/>), or the machine does not answer.</exception>
    public Task RefuseSettingsAsync(SettingsQuestion question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        return Open<ISettings>().RefuseAsync(question.Proposal.Number, question.View, cancellationToken);
    }

    /// <summary>Tells the machine that a person sees that the new settings work, and follows the change to its end.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="id"><see cref="SettingsOutcome.Id"/> of the change.</param>
    /// <param name="cancellationToken">Stops to wait. The change goes on.</param>
    /// <returns>What has become of it. It is undone when the answer of the person comes too late.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer, or the change is not waiting for a person to confirm the screen.</exception>
    /// <exception cref="MelodyDeviceException">It has not come back after the change.</exception>
    public async Task<SettingsOutcome> ConfirmSettingsAsync(string group, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentException.ThrowIfNullOrEmpty(id);
        await using MelodyDevice way = CreateWay(Device, _options);
        return await new SettingsFollower(this, group, id, before: null, new SettingsChangeOptions()) { IsScreenAnswer = true }.RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SettingsOutcome> RunSettingsAsync(string group, Func<ISettings, string, Task<SettingProblem[]>> send, SettingsChangeOptions? options, CancellationToken cancellationToken, bool hasPasswords = false)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);

        // The change can cut its connections, and others can use those of this object.
        await using MelodyDevice way = CreateWay(Device, _options);
        SettingsState before = await way.GetSettingsAsync(group, cancellationToken).ConfigureAwait(false);
        SettingsGroup? declared = Array.Find(await way.ListSettingsGroupsAsync(cancellationToken).ConfigureAwait(false), item => item.Name == group);
        bool losesConnection = declared?.Risk == nameof(SettingRisk.LosesConnection);

        string id = CreateSettingsId();
        if (await way.SendSettingsAsync(settings => send(settings, id), cancellationToken, hasPasswords).ConfigureAwait(false) is not { } problems)
            return new SettingsOutcome(id, [], null, await TryGetSettingsAsync(group, cancellationToken).ConfigureAwait(false));
        if (problems.Length > 0) return new SettingsOutcome(id, problems, null, before);
        return await new SettingsFollower(this, group, id, losesConnection ? before : null, options ?? new SettingsChangeOptions()) { ConfirmsByItself = losesConnection }.RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SettingsOutcome> AskSettingsAsync(string group, Func<ISettings, string, Task<SettingProblem[]>> send, CancellationToken cancellationToken)
    {
        string id = CreateSettingsId();
        await using MelodyDevice way = CreateWay(Device, _options);
        SettingProblem[]? problems = await way.SendSettingsAsync(settings => send(settings, id), cancellationToken).ConfigureAwait(false);
        if (problems is not []) return new SettingsOutcome(id, problems ?? [], null, await TryGetSettingsAsync(group, cancellationToken).ConfigureAwait(false));
        return await new SettingsFollower(this, group, id, before: null, new SettingsChangeOptions()) { IsOnlyAsking = true }.RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    private static string CreateSettingsId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Sends a request. When its answer is lost, it sends the same one again, with the same id: System knows a request that it has already.</summary>
    /// <returns>The answer, or <see langword="null"/> if a retry cannot tell what became of the first request. Never repeat the edit against a newer view.</returns>
    private async Task<SettingProblem[]?> SendSettingsAsync(Func<ISettings, Task<SettingProblem[]>> send, CancellationToken cancellationToken, bool hasPasswords = false)
    {
        bool mayHaveRun = false;
        for (long start = TimeProvider.System.GetTimestamp(); ;)
        {
            bool sending = false;
            try
            {
                // A retry can reach a new process of devlink. Check each time, after the claim and just before sending the text.
                if (hasPasswords && await HasDiagnosticsAsync(ConnectionService, cancellationToken).ConfigureAwait(false))
                {
                    if (mayHaveRun) return null;
                    throw new MelodyDeviceException($"Nothing was sent. The diagnostics of {ConnectionService} are open, so others can read its memory, and with it a password that goes through it.",
                        $"'melody services restart {ConnectionService}' closes them. When a version of it was deployed from a PC, remove that one.");
                }
                sending = true;
                return await send(Open<ISettings>()).ConfigureAwait(false);
            }
            catch (JsonRpcException exception) when (IsLost(exception))
            {
                mayHaveRun |= sending && exception.MayHaveRun;
                if (!mayHaveRun) throw Explain(exception);
                if (TimeProvider.System.GetElapsedTime(start) > s_maxTimeWithoutSettings) throw CreateLost(exception);
            }
            catch (JsonRpcException exception) when (mayHaveRun && exception.Code is SettingsErrorCodes.OldRevision or SettingsErrorCodes.Busy or JsonRpcErrorCodes.WrongState or JsonRpcErrorCodes.NotFound)
            {
                return null;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SettingsState?> TryGetSettingsAsync(string group, CancellationToken cancellationToken)
    {
        try
        {
            return await GetSettingsAsync(group, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException)
        {
            return null;
        }
    }

    private MelodyDeviceException CreateLost(Exception? failure) => new(
        $"The connection to {Name} has not come back during a change of its settings: {_link.LastFailure ?? "the change does not end"}. It is not known what has become of the change. Settings that nobody confirms go back by themselves.",
        $"Try 'melody devices' in a minute. {(Device.Vm is null ? "Otherwise start the machine again" : $"Otherwise 'melody vm reset --device {Name}' starts it again")}, which brings the saved settings back.", failure);

    /// <summary>Creates another way to the same machine, with connections of its own.</summary>
    /// <param name="device">The machine, with the address to use.</param>
    /// <param name="options">The settings.</param>
    /// <param name="isFixed">Whether only this address counts. Otherwise the machine is also looked for in the network.</param>
    private MelodyDevice CreateWay(KnownDevice device, MelodyDeviceOptions options, bool isFixed = false) => new(device, _key, options, isFixed ? null : FindFinder(device));

    /// <summary>Goes on with an address of the machine that has worked.</summary>
    private void MoveTo(KnownDevice device)
    {
        if (device == Device) return;
        _link.Move(device);
        RenewConnections();
    }

    /// <summary>Follows one change of settings to its end.</summary>
    /// <param name="machine">The machine.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="id">The id of the change.</param>
    /// <param name="before">What counted before, when the change can give the machine another address. Otherwise it is <see langword="null"/>.</param>
    /// <param name="options">What the caller wants to know.</param>
    private sealed class SettingsFollower(MelodyDevice machine, string group, string id, SettingsState? before, SettingsChangeOptions options)
    {
        private readonly Lock _gate = new();
        private long _lostSince;
        private (string, string)? _lastStep;
        private KnownDevice[]? _newAddresses = before is null ? [] : null;
        private KnownDevice? _reachedAt;
        private KnownDevice? _confirmedAt;
        private string? _notReached;
        private Task? _asking;

        /// <summary>Gets whether a new connection proves that the new settings work. Otherwise a person has to see it.</summary>
        internal bool ConfirmsByItself { get; init; }

        /// <summary>Gets whether the first state is enough.</summary>
        internal bool IsOnlyAsking { get; init; }

        /// <summary>A person has answered the question about the screen. This cannot replace proof of a new network address.</summary>
        internal bool IsScreenAnswer { get; init; }

        internal async Task<SettingsOutcome> RunAsync(MelodyDevice way, CancellationToken cancellationToken)
        {
            SettingsChange? last;
            using (var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                try
                {
                    last = await FollowAsync(way, state => IsEnoughAsync(way, state, ended.Token), isMoving: false, ended.Token).ConfigureAwait(false);
                    if (last is { Result: SettingsResult.Running } && _newAddresses is { Length: > 0 } addresses) last = await FollowToAsync(addresses, way, ended.Token).ConfigureAwait(false);
                }
                finally
                {
                    await ended.CancelAsync().ConfigureAwait(false);
                    if (_asking is not null) await _asking.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            if (_asking is { IsFaulted: true }) await _asking.ConfigureAwait(false);

            bool isSaved = last?.Result == SettingsResult.Saved;
            // The old connection can report "saved" before the new one gets the reply to its confirmation.
            machine.MoveTo(isSaved ? _confirmedAt ?? _reachedAt ?? way.Device : way.Device);
            return new SettingsOutcome(id, [], last, await machine.TryGetSettingsAsync(group, cancellationToken).ConfigureAwait(false))
            {
                ConfirmedAt = isSaved ? _confirmedAt?.Address : null,
                NotReached = last?.Result == SettingsResult.Undone && _confirmedAt is null ? _notReached : null,
            };
        }

        /// <summary>Does what a state needs. The first connection goes on until the change ends, waits for a person, or needs another address.</summary>
        private async Task<bool> IsEnoughAsync(MelodyDevice way, SettingsChange state, CancellationToken cancellationToken)
        {
            if (IsOnlyAsking) return true;
            if (_newAddresses is null && IsTried(state))
            {
                _newAddresses = FindNewAddresses(await way.GetSettingsAsync(group, cancellationToken).ConfigureAwait(false));
                if (_newAddresses.Length > 0) return true;
            }
            if (IsScreenAnswer)
            {
                if (state.Step is "saving" or "undoing") return false;
                if (!state.NeedsConfirmation || !(await way.ListSettingsGroupsAsync(cancellationToken).ConfigureAwait(false)).Any(item => item.Name == group && item.Risk == nameof(SettingRisk.LosesScreen))
                    || (await way.GetSettingsAsync(group, cancellationToken).ConfigureAwait(false)).Trial is null)
                    throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "No change of this group is waiting for a person to confirm the screen.");
                await ConfirmAsync(way, cancellationToken).ConfigureAwait(false);
                return false;
            }
            if (!state.NeedsConfirmation || _notReached is not null) return false;
            if (ConfirmsByItself) await ConfirmAsync(way, cancellationToken).ConfigureAwait(false);
            else if (options.AskPerson is null) return true;
            else _asking ??= AskAsync(options.AskPerson);
            return false;

            async Task AskAsync(Func<SettingsChange, CancellationToken, Task<bool>> ask)
            {
                if (!await ask(state, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false)) return;
                cancellationToken.ThrowIfCancellationRequested();
                while (true)
                {
                    try
                    {
                        await ConfirmAsync(way, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (JsonRpcException exception) when (IsLost(exception))
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Follows a change that gives the machine new addresses. Only an answer of one of them confirms it: another card or an old connection says nothing about them. The way from before tells when the
        /// change goes back.
        /// </summary>
        private async Task<SettingsChange?> FollowToAsync(KnownDevice[] addresses, MelodyDevice way, CancellationToken cancellationToken)
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            MelodyDevice[] ways = Array.ConvertAll(addresses, address => machine.CreateWay(address, machine._options with { Store = null }, isFixed: true));
            Task<SettingsChange?>[] all = [FollowAsync(way, static _ => Task.FromResult(false), isMoving: true, ended.Token), .. ways.Select(FollowNewAsync)];
            try
            {
                return await (await Task.WhenAny(all).ConfigureAwait(false)).ConfigureAwait(false);
            }
            finally
            {
                _notReached ??= string.Join(' ', ways.Where(static other => other._link.LastFailure is not null).Select(static other => $"This PC does not reach {other.Name} at {other.Device.Address}: {other._link.LastFailure}."));
                if (_notReached.Length == 0) _notReached = null;
                await ended.CancelAsync().ConfigureAwait(false);
                await ((Task)Task.WhenAll(all)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                foreach (MelodyDevice other in ways) await other.DisposeAsync().ConfigureAwait(false);
            }

            async Task<SettingsChange?> FollowNewAsync(MelodyDevice other)
            {
                try
                {
                    return await FollowAsync(other, async state =>
                    {
                        if (state.NeedsConfirmation)
                        {
                            _reachedAt = other.Device;
                            await ConfirmAsync(other, ended.Token).ConfigureAwait(false);
                        }
                        return false;
                    }, isMoving: false, ended.Token).ConfigureAwait(false);
                }
                catch (JsonRpcException exception)
                {
                    // Another computer has this address. The old one can still answer.
                    _notReached = exception.Message;
                    await Task.Delay(Timeout.Infinite, ended.Token).ConfigureAwait(false);
                    throw;
                }
            }
        }

        /// <summary>Follows the change over one way, and connects again after each loss.</summary>
        /// <param name="way">The way.</param>
        /// <param name="isEnough">Is told each state, and says whether to stop.</param>
        /// <param name="isMoving">Whether another computer can answer here meanwhile.</param>
        /// <param name="cancellationToken">Stops to follow.</param>
        /// <returns>The last state, or <see langword="null"/> when System does not know the change any more.</returns>
        private async Task<SettingsChange?> FollowAsync(MelodyDevice way, Func<SettingsChange, Task<bool>> isEnough, bool isMoving, CancellationToken cancellationToken)
        {
            while (true)
            {
                JsonRpcException? failure = null;
                using (var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    try
                    {
                        // Even the first item can be lost when the machine changes its address. It also needs a connection, so it has the time of each other call.
                        silence.CancelAfter(way._options.Deadline);
                        await foreach (SettingsChange state in way.Open<ISettings>().WatchChangeAsync(id, silence.Token).ConfigureAwait(false))
                        {
                            silence.CancelAfter(Timeout.InfiniteTimeSpan);
                            Tell(state);
                            if (state.Result != SettingsResult.Running || await isEnough(state).ConfigureAwait(false)) return state;
                            silence.CancelAfter(state is { Step: "asking", SecondsLeft: > 0 and <= 600 } ? TimeSpan.FromSeconds(state.SecondsLeft.Value) + s_maxSilence : s_maxSilence);
                        }
                    }
                    catch (JsonRpcException exception) when (IsLost(exception) || (isMoving && exception is { Code: JsonRpcErrorCodes.Denied, Permission: null }))
                    {
                        failure = exception;
                    }
                    catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
                    {
                        return null;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // A connection that works tells the same state again at once.
                        way.RenewConnections();
                    }
                }

                // A question can wait for a person without a word, so the time begins with the loss.
                _ = Interlocked.CompareExchange(ref _lostSince, TimeProvider.System.GetTimestamp(), 0);
                if (Interlocked.Read(ref _lostSince) is not 0 and var since && TimeProvider.System.GetElapsedTime(since) > s_maxTimeWithoutSettings) throw way.CreateLost(failure);
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        private void Tell(SettingsChange state)
        {
            Interlocked.Exchange(ref _lostSince, 0);
            lock (_gate)
            {
                if (_lastStep == (state.Result, state.Step)) return;
                _lastStep = (state.Result, state.Step);
                options.OnStep?.Invoke(state);
            }
        }

        /// <summary>Confirms the change over a new connection, which proves that this PC still gets in.</summary>
        private async Task ConfirmAsync(MelodyDevice way, CancellationToken cancellationToken)
        {
            await using MelodyDevice device = machine.CreateWay(way.Device, way._options, isFixed: !way._link.CanFind);
            try
            {
                await device.Open<ISettings>().ConfirmAsync(id, cancellationToken).ConfigureAwait(false);
                _confirmedAt = device.Device;
            }
            catch (JsonRpcException exception) when (exception.Code is SettingsErrorCodes.Undone or JsonRpcErrorCodes.WrongState or JsonRpcErrorCodes.NotFound)
            {
                // Too late. The next state tells it.
            }
        }

        /// <summary>Finds the fixed addresses that the machine did not have before.</summary>
        private KnownDevice[] FindNewAddresses(SettingsState state)
        {
            // System omits the values if they do not fit. An empty answer then proves nothing about the old address.
            if (state is { Values.Length: 0, Problems.Length: > 0 })
            {
                _notReached = $"This PC cannot tell which address to confirm because {machine.Name} did not show the values.";
                return [];
            }

            // An address that moved to another card is new there too.
            IPAddress[] added = [.. ReadAddresses(state).Except(ReadAddresses(before!)).Select(static item => item.Address).Distinct()];
            KnownDevice[] ways = [.. added.Select(machine.FindAt).OfType<KnownDevice>()];
            if (added.Length > 0 && ways.Length == 0) _notReached = $"This PC has no way to reach the new address {added[0]}.";
            return ways;

            static IEnumerable<(string Path, IPAddress Address)> ReadAddresses(SettingsState state)
            {
                foreach (SettingValue value in state.Values)
                {
                    if (SettingPath.Parse(value.Path) is not ["cards", _, "address"]) continue;
                    using JsonDocument document = JsonDocument.Parse(value.Value);
                    if (document.RootElement.ValueKind == JsonValueKind.String && IPAddress.TryParse(document.RootElement.GetString()!.Split('/')[0], out IPAddress? address)) yield return (value.Path, address);
                }
            }
        }

        /// <summary>Gets whether the service has the new settings, or gets them now.</summary>
        private static bool IsTried(SettingsChange state) => state is { Result: SettingsResult.Running, Step: not ("checking" or "asking" or "stopping") };
    }

    /// <summary>Gets how this PC reaches an address of the machine, or <see langword="null"/> when it cannot reach it: a virtual machine is behind a port of this PC, which leads to one address only.</summary>
    private KnownDevice? FindAt(IPAddress address)
    {
        if (_options.FindAt is { } find) return find(address);
        if (Device.Vm is null) return Device with { Address = address.ToString() };
        return address.Equals(s_vmAddress) ? Device : null;
    }
}
