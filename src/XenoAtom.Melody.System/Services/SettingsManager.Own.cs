// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// A service that changes its own settings while it runs. The change goes through the same gate, the same checks and the same steps as each other one, see SettingsManager.Changing. Only three things are
// different, and they are here: who may ask for it, how often, and that the process uses the new values without a new start.
internal sealed partial class SettingsManager
{
    /// <summary>How long the process has until it uses the new values.</summary>
    internal static readonly TimeSpan UseTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How many changes a service can make one after the other. Each one writes on the disk, and nobody else can change anything meanwhile.</summary>
    internal const int MaxOwnChanges = 10;

    /// <summary>After this time, it can make one more.</summary>
    internal static readonly TimeSpan OwnChangeInterval = TimeSpan.FromMinutes(5);

    // For each owner, when all of its changes are possible again. A new process of the service changes nothing about it.
    private readonly Dictionary<(string Service, string? Signer), TimeSpan> _ownChanges = [];

    /// <summary>Changes the settings of a service for this service itself, see <see cref="IMelodySystem.ChangeSettingsAsync"/>. On the loop.</summary>
    /// <param name="request">The change.</param>
    /// <param name="service">The id of the service, which System knows from the connection.</param>
    /// <param name="process">The process at the other end of the connection.</param>
    /// <returns>What is wrong with the change, or the values that the process has to use now.</returns>
    /// <exception cref="JsonRpcException">As for <see cref="ISettings.ChangeAsync"/>. Or the group belongs to somebody else (<see cref="JsonRpcErrorCodes.NotFound"/>), or the service has made too many changes
    /// (<see cref="JsonRpcErrorCodes.Exhausted"/>).</exception>
    internal async Task<ServiceSettingsAnswer> ChangeOwnAsync(ServiceSettingsRequest request, string service, IMelodyProcess process)
    {
        CountOwnChange(service);
        if (request.Edits is null || request.Group is null) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "A change needs a group and its edits.");
        if (FindHolder(request.Group) is not ServiceHolder holder || holder.Id != service) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"{service} has no settings '{request.Group}'. A service can change only its own ones.");
        if (Mode != SettingsMode.Normal) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());

        // The first request has got the values, and a second answer would make the service use them twice. Its client can follow the change with the id.
        string id = request.Id ?? RandomNumberGenerator.GetHexString(IdLength, lowercase: true);
        if (_operations.ContainsKey(id)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Another request has this id already. Each one needs a new id.");

        var caller = new SettingsCaller(service);
        var own = new OwnChange(process, hasClient: request.Id is not null);
        SettingProblem[] problems = await BeginAsync(id, caller, string.Empty, request.Reason,
            operation => AcceptAsync(operation, request.Group, view: null, CreateAuthor(caller, request.Reason), (loaded, group, check) => CreateCandidateAsync(loaded, group, request.Edits, check), own: own),
            CancellationToken.None, isOwn: true);
        if (problems.Length > 0) return new ServiceSettingsAnswer(problems);

        // The process has these values already, so only the disk has to do something.
        if (own.Values is null && await own.Ended is { Result: not SettingsResult.Saved } end) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, end.Error ?? "The change is undone.");
        return new ServiceSettingsAnswer([], own.Values);
    }

    /// <summary>A process says what it has done with the values of <see cref="ChangeOwnAsync"/>, see <see cref="IMelodySystem.UseSettingsAsync"/>. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="process">The process.</param>
    /// <param name="problem">Why it cannot use them, or <see langword="null"/>.</param>
    /// <exception cref="JsonRpcException">System does not wait for that, or not any more (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal void UseOwn(string service, IMelodyProcess process, string? problem)
    {
        // The timer can be late.
        if (_trial is not { Own: { } own, Operation.Step: Step.Using } trial || own.Process != process || own.Used.IsCompleted
            || !trial.Loaded.Holder.Works(trial) || GetSecondsLeft(trial.Operation.State.Value.End) == 0)
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"System does not wait for {service} to use other settings. It has {UseTimeout.TotalSeconds:0} seconds for that, and then the old ones come back.");
        trial.Launch!.ReadyAt = _time.GetTimestamp();
        own.SetUsed(problem);
    }

    /// <summary>Gets whether an id belongs to a change that a service has made in its own settings. Its client needs no permission to follow and to confirm it: only the service has got the id, and each one is a random number.</summary>
    private bool IsOwnChange(string id) => _operations.GetValueOrDefault(id) is { IsOwn: true };

    /// <summary>Counts every request of a service, even one that System refuses before taking the gate.</summary>
    /// <exception cref="JsonRpcException">There are too many (<see cref="JsonRpcErrorCodes.Exhausted"/>).</exception>
    private void CountOwnChange(string service)
    {
        (string, string?) owner = (service, _findOwner(service).Signer);
        TimeSpan now = _time.GetElapsedTime(0), free = _ownChanges.GetValueOrDefault(owner);
        if (free < now) free = now;
        TimeSpan wait = free + OwnChangeInterval - now - (MaxOwnChanges * OwnChangeInterval);
        if (wait > TimeSpan.Zero) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"{service} has asked for too many changes of its settings. It can ask again in {Math.Ceiling(wait.TotalSeconds):0} seconds.");
        _ownChanges[owner] = free + OwnChangeInterval;
    }

    /// <summary>Checks that the process which asks for a change still is the one of the service, and knows the values that count.</summary>
    /// <exception cref="JsonRpcException">It is not (<see cref="JsonRpcErrorCodes.WrongState"/>), or it does not (<see cref="SettingsErrorCodes.OldRevision"/>).</exception>
    private static void VerifyOwnProcess(Loaded loaded, Group group, IMelodyProcess process)
    {
        if (loaded.Holder.Process != process) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{loaded.Holder.Id} can change its settings only while it is ready.");

        // The disk can have other values since the start, after an error or from the other copy of the system.
        if (group.Given is not { } given || given.Process != process || !given.Values.HasSameValues(group.Merged))
            throw new JsonRpcException(SettingsErrorCodes.OldRevision, $"The settings of {group.Schema.Name} have changed since {loaded.Holder.Id} has got them. It needs a new start before it can change them.");
    }

    /// <summary>Lets the process that has asked for a change use the new values, which it gets with the answer. This runs before the answer is sent.</summary>
    /// <returns>Why it does not use them, or <see langword="null"/>.</returns>
    private async Task<string?> WaitUntilUsedAsync(Trial trial, ServiceTrial launch, OwnChange own)
    {
        string service = trial.Loaded.Holder.Id;
        SetStep(trial, Step.Using, UseTimeout);
        if (!_manager.BeginTrial(service, own.Process, launch)) return $"{service} has ended before it has used the new settings.";
        await WaitAsync(Task.WhenAny((Task)own.Used, launch.Failed), UseTimeout);
        if (own.Used.IsCompleted) return await own.Used is { } problem ? $"{service} cannot use the new settings: {SettingProblems.Shorten(problem.Length == 0 ? "It gives no reason." : problem, SettingProblems.MaxTextLength)}" : null;
        return launch.Failed.IsCompleted ? $"{service} has failed before it has used the new settings: {await launch.Failed}" : $"{service} has not used the new settings after {UseTimeout.TotalSeconds:0} seconds.";
    }

    /// <summary>A process that changes its own settings.</summary>
    /// <param name="process">The process.</param>
    /// <param name="hasClient">Whether somebody else knows the id of the change, and can confirm it.</param>
    private sealed class OwnChange(IMelodyProcess process, bool hasClient)
    {
        private readonly TaskCompletionSource<string?> _used = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SettingsChange> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IMelodyProcess Process => process;

        internal bool HasClient => hasClient;

        /// <summary>Gets or sets what the process has to use, or <see langword="null"/> when it has the same values already.</summary>
        internal string? Values { get; set; }

        /// <summary>Gets why the process cannot use the values, or <see langword="null"/> when it does. The task ends when it has said so.</summary>
        internal Task<string?> Used => _used.Task;

        /// <summary>Gets how the change has ended.</summary>
        internal Task<SettingsChange> Ended => _ended.Task;

        internal void SetUsed(string? problem) => _used.TrySetResult(problem);

        internal void SetEnd(SettingsChange end) => _ended.TrySetResult(end);
    }
}
