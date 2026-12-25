// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>The settings of a machine that does what the test says. It remembers each request that changes something.</summary>
internal sealed class FakeSettings : ISettings
{
    private readonly State<SettingsProposal[]> _proposals = new([]);
    private readonly Dictionary<int, SettingsQuestion> _questions = [];
    private readonly List<string> _requests = [];
    private int _readerCount;

    internal SettingsGroup[] Groups { get; set; } = [new("melody.display", "melody.display", "How the machine makes its picture.", "LosesScreen", true), new("melody.time", "melody.time", "Where the time comes from.", "None", false)];

    /// <summary>Gets the values of each group.</summary>
    internal State<SettingsState> Values { get; } = new(Samples.State);

    /// <summary>Gets how many streams of <see cref="Values"/> are open.</summary>
    internal int ReaderCount => Volatile.Read(ref _readerCount);

    /// <summary>Gets what a change tells to its client. A test sets the next state.</summary>
    internal State<SettingsChange> Change { get; private set; } = new(new SettingsChange(SettingsResult.Running, "checking"));

    /// <summary>Gets or sets what describes the groups.</summary>
    internal string Schema { get; set; } = Samples.Schema;

    /// <summary>Gets or sets what answers a request that begins or allows a change. It can throw.</summary>
    internal Func<Task<SettingProblem[]>> OnChange { get; set; } = static () => Task.FromResult<SettingProblem[]>([]);

    /// <summary>Gets or sets what answers a refusal. It can throw. Otherwise the question is gone.</summary>
    internal Func<Task>? OnRefuse { get; set; }

    /// <summary>Gets or sets what answers a confirmation. It can throw.</summary>
    internal Func<Task> OnConfirm { get; set; } = static () => Task.CompletedTask;

    /// <summary>Gets the id of the last change.</summary>
    internal string Id { get; private set; } = "";

    /// <summary>Gets the text of each password that a request had. The requests do not have it.</summary>
    internal List<string> Passwords { get; } = [];

    /// <summary>Gets the requests until now.</summary>
    internal string[] Requests
    {
        get
        {
            lock (_requests) return [.. _requests];
        }
    }

    /// <summary>Opens questions. Those before are gone.</summary>
    internal void Ask(params SettingsQuestion[] questions)
    {
        lock (_questions)
        {
            _questions.Clear();
            foreach (SettingsQuestion question in questions) _questions.Add(question.Proposal.Number, question);
        }
        _proposals.Value = [.. questions.Select(static question => question.Proposal)];
    }

    public async Task<SettingsGroup[]> ListAsync(string? after, CancellationToken cancellationToken) => [.. Groups.Where(group => string.CompareOrdinal(group.Name, after) > 0).Take(1)];

    public IAsyncEnumerable<SettingsProposal[]> WatchProposalsAsync(CancellationToken cancellationToken) => _proposals.WatchAsync(cancellationToken);

    public Task<SettingsQuestion> GetProposalAsync(int proposal, CancellationToken cancellationToken)
    {
        lock (_questions) return _questions.TryGetValue(proposal, out SettingsQuestion? question) ? Task.FromResult(question) : throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The question {proposal} is not open any more.");
    }

    public Task<SettingProblem[]> AllowAsync(int proposal, string view, string id, CancellationToken cancellationToken)
    {
        Id = id;
        Add($"allow {proposal} {view}");
        return OnChange();
    }

    public Task RefuseAsync(int proposal, string view, CancellationToken cancellationToken)
    {
        Add($"refuse {proposal} {view}");
        if (OnRefuse is not null) return OnRefuse();
        SettingsQuestion[] others;
        lock (_questions) others = [.. _questions.Values.Where(question => question.Proposal.Number != proposal)];
        Ask(others);
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<SettingsChange> WatchChangeAsync(string id, CancellationToken cancellationToken)
    {
        if (id != Id) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "System does not know this change.");
        return WatchAsync();

        async IAsyncEnumerable<SettingsChange> WatchAsync()
        {
            await foreach (SettingsChange change in Change.WatchAsync(cancellationToken))
            {
                yield return change;
                if (change.Result != SettingsResult.Running) yield break;
            }
        }
    }

    public Task ConfirmAsync(string id, CancellationToken cancellationToken)
    {
        Add(id == Id ? "confirm" : "confirm another change");
        return OnConfirm();
    }

    public Task<string> DescribeAsync(string group, CancellationToken cancellationToken) => Task.FromResult(Schema);

    public Task<SettingMatch[]> SearchAsync(string words, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async IAsyncEnumerable<SettingsState> WatchAsync(string group, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _readerCount);
        try
        {
            await foreach (SettingsState state in Values.WatchAsync(cancellationToken)) yield return state;
        }
        finally
        {
            Interlocked.Decrement(ref _readerCount);
        }
    }

    public IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ChangeAsync(SettingsRequest request, CancellationToken cancellationToken)
    {
        SettingEdit edit = request.Edits.Single();
        return ChangeAsync(request.Id, $"{edit.Kind} {request.Group} {request.View} {edit.Path} {edit.Value}".TrimEnd());
    }

    public Task<SettingProblem[]> SetPasswordsAsync(PasswordsRequest request, CancellationToken cancellationToken)
    {
        Assert.IsEmpty(request.Edits);
        SettingPassword password = request.Passwords.Single();
        Passwords.Add(password.Text);
        return ChangeAsync(request.Id, $"password {request.Group} {request.View} {password.Path}");
    }

    private Task<SettingProblem[]> ChangeAsync(string id, string request)
    {
        // A second request with the same id is the same change.
        Add(id == Id ? $"{request} again" : request);
        Id = id;
        return OnChange();
    }

    public Task<SettingProblem[]> UndoAsync(UndoRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingsPreview> PreviewAsync(string group, string overrides, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ProposeAsync(SettingsRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ProposeUndoAsync(UndoRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SettingProblem[]> ProposeApplyAsync(ApplyRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    private void Add(string request)
    {
        lock (_requests) _requests.Add(request);
    }
}

/// <summary>A value that others can follow.</summary>
internal sealed class State<T>(T value)
{
    private readonly Lock _gate = new();
    private T _value = value;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _failure;

    internal T Value
    {
        get
        {
            lock (_gate) return _value;
        }
        set
        {
            lock (_gate)
            {
                _value = value;
                Notify();
            }
        }
    }

    /// <summary>Ends the streams as a lost connection does. The next ones begin with the value.</summary>
    internal void Fail(int code, string message)
    {
        lock (_gate)
        {
            _failure = new JsonRpcException(code, message);
            Notify();
            _failure = null;
        }
    }

    internal async IAsyncEnumerable<T> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            T value;
            Task changed;
            lock (_gate) (value, changed) = (_value, _changed.Task);
            yield return value;
            await changed.WaitAsync(cancellationToken);
        }
    }

    private void Notify()
    {
        TaskCompletionSource changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_failure is null) changed.SetResult();
        else changed.SetException(_failure);
    }
}
