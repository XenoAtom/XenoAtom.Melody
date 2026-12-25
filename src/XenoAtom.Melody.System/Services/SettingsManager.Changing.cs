// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// A change of settings: from the request to the saved values, or back to those from before. Everything runs on the loop of the manager, except the disk. All steps between two awaits happen at once.
//
// The states. Each row has the only ways out of it. "Fails" is each failure and each end of the process on trial, whoever has caused it.
//
//   State       What System has then                      Goes to      When, and who causes it
//   ----------  ---------------------------------------  -----------  ----------------------------------------------------------------------------------------------------------
//   Asking      A question, see SettingsManager.Asking.  Saving,      Another client allows it, which begins a change of its own in Checking. From there on, the client that has asked
//               No gate. The service runs as before.      Stopping     sees the steps of this change, and cannot confirm it.
//                                                         Refused      Another client refuses it.
//                                                         Expired      10 minutes have passed, the view has changed, or the client that has asked has lost the right to do so.
//   Checking    The gate. The service runs as before.     (gone)       Something is wrong, or the service, its owner or the view changes meanwhile. The id is forgotten.
//               An identical request joins this one.      Saving       Only the source of a value changes, or nothing that runs now uses it (the command line, the rescue mode).
//                                                         Stopping     The process that runs accepts the values. From here on, the caller is not needed any more.
//                                                         Using        The same, when the group is live or this process itself has asked for the change, see SettingsManager.Live. A live group whose
//                                                                      passwords change goes to Stopping, because a process gets a password only at its start.
//   Stopping    The gate. A new view. Starts wait.        Starting     The process has ended.
//               Kept descriptors stay open.               Undoing      The process does not die.
//   Starting    The gate. One process has the values      Watching     The process is ready.
//               from memory, with the mark of a trial.    Undoing      The process fails, or is not ready 10 seconds after its start was asked for.
//               System begins here with its own           Saving       System uses the values at once. It has no process that could fail with them later.
//               settings, see SystemHolder.               Undoing      The kernel refuses them.
//   Using       The gate. A new view. The process that    Watching     The process says that it uses them, for this change.
//               runs gets the values, and goes on.        Undoing      It says that it cannot, or fails, or says nothing for 10 seconds. An answer after that has no effect.
//   Watching    As before.                                Confirming   The process has not failed for 3 seconds, and the risk needs a confirmation.
//                                                         Saving       The same, and the risk needs none.
//                                                         Undoing      The process fails.
//   Confirming  As before. ConfirmAsync is possible.      Saving       The client that has begun the change confirms, before 60 seconds have passed since the process was ready with the values. After Using, this
//                                                                      is each client that knows the id, but not the service.
//                                                         Undoing      The process fails, or the time ends. A confirmation at this moment is too late.
//   Saving      As before. The disk is asked, and         Saved        The file has the new values. When the process has failed meanwhile, the service starts again with them.
//               nothing stops that.                       Undoing      The file does not have them, or nobody knows it.
//   Undoing     The gate. The old values are those of     Undone       The service is ready with the old values, or fails with them too, or is not ready in 10 seconds. The result has
//               the memory. The process on trial ends.                 both reasons then, and the manager goes on with the service as after each other failure.
//               In a live group, it first gets the old                 The process on trial says that it uses the old values. When it says anything else, or nothing for 10 seconds, it ends,
//               values while it runs, if it still works.               and the service starts again with them.
//   Saved,      Nothing. The gate is open, the view is    (gone)       20 other requests have ended after this one.
//   Undone      new, and what nobody needs is closed.
//   Refused,    Nothing. Nothing has changed.             (gone)       The same.
//   Expired
//
// The file changes only in Saving. The end of System can come in each state, and waits for none of them. No save begins after it. Before Saving, the values are lost, and the next System starts the services
// with the saved ones.
// Another change, a deployment or an installation is refused with Busy in each state that has the gate, and so is a start, a stop or a restart of the service by hand from Stopping on.
internal sealed partial class SettingsManager
{
    /// <summary>How long the service has until it is ready with other values.</summary>
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long it must not fail after that.</summary>
    internal static readonly TimeSpan WatchTime = TimeSpan.FromSeconds(3);

    /// <summary>How long somebody has to confirm the values, from the moment when the service is ready.</summary>
    internal static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How many changes and questions System remembers after their end.</summary>
    internal const int MaxFinished = 20;

    /// <summary>The longest reason.</summary>
    internal const int MaxReasonLength = 200;

    private const string ReadPermission = "melody.settings/read", ChangePermission = "melody.settings/change";
    private const int IdLength = 32;
    private const int MaxErrorLength = 4000;

    // The connection of a process can end long before the kernel tells how the process has ended.
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, Operation> _operations = new(StringComparer.Ordinal);
    private readonly Queue<string> _finished = new();
    private Trial? _trial;

    /// <summary>The steps of a change, see the table above.</summary>
    private enum Step
    {
        Checking,
        Asking,
        Stopping,
        Starting,
        Using,
        Watching,
        Confirming,
        Saving,
        Undoing,
        Ended,
    }

    /// <summary>Gets what this machine sets now, and what of it can change.</summary>
    internal SettingsMode Mode { get; init; }

    /// <summary>Gets whether a change stops a service now, or has to start it again. It can be stopped for a moment then. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    internal bool IsReplacing(string service) => _trial?.Loaded.Holder.Id == service;

