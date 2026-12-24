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
    /// <summary>Gets whether nobody knows what has become of the change, because System has started again meanwhile. <see cref="State"/> shows what counts now. Read it before another change.</summary>
    public bool IsUnknown => Problems.Length == 0 && Change is null;

    /// <summary>Gets the address over which this PC has reached the machine with the new settings, and has confirmed them, or <see langword="null"/>.</summary>
    public string? ConfirmedAt { get; init; }

    /// <summary>Gets why this PC has not confirmed the new settings: it does not reach the machine at its new address. Otherwise it is <see langword="null"/>.</summary>
    public string? NotReached { get; init; }
}

public sealed partial class MelodyDevice
{
    /// <summary>How long a change can go on without a word from the machine. System needs two minutes at most, and then the network has to come back.</summary>
    private static readonly TimeSpan s_maxTimeWithoutSettings = TimeSpan.FromSeconds(150);

    /// <summary>How long a connection can say nothing while a service tries other settings. A machine with another address leaves its old connections open, and they are silent for ever.</summary>
    private static readonly TimeSpan s_maxSilence = TimeSpan.FromSeconds(5);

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
    public async Task<SettingsState> GetSettingsAsync(string group, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        await foreach (SettingsState state in Open<ISettings>().WatchAsync(group, cancellationToken).ConfigureAwait(false)) return state;
        throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{Name} has not told the settings of {group}.");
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

    /// <summary>Tells the machine that a person sees that the new settings work, and follows the change to its end.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="id"><see cref="SettingsOutcome.Id"/> of the change.</param>
    /// <param name="cancellationToken">Stops to wait. The change goes on.</param>
    /// <returns>What has become of it. It is undone when the answer of the person comes too late.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">It has not come back after the change.</exception>
    public async Task<SettingsOutcome> ConfirmSettingsAsync(string group, string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentException.ThrowIfNullOrEmpty(id);
        await using MelodyDevice way = CreateWay(Device, _options);
        return await new SettingsFollower(this, group, id, before: null, new SettingsChangeOptions { AskPerson = static (_, _) => Task.FromResult(true) }).RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SettingsOutcome> RunSettingsAsync(string group, Func<ISettings, string, Task<SettingProblem[]>> send, SettingsChangeOptions? options, CancellationToken cancellationToken)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);

        // The change can cut its connections, and others can use those of this object.
        await using MelodyDevice way = CreateWay(Device, _options);
        SettingsState before = await way.GetSettingsAsync(group, cancellationToken).ConfigureAwait(false);
        SettingsGroup? declared = Array.Find(await way.ListSettingsGroupsAsync(cancellationToken).ConfigureAwait(false), item => item.Name == group);
        bool losesConnection = declared?.Risk == nameof(SettingRisk.LosesConnection);

        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        if (await way.SendSettingsAsync(settings => send(settings, id), cancellationToken).ConfigureAwait(false) is not { } problems)
            return new SettingsOutcome(id, [], null, await TryGetSettingsAsync(group, cancellationToken).ConfigureAwait(false));
        if (problems.Length > 0) return new SettingsOutcome(id, problems, null, before);
        return await new SettingsFollower(this, group, id, losesConnection ? before : null, options ?? new SettingsChangeOptions()) { ConfirmsByItself = losesConnection }.RunAsync(way, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a request. When its answer is lost, it sends the same one again, with the same id: System knows a request that it has already.</summary>
    /// <returns>The answer, or <see langword="null"/> when System has started again meanwhile. Then nobody knows whether the first request has done something, and another one could do it twice.</returns>
    private async Task<SettingProblem[]?> SendSettingsAsync(Func<ISettings, Task<SettingProblem[]>> send, CancellationToken cancellationToken)
    {
        bool mayHaveRun = false;
        for (long start = TimeProvider.System.GetTimestamp(); ;)
        {
            try
            {
                return await send(Open<ISettings>()).ConfigureAwait(false);
            }
            catch (JsonRpcException exception) when (IsLost(exception))
            {
                mayHaveRun |= exception.MayHaveRun;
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
        private long _lastSeen = TimeProvider.System.GetTimestamp();
        private (string, string)? _lastStep;
        private KnownDevice[]? _newAddresses = before is null ? [] : null;
        private KnownDevice? _confirmedAt;
        private string? _notReached;
        private Task? _asking;

        /// <summary>Gets whether a new connection proves that the new settings work. Otherwise a person has to see it.</summary>
        internal bool ConfirmsByItself { get; init; }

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
            machine.MoveTo(isSaved && _confirmedAt is not null ? _confirmedAt : way.Device);
            return new SettingsOutcome(id, [], last, await machine.TryGetSettingsAsync(group, cancellationToken).ConfigureAwait(false))
            {
                ConfirmedAt = isSaved ? _confirmedAt?.Address : null,
                NotReached = last?.Result == SettingsResult.Undone && _confirmedAt is null ? _notReached : null,
            };
        }

        /// <summary>Does what a state needs. The first connection goes on until the change ends, waits for a person, or needs another address.</summary>
        private async Task<bool> IsEnoughAsync(MelodyDevice way, SettingsChange state, CancellationToken cancellationToken)
        {
            if (_newAddresses is null && IsTried(state))
            {
                _newAddresses = FindNewAddresses(await way.GetSettingsAsync(group, cancellationToken).ConfigureAwait(false));
                if (_newAddresses.Length > 0) return true;
            }
            if (!state.NeedsConfirmation) return false;
            if (ConfirmsByItself) await ConfirmAsync(way, cancellationToken).ConfigureAwait(false);
            else if (options.AskPerson is null) return true;
            else _asking ??= AskAsync(options.AskPerson);
            return false;

            async Task AskAsync(Func<SettingsChange, CancellationToken, Task<bool>> ask)
            {
                if (!await ask(state, cancellationToken).ConfigureAwait(false)) return;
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
                        if (state.NeedsConfirmation) await ConfirmAsync(other, ended.Token).ConfigureAwait(false);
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
                        await foreach (SettingsChange state in way.Open<ISettings>().WatchChangeAsync(id, silence.Token).ConfigureAwait(false))
                        {
                            silence.CancelAfter(Timeout.InfiniteTimeSpan);
                            Tell(state);
                            if (state.Result != SettingsResult.Running || await isEnough(state).ConfigureAwait(false)) return state;
                            if (IsTried(state)) silence.CancelAfter(s_maxSilence);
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
                if (TimeProvider.System.GetElapsedTime(Volatile.Read(ref _lastSeen)) > s_maxTimeWithoutSettings) throw way.CreateLost(failure);
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        private void Tell(SettingsChange state)
        {
            Volatile.Write(ref _lastSeen, TimeProvider.System.GetTimestamp());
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
            HashSet<IPAddress> old = [.. ReadAddresses(before!)];
            return [.. ReadAddresses(state).Distinct().Where(address => !old.Contains(address)).Select(machine.FindAt).OfType<KnownDevice>()];

            static IEnumerable<IPAddress> ReadAddresses(SettingsState state)
            {
                foreach (SettingValue value in state.Values)
                {
                    if (SettingPath.Parse(value.Path) is not ["cards", _, "address"]) continue;
                    using JsonDocument document = JsonDocument.Parse(value.Value);
                    if (document.RootElement.ValueKind == JsonValueKind.String && IPAddress.TryParse(document.RootElement.GetString()!.Split('/')[0], out IPAddress? address)) yield return address;
                }
            }
        }

        /// <summary>Gets whether the service has the new settings, or gets them now.</summary>
        private static bool IsTried(SettingsChange state) => state is { Result: SettingsResult.Running, Step: not ("checking" or "stopping") };
    }

    /// <summary>Gets how this PC reaches an address of the machine, or <see langword="null"/> when it always has the same way: QEMU keeps the port of a virtual machine.</summary>
    private KnownDevice? FindAt(IPAddress address) => _options.FindAt is { } find ? find(address) : Device.Vm is null ? Device with { Address = address.ToString() } : null;
}
