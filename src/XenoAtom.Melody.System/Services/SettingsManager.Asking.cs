// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// The questions to a person. A client that can only propose asks one. Another client, which can change everything, answers for the person. Then the change runs as each other one.
// While a question is open, nothing waits for it and nothing is different: it has no gate, and the service does not know it.
internal sealed partial class SettingsManager
{
    /// <summary>How long a question is open.</summary>
    internal static readonly TimeSpan QuestionTime = TimeSpan.FromMinutes(10);

    /// <summary>How many questions can be open. Each client has one at most.</summary>
    internal const int MaxQuestions = 16;

    private const string ProposePermission = "melody.settings/propose";

    // Also those that are still checked, so a client cannot have several checks at the same time.
    private readonly List<Question> _questions = [];
    private readonly Watched<SettingsProposal[]> _proposals = new([]);
    private int _lastProposal;

    /// <summary>Asks a person for a change, see <see cref="ISettings.ProposeAsync"/>.</summary>
    internal Task<SettingProblem[]> ProposeAsync(SettingsRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, $"propose {GetHash(request, SettingsJson.Default.SettingsRequest)}", request.Reason,
            operation => AskAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request)), cancellationToken);

    /// <summary>Asks a person for the return to an earlier version, see <see cref="ISettings.ProposeUndoAsync"/>.</summary>
    internal Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, $"propose {GetHash(request, SettingsJson.Default.UndoRequest)}", request.Reason,
            operation => AskAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request)), cancellationToken);

    /// <summary>Asks a person for the replacement of all that this machine sets for a group, see <see cref="ISettings.ProposeApplyAsync"/>.</summary>
    internal Task<SettingProblem[]> ProposeApplyAsync(ApplyRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, $"propose {GetHash(request, SettingsJson.Default.ApplyRequest)}", request.Reason,
            operation => AskAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request.Overrides)), cancellationToken);

    /// <summary>Gets a question that is open, see <see cref="ISettings.GetProposalAsync"/>.</summary>
    internal SettingsQuestion GetQuestion(int number) => FindQuestion(number, view: null).Shown;

    /// <summary>Allows a change for a person, see <see cref="ISettings.AllowAsync"/>.</summary>
    internal Task<SettingProblem[]> AllowAsync(int number, string view, string id, SettingsCaller caller, CancellationToken cancellationToken)
    {
        return BeginAsync(id, caller, $"allow {number} {view}", reason: null, AllowAsync, cancellationToken);

        async Task<SettingProblem[]> AllowAsync(Operation operation)
        {
            Question question = FindQuestion(number, view, caller);
            question.IsTaken = true;
            try
            {
                SettingProblem[] problems = await AcceptAsync(operation, question.Group.Schema.Name, question.View, question.Author with { AllowedBy = caller.Name ?? caller.Component }, async (loaded, group, check) =>
                {
                    // Nobody has seen another result.
                    Candidate candidate = await CreateCandidateAsync(loaded, group, question.Overrides, check);
                    if (candidate.Problems.Length > 0 || DescribeDifferences(group, candidate).SequenceEqual(question.Shown.Changes)) return candidate;
                    Close(question, SettingsResult.Expired, "The change would do something else now.");
                    throw CreateOldRevision(group.Schema.Name);
                }, question);
                if (problems.Length > 0 && _questions.Contains(question)) Close(question, SettingsResult.Expired, $"The change does not work any more. {string.Join(' ', (IEnumerable<SettingProblem>)problems)}");
                return problems;
            }
            finally
            {
                question.IsTaken = false;
            }
        }
    }

    /// <summary>Refuses a change for a person, see <see cref="ISettings.RefuseAsync"/>.</summary>
    internal void Refuse(int number, string view, SettingsCaller caller) => Close(FindQuestion(number, view, caller), SettingsResult.Refused);

    /// <summary>A paired PC has lost its access. Its questions and requests still being checked can no longer be accepted.</summary>
    /// <param name="key">The key of the PC.</param>
    internal void ExpireQuestionsOf(string key)
    {
        foreach (Operation operation in _operations.Values)
        {
            if (operation.Step == Step.Checking && operation.Caller.Key == key) operation.IsWithdrawn = true;
        }
        foreach (Question question in _questions.Where(question => question.Number > 0 && question.Operation.Caller.Key == key).ToArray())
            Close(question, SettingsResult.Expired, "The PC that has asked is not paired any more.");
    }

    /// <summary>Checks a change as if it would begin now, and asks a person. Nothing waits for the answer.</summary>
    private async Task<SettingProblem[]> AskAsync(Operation operation, string name, string view, SettingsAuthor author, Func<Loaded, Group, ServiceCheck, Task<Candidate>> create)
    {
        if (Mode == SettingsMode.InMemory) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        if (FindHolder(name) is null) throw NotFound(name);
        CloseOldQuestions();
        if (_questions.Exists(other => other.Operation.Caller.IsSame(operation.Caller))) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "You have asked for another change already, and nobody has answered yet. It ends after ten minutes.");
        if (_questions.Count >= MaxQuestions) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"{MaxQuestions} questions wait for a person already. Ask again later.");
        operation.IsQuestion = true;
        var question = new Question(operation, view, author);
        _questions.Add(question);
        try
        {
            Loaded loaded = await LoadAsync(name);
            Group group = loaded.Find(name);
            ThrowIfOld();
            if (group.Uncertainty is { } uncertainty) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, uncertainty);

            // Its end changes the view, so nobody could answer.
            if (_trial?.Group == group) throw new JsonRpcException(SettingsErrorCodes.Busy, $"Another change of {name} is tried now. Ask again after its end.");
            Candidate candidate = await CheckChangeAsync(loaded, group, author, create, waits: false, ThrowIfOld);
            if (candidate.Problems.Length > 0) return candidate.Problems;

            SettingDifference[] differences = DescribeDifferences(group, candidate);
            if (differences.Length == 0) return [new SettingProblem(string.Empty, "This changes nothing.")];
            var proposal = new SettingsProposal(_lastProposal + 1, author.By, author.For, name, FindRisk(loaded.Holder, group.Schema).ToString());
            var shown = new SettingsQuestion(proposal, view, author.Reason, differences);
            if (GetMessageSize(shown, SettingsJson.Default.SettingsQuestion) is var size and > MaxStateBytes)
                return [new SettingProblem(string.Empty, $"The question would have {size} bytes, and a person can only get {MaxStateBytes}. Ask for less at once.")];

            _lastProposal++;
            question.Open(loaded, group, candidate.Overrides, shown);
            operation.Step = Step.Asking;
            operation.State.Value = new OperationState(new SettingsChange(SettingsResult.Running, "asking", Proposal: question.Number), _time.GetElapsedTime(0) + QuestionTime);
            Publish();
            _ = ExpireLaterAsync(question);
            Log.Info($"{author.By} asks a person to allow a change of {name}, with the question {question.Number}.");
            return [];

            void ThrowIfOld()
            {
                if (_manager.IsStopping) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine stops.");
                if (operation.IsWithdrawn || !CanAsk(operation.Caller)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{author.For ?? author.By} may not ask for a change any more.");
                if (group.View != view || !IsCurrent(loaded)) throw CreateOldRevision(name);
            }
        }
        finally
        {
            if (question.Number == 0) _questions.Remove(question);
        }
    }

    private async Task ExpireLaterAsync(Question question)
    {
        await Task.Delay(QuestionTime, _time, question.Closed).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        CloseOldQuestions();
    }

    /// <summary>Finds a question for the client that answers it.</summary>
    /// <exception cref="JsonRpcException">It is not open (<see cref="JsonRpcErrorCodes.NotFound"/>), the client has asked itself (<see cref="JsonRpcErrorCodes.Denied"/>), or somebody else has just allowed it
    /// (<see cref="SettingsErrorCodes.Busy"/>).</exception>
    private Question FindQuestion(int number, string view, SettingsCaller caller)
    {
        // A missing view is only valid when reading a question, never when answering one.
        if (string.IsNullOrEmpty(view)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "An answer needs the view of the question.");
        Question question = FindQuestion(number, view);
        if (question.Operation.Caller.IsSame(caller)) throw new JsonRpcException(JsonRpcErrorCodes.Denied, "Nobody can answer its own question. Another program or another paired PC has to do it.");
        return !question.IsTaken ? question : throw new JsonRpcException(SettingsErrorCodes.Busy, "Somebody else has allowed this a moment ago, and System checks it now.");
    }

    /// <summary>Finds a question. The view tells whether the person has seen this one, and not one from before the last start of System.</summary>
    private Question FindQuestion(int number, string? view)
    {
        // The timer can be late.
        CloseOldQuestions();
        return _questions.Find(question => question.Number > 0 && question.Number == number && (view is null || question.View == view))
            ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The question {number} is not open any more. Somebody has answered it, the settings have changed, or its time is over.");
    }

    /// <summary>Closes the questions that nobody can answer any more.</summary>
    private void CloseOldQuestions()
    {
        foreach (Question question in _questions.Where(static question => question.Number > 0).ToArray())
        {
            string name = question.Group.Schema.Name;
            if (GetSecondsLeft(question.Operation.State.Value.End) == 0) Close(question, SettingsResult.Expired, $"Nobody has answered within {QuestionTime.TotalMinutes:0} minutes.");
            else if (question.Group.View != question.View || !IsCurrent(question.Loaded))
                Close(question, SettingsResult.Expired, $"The settings of {name} have changed since the question.");
            else if (!CanAsk(question.Operation.Caller)) Close(question, SettingsResult.Expired, $"{question.Author.By} may not ask for a change any more.");
        }
    }

    /// <summary>Ends a question without a change.</summary>
    private void Close(Question question, string result, string? error = null)
    {
        Remove(question);
        Log.Info($"The question {question.Number} about {question.Group.Schema.Name} has ended without a change: {result}.");
        End(question.Operation, new SettingsChange(result, result, Proposal: question.Number, Error: error is null ? null : Limit(error)));
    }

    private void Remove(Question question)
    {
        _questions.Remove(question);
        question.Close();
        Publish();
    }

    private void Publish() => _proposals.Value = [.. _questions.Where(static question => question.Number > 0).OrderBy(static question => question.Number).Select(static question => question.Shown.Proposal)];

    private bool CanAsk(SettingsCaller caller) => HasPermissions(caller, ReadPermission, ProposePermission);

    /// <summary>Gets whether a service still has permissions. It keeps its question over a restart, and its next process can have another version with other rights.</summary>
    private bool HasPermissions(SettingsCaller caller, params ReadOnlySpan<string> permissions)
    {
        JsonRpcContractInfo contract = JsonRpcContract<ISettings>.Info;
        if (_manager.Plan.Find(caller.Component) is not { } service || _manager.Policy.Find(caller.Component) is not { } rule) return false;
        _manager.Plan.FindProvider(contract.Name, contract.Version, out ProvidedContract? provided);
        var client = new BrokerClient(service.Id, ServiceRights.Compute(_manager.Plan, service.Manifest, rule));
        if (caller.Key is not null && !client.RelaysPcs) return false;
        ServiceCaller? now = client.GetCaller(contract.Name, contract.Version, provided);
        foreach (string permission in permissions)
        {
            if (now?.HasPermission(permission) != true) return false;
        }
        return true;
    }

    /// <summary>Describes what a change does to each setting and to each entry, with the words of the service and not with those of the client.</summary>
    private static SettingDifference[] DescribeDifferences(Group group, Candidate candidate)
    {
        SettingsSchema schema = group.Schema;
        JsonObject previous = group.Merged.PublicOverrides(group.Overrides), next = candidate.Merged.PublicOverrides(candidate.Overrides);

        // Without one entry, another one can count that was left out before.
        return [.. SettingsLayers.FindChanged(schema, group.Overrides, candidate.Overrides).Concat(group.Merged.FindChanged(candidate.Merged)).DistinctBy(SettingPath.Join).Select(target =>
        {
            SettingNode? type = schema.Root.Find(target[0])?.Type;
            string? before = SettingsLayers.FindText(schema, previous, target), after = SettingsLayers.FindText(schema, next, target);
            SettingEditKind action = after is null ? SettingEditKind.Reset : after == "null" && target.Length > 1 ? SettingEditKind.Remove : SettingEditKind.Set;
            return new SettingDifference(SettingPath.Join(target), type?.Description ?? string.Empty, action.ToString().ToLowerInvariant(), group.Merged.Find(target), candidate.Merged.Find(target), before, after);
        })];
    }

    /// <summary>What a client asks a person for.</summary>
    /// <param name="operation">The request, which the client follows.</param>
    /// <param name="view">The values that count while it is open.</param>
    /// <param name="author">Who asks.</param>
    private sealed class Question(Operation operation, string view, SettingsAuthor author)
    {
        private readonly CancellationTokenSource _closed = new();

        internal Operation Operation => operation;

        internal string View => view;

        internal SettingsAuthor Author => author;

        /// <summary>Gets the number, or 0 while System still checks the request.</summary>
        internal int Number => Shown?.Proposal.Number ?? 0;

        internal Loaded Loaded { get; private set; } = null!;

        internal Group Group { get; private set; } = null!;

        /// <summary>Gets all that this machine would set. This and nothing else is what a person allows.</summary>
        internal JsonObject Overrides { get; private set; } = null!;

        internal SettingsQuestion Shown { get; private set; } = null!;

        /// <summary>Gets or sets whether a client has allowed it, and System checks this now.</summary>
        internal bool IsTaken { get; set; }

        internal CancellationToken Closed => _closed.Token;

        internal void Open(Loaded loaded, Group group, JsonObject overrides, SettingsQuestion shown) => (Loaded, Group, Overrides, Shown) = (loaded, group, overrides, shown);

        internal void Close() => _closed.Cancel();
    }
}