    /// <summary>Refuses to start or to stop a service by hand while it tries other settings.</summary>
    /// <param name="service">The id of the service.</param>
    /// <exception cref="JsonRpcException">It tries them now (<see cref="ServicesErrorCodes.Busy"/>).</exception>
    internal void ThrowIfReplacing(string service)
    {
        if (IsReplacing(service)) throw new JsonRpcException(ServicesErrorCodes.Busy, $"{service} tries other settings now. Wait until this has ended, which takes two minutes at most, and try again.");
    }

    /// <summary>Changes what this machine sets, see <see cref="ISettings.ChangeAsync"/>.</summary>
    internal Task<SettingProblem[]> ChangeAsync(SettingsRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, GetHash(request, SettingsJson.Default.SettingsRequest), request.Reason,
            operation => AcceptAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request)), cancellationToken);

    /// <summary>Sets passwords, see <see cref="ISettings.SetPasswordsAsync"/>. A question to a person can never have one, so there is no such request for a proposal.</summary>
    internal Task<SettingProblem[]> SetPasswordsAsync(PasswordsRequest request, SettingsCaller caller, CancellationToken cancellationToken)
    {
        if (request.Passwords.Length == 0 || Array.Exists(request.Passwords, static password => password is null or { Path: null } or { Text: null })) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "This needs one or more passwords.");
        ThrowIfObserved(caller.Component);

        // The hash stays in the memory for as long as somebody can ask for the change, so it has only the paths.
        PasswordsRequest known = request with { Passwords = Array.ConvertAll(request.Passwords, static password => password with { Text = string.Empty }) };
        return BeginAsync(request.Id, caller, GetHash(known, SettingsJson.Default.PasswordsRequest), request.Reason,
            operation => AcceptAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), (loaded, group, check) =>
            {
                if (Mode == SettingsMode.Rescue) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
                return CreateCandidateAsync(loaded, group, request.Edits, check, request.Passwords);
            }), cancellationToken);
    }

    /// <summary>Applies the edits of a request when it is checked.</summary>
    private Func<Loaded, Group, ServiceCheck, Task<Candidate>> CreateFrom(SettingsRequest request) => (loaded, group, check) =>
    {
        if (Mode == SettingsMode.Rescue && !Array.TrueForAll(request.Edits, static edit => edit is { Kind: SettingEditKind.Reset })) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        return CreateCandidateAsync(loaded, group, request.Edits, check);
    };

    /// <summary>Gets whether a client follows a question with an id, and not a change of its own. It needs another permission then.</summary>
    /// <exception cref="JsonRpcException">System does not know the id, or it has another client (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal bool IsQuestion(string id, SettingsCaller caller) => Find(id, caller).IsQuestion;

    /// <summary>Follows a change or a question, see <see cref="ISettings.WatchChangeAsync"/>.</summary>
    internal IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, SettingsCaller caller, CancellationToken cancellationToken)
    {
        return WatchAsync(Find(id, caller), cancellationToken);

        async IAsyncEnumerable<SettingsChange> WatchAsync(Operation operation, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (OperationState state in operation.State.WatchAsync(cancellationToken))
            {
                // The request was refused, and whoever has sent it knows why.
                if (state.IsForgotten) throw CreateUnknown(operation.Id);
                yield return state.Change with { SecondsLeft = GetSecondsLeft(state.End) };
                if (state.Change.Result != SettingsResult.Running) yield break;
            }
        }
    }

    /// <summary>Confirms a change, see <see cref="ISettings.ConfirmAsync"/>.</summary>
    internal void Confirm(string id, SettingsCaller caller)
    {
        Operation operation = Find(id, caller);
        if (operation.IsOwn && operation.Caller.IsSame(caller)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, "A service cannot confirm a change of its own settings. The client that has asked it for the change does that.");
        if (operation.IsQuestion) throw new JsonRpcException(JsonRpcErrorCodes.Denied, "This is the id of a question. Only the client that has allowed the change can confirm it, with its own id.");
        switch (operation.Step)
        {
            // The timer can be late, and the manager can know more than the one who waits.
            case Step.Confirming when !operation.IsConfirmed && (GetSecondsLeft(operation.State.Value.End) == 0 || !_trial!.Loaded.Holder.Works(_trial)):
            case Step.Undoing:
            case Step.Ended when operation.State.Value.Change.Result != SettingsResult.Saved:
                throw new JsonRpcException(SettingsErrorCodes.Undone, $"The change is undone already. {operation.State.Value.Change.Error}".TrimEnd());
            case Step.Confirming:
                operation.Confirm();
                break;

            // The connection of this call can be one from before, which proves nothing.
            case < Step.Confirming:
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The service does not use the new settings long enough yet. Confirm them when the change asks for it, over a new connection.");
        }
    }

    /// <summary>Ends the requests that System still checks when their client has lost its right. At once, because the client can get the right back before the check ends, for example with another version of its package.</summary>
    private void WithdrawOperations()
    {
        foreach (Operation operation in _operations.Values)
        {
            if (operation is { Step: Step.Checking, IsOwn: false } && !HasPermissions(operation.Caller, ReadPermission, operation.IsQuestion ? ProposePermission : ChangePermission)) operation.IsWithdrawn = true;
        }
    }

    private static SettingsAuthor CreateAuthor(SettingsCaller caller, string? reason) => new(caller.Component, caller.Name, string.IsNullOrWhiteSpace(reason) ? null : reason);

    /// <summary>Begins an operation, or joins the one that an identical request has begun. Whoever has lost the answer to a request sends it again.</summary>
    /// <param name="id">The id that the client has chosen.</param>
    /// <param name="caller">The client.</param>
    /// <param name="request">Tells whether two requests are the same.</param>
    /// <param name="reason">The reason in the request.</param>
    /// <param name="accept">Checks the request. When nothing is wrong, the operation goes on by itself after that.</param>
    /// <param name="cancellationToken">Stops to wait for the answer.</param>
    /// <param name="isOwn">Whether a service changes its own settings.</param>
    /// <returns>What is wrong with the request. Then System does not remember it.</returns>
    private Task<SettingProblem[]> BeginAsync(string id, SettingsCaller caller, string request, string? reason, Func<Operation, Task<SettingProblem[]>> accept, CancellationToken cancellationToken, bool isOwn = false)
    {
        if (id.Length != IdLength || !id.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The id of a request has {IdLength} hexadecimal digits in lower case.");
        if (_operations.TryGetValue(id, out Operation? operation))
        {
            if (!operation.Caller.IsSame(caller) || operation.Request != request) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Another request has this id already. Each one needs a new id.");
        }
        else
        {
            if (reason is not null && (reason.Length > MaxReasonLength || reason.Any(char.IsControl))) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A reason has one line of at most {MaxReasonLength} characters.");
            operation = new Operation(id, caller, request) { IsOwn = isOwn };
            _operations.Add(id, operation);
            operation.Answer = AnswerAsync(operation);

            // Everybody who waits for it can have given up.
            _ = operation.Answer.ContinueWith(static answer => _ = answer.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return operation.Answer.WaitAsync(cancellationToken);

        async Task<SettingProblem[]> AnswerAsync(Operation operation)
        {
            bool isAccepted = false;
            try
            {
                SettingProblem[] problems = await accept(operation);
                isAccepted = problems.Length == 0;
                return problems;
            }
            finally
            {
                if (!isAccepted)
                {
                    _operations.Remove(id);
                    operation.State.Value = operation.State.Value with { IsForgotten = true };
                }
            }
        }
    }

    /// <summary>Finds a change for the client that has begun it. Whoever else asks learns only that System does not know the id. When a service changes its own settings, its client has chosen the id, so whoever knows it is the right one.</summary>
    private Operation Find(string id, SettingsCaller caller) => _operations.GetValueOrDefault(id) is { } operation && (operation.IsOwn || operation.Caller.IsSame(caller)) ? operation : throw CreateUnknown(id);

    private static JsonRpcException CreateUnknown(string id) =>
        new(JsonRpcErrorCodes.NotFound, $"System does not know this change{(id.Length == IdLength ? string.Empty : ", and this is not the id of one")}. It has another client, or it ended before the latest {MaxFinished}, or System has started again since. Read the settings to see what counts now.");

    /// <summary>Checks a change under the gate. When nothing is wrong, the change goes on by itself, and keeps the gate until its end.</summary>
    /// <param name="operation">The request.</param>
    /// <param name="name">The name of the group.</param>
    /// <param name="view">The values that the client has read, or <see langword="null"/> for those that the process of <paramref name="own"/> has.</param>
    /// <param name="author">Who changes it.</param>
    /// <param name="create">Creates the new values.</param>
    /// <param name="question">The question that the client has allowed for a person, or <see langword="null"/> when it changes something directly.</param>
    /// <param name="own">The process that changes its own settings, or <see langword="null"/>.</param>
    private async Task<SettingProblem[]> AcceptAsync(Operation operation, string name, string? view, SettingsAuthor author, Func<Loaded, Group, ServiceCheck, Task<Candidate>> create, Question? question = null, OwnChange? own = null)
    {
        if (Mode == SettingsMode.InMemory) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        if (FindHolder(name) is null) throw NotFound(name);
        ChangeGate.Pass pass = _gate.Enter($"A change of the settings of {name} by {author.For ?? author.By} runs. Wait until it has ended, and try again.", SettingsErrorCodes.Busy);
        bool isAccepted = false;
        try
        {
            if (await FindTrial() is { } other) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, other);
            Loaded loaded = await LoadAsync(name);
            Group group = loaded.Find(name);
            if (group.Uncertainty is not null) await ReadAgainAsync(loaded, group);
            if (own is not null) view = group.View;
            ThrowIfOld();
            if (group.Schema.Risk == SettingRisk.WeakensSecurity && question is null) throw new JsonRpcException(SettingsErrorCodes.NeedsPerson, $"A change of {name} can make the machine less safe, so a person has to allow it. Ask for it with a proposal.");
            bool needsConfirmation = NeedsConfirmation(loaded.Holder, group.Schema);
            if (needsConfirmation && own is { HasClient: false }) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"A client has to confirm a change of {name}. So the service can change it only for a client that gives it an id for the change.");

            Candidate candidate = await CheckChangeAsync(loaded, group, author, create, waits: true, ThrowIfOld);
            if (candidate.Problems.Length > 0) return candidate.Problems;

            // System sends the text only at startup. The running process cannot use a password it did not receive.
            if (own is not null && SettingsSchema.HasSecret(group.Schema.Root))
            {
                HashSet<int> known = [.. group.Merged.Secrets];
                if (SettingsLayers.FindSecrets(group.Schema, candidate.Merged.Values).Find(place => place.Number > 0 && !known.Contains(place.Number)) is { } restored)
                    return [new SettingProblem(restored.Path, "The service needs a new start to get this password. Make this change with 'melody settings set'.")];
            }

            // From here on, its answer is this change, and the new view does not end it.
            if (question is not null) Remove(question);
            var trial = new Trial(operation, loaded, group, candidate, author) { NeedsConfirmation = needsConfirmation, Question = question, Own = own };
            isAccepted = true;
            bool isEffective = IsEffective(group, candidate);
            if (isEffective) own?.Values = candidate.Merged.PublicValues;
            _ = RunAsync(trial, pass, isEffective);
            return [];

            void ThrowIfOld()
            {
                if (_manager.IsStopping) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine stops.");
                if (operation.IsWithdrawn) throw new JsonRpcException(JsonRpcErrorCodes.Denied, "The caller lost the right to make this change.");
                if (question is not null)
                {
                    _ = FindQuestion(question.Number, question.View);
                    if (!HasPermissions(operation.Caller, ReadPermission, ChangePermission)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{operation.Caller.Component} may not allow a change any more.");
                }
                if (group.View != view || !IsCurrent(loaded)) throw CreateOldRevision(name);
                if (own is not null) VerifyOwnProcess(loaded, group, own.Process);
            }
        }
        finally
        {
            if (!isAccepted) pass.Dispose();
        }
    }

    /// <summary>Checks new values for a group: with the schema, with what the machine can save, and with the process that runs.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="group">The group.</param>
    /// <param name="author">Who changes it.</param>
    /// <param name="create">Creates the new values.</param>
    /// <param name="waits">Whether to wait for the end of another check in the service, instead of a refusal.</param>
    /// <param name="throwIfOld">Fails when the request does not fit to the machine any more. It is called after each wait.</param>
    /// <returns>The new values, or what is wrong with them.</returns>
    private async Task<Candidate> CheckChangeAsync(Loaded loaded, Group group, SettingsAuthor author, Func<Loaded, Group, ServiceCheck, Task<Candidate>> create, bool waits, Action throwIfOld)
    {
        (string service, string name) = (loaded.Holder.Id, group.Schema.Name);
        if (loaded.Owner.IsTemporary || loaded.Owner.Signer is not { } signer) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeTemporary(service));
        using var check = new ServiceCheck(this, loaded, waits, throwIfOld);
        Candidate candidate = await create(loaded, group, check);
        throwIfOld();
        if (candidate.Problems.Length > 0) return candidate;
        if (candidate.Hidden is { } hidden && FindRisk(loaded.Holder, group.Schema) != SettingRisk.None) throw new JsonRpcException(SettingsErrorCodes.Hidden, hidden);
        if (SettingsStore.FindSizeProblem(service, name, signer, candidate.Overrides, author) is { } tooLarge) return candidate with { Problems = [new SettingProblem(string.Empty, tooLarge)] };
        bool isEffective = IsEffective(group, candidate);
        if (!isEffective && candidate.Later is null) return candidate;

        // One that has failed can have failed because of its settings. Its next process checks the new ones.
        bool hasFailed = isEffective && candidate.Later is null && loaded.Holder.HasFailed;
        if (check.Process is null) return hasFailed ? candidate : throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} is not ready, so it cannot try other settings. Start it first.");
        SettingProblem[] problems = await CheckInServiceAsync(candidate, check);
        throwIfOld();
        return problems.Length == 0 ? candidate : candidate with { Problems = problems };
    }

    /// <summary>Gets whether the service gets other values, and not only the same ones from another source.</summary>
    private static bool IsEffective(Group group, Candidate candidate) => !candidate.Merged.HasSameValues(group.Merged);

    /// <summary>Gets whether a client has to confirm a change, whatever the service says about its risk: without some services, no PC reaches the machine.</summary>
    private static bool NeedsConfirmation(Holder holder, SettingsSchema schema) => FindRisk(holder, schema) is SettingRisk.LosesConnection or SettingRisk.LosesScreen || DeploymentManager.IsDoor(holder.Id);

    private static SettingRisk FindRisk(Holder holder, SettingsSchema schema) => schema.Risk == SettingRisk.None && DeploymentManager.IsDoor(holder.Id) ? SettingRisk.LosesConnection : schema.Risk;

    /// <summary>Does the work of a change that was accepted. Its end is always seen, whatever happens.</summary>
    private async Task RunAsync(Trial trial, ChangeGate.Pass pass, bool isEffective)
    {
        string group = trial.Group.Schema.Name, by = trial.Author.By;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SettingsChange result;
        try
        {
            string names = string.Join(" and ", SettingsLayers.FindChanged(trial.Group.Schema, trial.Group.Overrides, trial.Candidate.Overrides).Select(static path => $"'{path[0]}'").Distinct());
            if (names.Length > 0) Log.Info($"{by} changes {names} of {group}{(trial.Question is { } allowed ? $", which {trial.Operation.Caller.Component} has allowed for a person with the question {allowed.Number}" : string.Empty)}.");
            if (isEffective && trial.Loaded.Holder.DelaysLaunches) _manager.BeforeLaunch = ended.Task;
            result = isEffective ? await TryAsync(trial) : await SaveOnlyAsync(trial);
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"A change of {group} has failed in an unexpected way.");
            result = CreateUndone($"System has failed: {exception.Message}");
        }
        finally
        {
            _manager.BeforeLaunch = null;
            ended.SetResult();
            _trial = null;
            pass.Dispose();

            // The process on trial can have converted old settings that count again. As long as one is missing, clients see none of them.
            if (trial.Group.Merged.Pending.Count > 0 && new MergedSettings(trial.Group.Merged) is { Pending.Count: 0 } complete) trial.Group.Merged = complete;
            Renew(trial.Group);
        }

        if (result.Result == SettingsResult.Saved) Log.Info($"The settings of {group} are saved.");
        else Log.Warn($"The change of {group} is undone.");

        result = result with { Proposal = trial.Question?.Number };
        End(trial.Operation, result);
        trial.Own?.SetEnd(result);
        if (trial.Question is { } question) End(question.Operation, result);
    }

    /// <summary>Tells the client how its request has ended, also when it asks later.</summary>
    private void End(Operation operation, SettingsChange result)
    {
        operation.Step = Step.Ended;
        operation.State.Value = new OperationState(result);
        _finished.Enqueue(operation.Id);
        if (_finished.Count > MaxFinished) _operations.Remove(_finished.Dequeue());
    }

    /// <summary>Saves a change that no process sees now.</summary>
    private async Task<SettingsChange> SaveOnlyAsync(Trial trial)
    {
        SetStep(trial, Step.Saving);
        return await SaveAsync(trial, static () => true) is { } error ? CreateUndone(error) : CreateSaved(trial);
    }

    /// <summary>Lets the holder of the group try the new values, and saves them when they work. Otherwise it gets the old ones again.</summary>
    private async Task<SettingsChange> TryAsync(Trial trial)
    {
        Holder holder = trial.Loaded.Holder;
        _trial = trial;
        Renew(trial.Group);

        string? error;
        try
        {
            error = await holder.TryAsync(trial);
            if (error is null)
            {
                SetStep(trial, Step.Saving);
                error = await SaveAsync(trial, () => holder.Works(trial));
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"A change of {trial.Group.Schema.Name} has failed in an unexpected way.");
            error = $"System has failed: {exception.Message}";
        }

        if (error is null && holder.Keep(trial)) return CreateSaved(trial);
        if (error is not null) SetStep(trial, Step.Undoing, (trial.Use is null ? TimeSpan.Zero : UseTimeout) + s_endTimeout + ReadyTimeout);
        string? problem = await holder.StartAgainAsync(trial);
        if (error is null) return CreateSaved(trial, $"{holder.Id} has ended while its settings were saved. {(problem is null ? "It has started again with them." : $"It does not start again with them: {problem}")}");
        return CreateUndone(problem is null ? error : $"{error}\nThe settings from before count again, but {holder.Id} does not work with them either: {problem}");
    }

    /// <summary>Starts the service with the new values, and waits until it is ready.</summary>
    /// <returns>Why it is not, or <see langword="null"/>.</returns>
    private async Task<string?> StartWithNewAsync(Trial trial, ServiceTrial launch)
    {
        string service = trial.Loaded.Holder.Id;
        SetStep(trial, Step.Stopping, s_endTimeout);

        // The answer to the request passes this service.
        if (DeploymentManager.IsDoor(service)) await Task.Delay(DeploymentManager.AnswerTime, _time);
        try
        {
            await _manager.StopToChangeAsync(service);
        }
        catch (JsonRpcException exception)
        {
            return $"{service} does not end, so it cannot try the new settings: {exception.Message}";
        }

        long start = _time.GetTimestamp();
        SetStep(trial, Step.Starting, ReadyTimeout);
        if (await WaitUntilReadyAsync(_manager.StartChangedAsync(service, trial.Author.By, launch), service) is { } reason) return trial.Refusal ?? reason;

        // A ready message can reach the loop before a timer that is already due.
        return _time.GetElapsedTime(start, launch.ReadyAt!.Value) >= ReadyTimeout ? NotReady(service) : null;
    }

    /// <summary>Lets the service use the new values, and waits until it is sure that they work.</summary>
    /// <param name="trial">The change.</param>
    /// <param name="launch">The process with the new values.</param>
    /// <param name="running">The process that uses them while it runs, or <see langword="null"/> for a new one.</param>
    /// <returns>Why they do not, or <see langword="null"/>.</returns>
    private async Task<string?> WaitUntilItWorksAsync(Trial trial, ServiceTrial launch, IMelodyProcess? running)
    {
        string service = trial.Loaded.Holder.Id;
        if (await (running is null ? StartWithNewAsync(trial, launch) : WaitUntilUsedAsync(trial, launch, running)) is { } reason) return reason;
        TimeSpan ready = _time.GetElapsedTime(0, launch.ReadyAt!.Value);
        SetStep(trial, Step.Watching, WatchTime, ready);
        await WaitAsync(launch.Failed, GetTimeLeft(WatchTime));
        if (trial.NeedsConfirmation && _manager.IsReady(service, launch))
        {
            SetStep(trial, Step.Confirming, ConfirmTimeout, ready);
            await WaitAsync(Task.WhenAny(trial.Operation.Confirmed, launch.Failed), GetTimeLeft(ConfirmTimeout));
            if (!trial.Operation.IsConfirmed && _manager.IsReady(service, launch)) return $"Nobody has confirmed the new settings within {ConfirmTimeout.TotalSeconds:0} seconds.";
        }
        if (_manager.IsReady(service, launch)) return null;

        // Its connection can have ended before the reason is known. When the machine stops, there is none.
        await WaitAsync(launch.Failed, s_endTimeout);
        return $"{service} was ready with the new settings, and then failed: {(launch.Failed.IsCompleted ? await launch.Failed : "It does not end.")}";

        TimeSpan GetTimeLeft(TimeSpan time) => ready + time - _time.GetElapsedTime(0);
    }

    /// <summary>Starts the service with what is saved, once, and never beside a process that still runs. Afterwards, the manager goes on with it as with each other service.</summary>
    /// <returns>Why it does not work, or <see langword="null"/>.</returns>
    private async Task<string?> StartAgainAsync(string service, string by)
    {
        try
        {
            await _manager.StopToChangeAsync(service);
        }
        catch (JsonRpcException)
        {
            // It does not die. The start gives the same reason, and ends the wait of those that have asked for the service.
        }
        Task start = _manager.StartChangedAsync(service, by);
        string? problem = await WaitUntilReadyAsync(start, service);
        if (problem is not null) _manager.EndWaitForRecovery(service, start, problem);
        return problem;
    }

    private async Task<string?> WaitUntilReadyAsync(Task start, string service)
    {
        try
        {
            await start.WaitAsync(ReadyTimeout, _time);
            return null;
        }
        catch (TimeoutException)
        {
            return NotReady(service);
        }
        catch (JsonRpcException exception)
        {
            return exception.Message;
        }
    }

    private string NotReady(string service)
    {
        string[] waitsFor = _manager.Explain(service, 0).WaitsFor;
        return $"{service} was not ready after {ReadyTimeout.TotalSeconds:0} seconds{(waitsFor.Length > 0 ? $", because it waits for {string.Join(" and ", waitsFor)}" : string.Empty)}.";
    }

    /// <summary>Waits for something, but not longer than a time.</summary>
    private async Task WaitAsync(Task task, TimeSpan time)
    {
        using var isOver = new CancellationTokenSource(time > TimeSpan.Zero ? time : TimeSpan.Zero, _time);
        await task.WaitAsync(isOver.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }

    /// <summary>Gets the values on trial for the process that tries them. It checks them first, with those of the other groups. Anything wrong ends the trial: no other values are tried in their place.</summary>
    private async Task<Dictionary<string, string>> GetForTrialAsync(Trial trial, IMelodyProcess process)
    {
        MergedSettings[] all = Array.ConvertAll(trial.Loaded.Groups, group => group == trial.Group ? trial.Candidate.Merged : group.Merged);
        await WaitUntilItAnswersAsync(trial.Loaded, process);
        long since = _time.GetTimestamp();
        using var isOver = new CancellationTokenSource(CheckTimeout, _time);
        await ConvertForTrialAsync(trial, all, process, since, isOver.Token);
        foreach (MergedSettings settings in all.Where(static settings => !settings.IsDefault))
        {
            SettingProblem[] problems;
            try
            {
                problems = ReadAnswer(settings.Schema, await CheckAtStartAsync(trial.Loaded, settings, process, since, isOver.Token));
            }
            catch (Exception exception) when (exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
            {
                throw CreateCheckTimeout();
            }
            if (problems.Length == 0) continue;

            // A problem can name a private entry. The error of a trial is also sent with a late confirmation.
            trial.Refusal = $"{trial.Loaded.Holder.Id} refuses the new settings: {string.Join(' ', problems.Select(static problem =>
                problem.Path.Contains('/') ? $"{GetFirstName(problem.Path)}: The service refuses an entry." : problem.ToString()))}";
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"It refuses the settings of {settings.Schema.Name}.");
        }

        // The new passwords are only in the memory. They go to the disk when the service works with them.
        Dictionary<string, Dictionary<int, string>> texts = await ReadSecretsAsync(trial.Loaded, renews: false);
        foreach ((int number, NewSecret secret) in trial.Candidate.NewSecrets) texts[trial.Group.Schema.Name][number] = secret.Text;
        VerifyStart(trial.Loaded, process);
        try
        {
            Dictionary<string, string> values = Reveal(trial.Loaded, all, texts);
            for (int i = 0; i < all.Length; i++) trial.Loaded.Groups[i].Given = (process, all[i]);
            return values;
        }
        catch (JsonRpcException exception)
        {
            trial.Refusal = $"{trial.Loaded.Holder.Id} cannot use the new settings: {exception.Message}";
            throw;
        }
    }

    /// <summary>Converts the old settings that no process has converted yet: the service has failed before the change, so nothing could check it.</summary>
    /// <exception cref="TimeoutException">The process hangs.</exception>
    /// <exception cref="JsonRpcException">The process has ended, or the new values cannot be used (<see cref="JsonRpcErrorCodes.InvalidParams"/>).</exception>
    private async Task ConvertForTrialAsync(Trial trial, MergedSettings[] all, IMelodyProcess process, long since, CancellationToken isOver)
    {
        if (!Array.Exists(all, static settings => settings.Pending.Count > 0)) return;
        LeftOutSetting[] before = [.. trial.Candidate.Merged.LeftOut];
        for (int i = 0; i < all.Length; i++)
        {
            Group group = trial.Loaded.Groups[i];
            if (group == trial.Group)
            {
                if (all[i].Pending.Count == 0) continue;

                // Clients see the values on trial. They get all results together, too.
                var complete = new MergedSettings(all[i]);
                await ConvertAtStartAsync(trial.Loaded, complete, process, isTrial: true, since, isOver);
                all[i] = complete;
                trial.Candidate = trial.Candidate with { Merged = complete };
                Renew(group);
                continue;
            }

            // What another group has, is not a mistake of this change. A client sees the result there.
            await CompleteAsync(trial.Loaded, group, settings => ConvertAtStartAsync(trial.Loaded, settings, process, isTrial: true, since, isOver));
            all[i] = group.Merged;
        }
        if (trial.Candidate.Merged.LeftOut.Except(before).FirstOrDefault() is { } problem)
            trial.Refusal = $"{trial.Loaded.Holder.Id} cannot use the new settings: {GetFirstName(problem.Path)}: {problem.Text}";
        else if (MessageSize(all) > SettingsChecker.MaxBytes)
            trial.Refusal = $"{trial.Loaded.Holder.Id} cannot use the new settings: after the conversion of old ones, they have more than the {SettingsChecker.MaxBytes} bytes that a service can get at its start.";
        else return;
        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"It cannot use the settings of {trial.Group.Schema.Name}.");
    }

    /// <summary>Writes the new values, unless they do not work any more at this moment.</summary>
    /// <param name="trial">The change.</param>
    /// <param name="works">Tells whether they still work. It is asked at the last moment.</param>
    /// <returns>Why the old ones count, or <see langword="null"/>.</returns>
    private async Task<string?> SaveAsync(Trial trial, Func<bool> works)
    {
        (Loaded loaded, Group group, string service) = (trial.Loaded, trial.Group, trial.Loaded.Holder.Id);
        await _files.WaitAsync();
        try
        {
            if (_manager.IsStopping) return "The machine stops.";
            if (!works()) return $"{service} has ended before its new settings were saved.";
            if (!IsCurrent(loaded)) return $"The version of {service} has changed before the new settings were saved.";
            string name = group.Schema.Name, signer = loaded.Owner.Signer!;
            StoredSettings before = group.Stored;
            JsonObject overrides = trial.Candidate.Overrides;
            try
            {
                // Even a reset to an empty group needs its first file. Otherwise a retry of the installation can bring the old values back.
                bool firstReset = before is { Current: null, Problem: null } && overrides.Count == 0;
                if (!firstReset && StoredSettings.SameValues(group.Overrides, overrides))
                {
                    // A repeated request must not report success for a value that the file no longer has.
                    StoredSettings same = await Task.Run(() => _store.Load(service, name, signer));
                    before.VerifyCurrent(same.Current, same.Problem);
                    return null;
                }

                // A disk can need longer than the loop may stand still.
                (SavedSettings saved, group.Secrets) = await Task.Run(() =>
                    (_store.Save(service, name, signer, overrides, trial.Author, group.Earlier, before, trial.Candidate.NewSecrets), LoadSecrets(loaded.Holder, group.Schema, signer, collects: false)));
                if (saved.Notice is { } notice) Log.Warn($"The settings of this machine for {name}: {notice}");
                trial.Notice = saved.Notice;
                Keep(saved.Revision, saved.Notice);
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
            {
                Log.Error(exception, $"The settings of this machine for {name} cannot be written.");
                (StoredSettings stored, group.Secrets) = await Task.Run(() => (_store.Load(service, name, signer), LoadSecrets(loaded.Holder, group.Schema, signer, collects: true)));
                string error = $"The new settings cannot be saved: {exception.Message}";
                if (before.Matches(stored.Current, stored.Problem)) return error;

                // The new version can have its name although the disk has reported an error.
                if (stored is { Problem: null, Current: { } current } && current.Revision > (before.Current?.Revision ?? 0) && StoredSettings.SameValues(current.Values, overrides))
                {
                    trial.Notice = $"The disk has reported an error, so a power cut can bring the old settings back: {exception.Message}";
                    Keep(current, trial.Notice);
                    return null;
                }

                if (stored.Current is not null)
                {
                    // The file has changed in another way, such as from a damaged one to its backup. The next start of the machine finds this too.
                    group.Stored = stored;
                    group.Merged = Merge(loaded.Holder, group);
                    await loaded.Holder.ReloadAsync();
                    return $"{error} The disk has the revision {stored.Current.Revision} now. {stored.Problem}".TrimEnd();
                }

                // Nobody knows what the next start of the machine finds. Until then, the values in the memory are those that worked.
                group.Uncertainty = $"The disk has failed during a change, so it is not known which settings it has. {exception.Message}";
                return $"{error} It is not known which settings the disk has now, so {name} cannot be changed until the disk can be read.";
            }
        }
        finally
        {
            _files.Release();
        }

        void Keep(StoredRevision revision, string? notice)
        {
            group.Stored = new StoredSettings(revision, notice);
            group.Merged = Mode == SettingsMode.Normal ? trial.Candidate.Merged : Merge(loaded.Holder, group);
        }
    }

    /// <summary>Reads the file of a group whose last change the disk did not end.</summary>
    /// <exception cref="JsonRpcException">The file still cannot be read (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private async Task ReadAgainAsync(Loaded loaded, Group group)
    {
        (string service, string name) = (loaded.Holder.Id, group.Schema.Name);
        await _files.WaitAsync();
        try
        {
            (StoredSettings stored, StoredSecrets secrets) = await Task.Run(() => (_store.Load(service, name, loaded.Owner.Signer!), LoadSecrets(loaded.Holder, group.Schema, loaded.Owner.Signer!, collects: false)));
            if (stored.Current is null && (stored.Problem is not null || group.Stored.Current is not null)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{group.Uncertainty} {stored.Problem ?? "The file is gone."}");
            bool isOld = StoredSettings.SameValues(stored.Current?.Values ?? group.Earlier, group.Overrides);
            group.Stored = stored;
            group.Secrets = secrets;
            group.Uncertainty = null;
            if (!isOld)
            {
                group.Merged = Merge(loaded.Holder, group);
                await loaded.Holder.ReloadAsync();
            }
            Renew(group);
        }
        finally
        {
            _files.Release();
        }
    }

    private static SettingsChange CreateUndone(string error) => new(SettingsResult.Undone, "undone", Error: Limit(error));

    private static string Limit(string error) => error.Length <= MaxErrorLength ? error : $"{error.AsSpan(0, MaxErrorLength)}…";

    private static SettingsChange CreateSaved(Trial trial, string? more = null)
    {
        string notice = string.Join(' ', new[] { trial.Candidate.Hidden, trial.Candidate.Notice, trial.Notice, more }.Where(static text => text is not null));
        return new SettingsChange(SettingsResult.Saved, "saved", Revision: trial.Group.Stored.Current?.Revision ?? 0, Notice: notice.Length == 0 ? null : notice);
    }

    private void SetStep(Trial trial, Step step, TimeSpan? time = null, TimeSpan? since = null)
    {
        var change = new SettingsChange(SettingsResult.Running, step.ToString().ToLowerInvariant(), NeedsConfirmation: step == Step.Confirming, Proposal: trial.Question?.Number);
        TimeSpan? end = time is { } rest ? (since ?? _time.GetElapsedTime(0)) + rest : null;
        trial.Operation.Step = step;
        trial.Operation.State.Value = new OperationState(change, end);

        // The client that has asked follows the change, but cannot do anything for it.
        if (trial.Question is { Operation: var asked })
        {
            asked.Step = step;
            asked.State.Value = new OperationState(change with { NeedsConfirmation = false }, end);
        }
        OnChanged();
    }

    private int? GetSecondsLeft(TimeSpan? end) => end is { } time ? (int)Math.Ceiling(Math.Max(0, (time - _time.GetElapsedTime(0)).TotalSeconds)) : null;

    private static string GetHash<T>(T request, JsonTypeInfo<T> type) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, type)));

    /// <summary>A request that System has accepted, or checks now.</summary>
    /// <param name="id">The id that the client has chosen. Nobody else learns it, and it is in no message.</param>
    /// <param name="caller">The client, which alone can follow and confirm the change.</param>
    /// <param name="request">Tells whether another request with this id is the same.</param>
    private sealed class Operation(string id, SettingsCaller caller, string request)
    {
        private readonly TaskCompletionSource _confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string Id => id;

        internal SettingsCaller Caller => caller;

        internal string Request => request;

        /// <summary>The answer to the request, for everybody who sends it again.</summary>
        internal Task<SettingProblem[]> Answer { get; set; } = null!;

        internal Step Step { get; set; }

        internal Watched<OperationState> State { get; } = new(new OperationState(new SettingsChange(SettingsResult.Running, "checking")));

        internal Task Confirmed => _confirmed.Task;

        internal bool IsConfirmed => _confirmed.Task.IsCompleted;

        /// <summary>Gets whether a service changes its own settings.</summary>
        internal bool IsOwn { get; init; }

        /// <summary>Gets or sets whether the client asks a person, and only follows what comes of it.</summary>
        internal bool IsQuestion { get; set; }

        /// <summary>Gets or sets whether the caller lost access before acceptance. A later grant does not revive the request.</summary>
        internal bool IsWithdrawn { get; set; }

        internal void Confirm() => _confirmed.TrySetResult();
    }

    /// <param name="Change">What a client sees, without the time that is left.</param>
    /// <param name="End">When the step ends at the latest, on the clock since the start of the machine.</param>
    /// <param name="IsForgotten">The request was refused.</param>
    private sealed record OperationState(SettingsChange Change, TimeSpan? End = null, bool IsForgotten = false);

    /// <summary>A change that was accepted.</summary>
    private sealed class Trial(Operation operation, Loaded loaded, Group group, Candidate candidate, SettingsAuthor author)
    {
        internal Operation Operation => operation;

        internal Loaded Loaded => loaded;

        internal Group Group => group;

        /// <summary>Gets or sets what the group has after the change. The process on trial can convert old settings of it.</summary>
        internal Candidate Candidate { get; set; } = candidate;

        internal SettingsAuthor Author => author;

        internal bool NeedsConfirmation { get; init; }

        /// <summary>Gets the question that led to the change, or <see langword="null"/>. Its client follows the change too.</summary>
        internal Question? Question { get; init; }

        /// <summary>Gets the process that changes its own settings, or <see langword="null"/>.</summary>
        internal OwnChange? Own { get; init; }

        /// <summary>Gets or sets the values that the process has to use while it runs: first the new ones, and the old ones when it goes back. It is <see langword="null"/> when a new process gets the new values.</summary>
        internal ServiceUse? Use { get; set; }

        /// <summary>Gets or sets the process of the service with the new values. System itself has none.</summary>
        internal ServiceTrial? Launch { get; set; }

        /// <summary>Why the process on trial refused the values. This goes to the client, not the log.</summary>
        internal string? Refusal { get; set; }

        /// <summary>What the disk has said, although the new values are saved.</summary>
        internal string? Notice { get; set; }
    }
}

/// <summary>Who asks for a change of settings.</summary>
/// <param name="Component">The id of the service that calls System.</param>
/// <param name="Key">The key of the paired PC for which it calls, or <see langword="null"/>. Two PCs can have the same name.</param>
/// <param name="Name">The name of this PC for people.</param>
internal sealed record SettingsCaller(string Component, string? Key = null, string? Name = null)
{
    /// <summary>Gets whether both are the same client, also over different connections.</summary>
    internal bool IsSame(SettingsCaller other) => Component == other.Component && Key == other.Key;
}

/// <summary>What the values of this machine do in the system that runs now.</summary>
internal enum SettingsMode
{
    /// <summary>They count, and can change.</summary>
    Normal,

    /// <summary>The rescue mode: they do not count, because one of them can be the reason why the normal system does not work. A person can see and reset them.</summary>
    Rescue,

    /// <summary>The setup mode, or a system whose state is only in the memory: there are none, and none can be saved.</summary>
    InMemory,
}
