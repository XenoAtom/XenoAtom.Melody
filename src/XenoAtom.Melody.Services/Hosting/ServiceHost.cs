// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The life of one service, from the start that System asks for to its end. <see cref="MelodyHost"/> and the tests use the same class.
/// </summary>
/// <remarks>Everything runs on the loop, except what is marked.</remarks>
internal sealed class ServiceHost : ProcessHost
{
    /// <summary>How long a stop waits for calls and for work in the background after their tokens are cancelled.</summary>
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(2);

    private readonly Dictionary<JsonRpcConnection, Task> _clients = [];

    // Any thread can read it. Each change of the service itself replaces it.
    private volatile TaskCompletionSource _settingsSaved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // One for each user that has ever called, and these are only the services and apps of the machine.
    private readonly Dictionary<uint, LoopShare> _shares = [];
    private ServiceContext? _context;
    private object? _instance;
    private Task? _started;
    private Task? _stopped;
    private bool _isReady;

    // Any thread can use these, under the lock.
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _background = [];

    /// <summary>Creates the host. It does nothing before <see cref="ProcessHost.Start"/>.</summary>
    /// <param name="service">The generated code of the service.</param>
    /// <param name="loop">The loop for the service. The caller ends it after <see cref="ProcessHost.Ended"/>.</param>
    /// <param name="control">The connection to System.</param>
    /// <param name="platform">The machine, or a test.</param>
    internal ServiceHost(MelodyServiceInfo service, ServiceLoop loop, IJsonRpcTransport control, ServicePlatform platform) : base(loop, control, platform) => Service = service;

    internal MelodyServiceInfo Service { get; }

    /// <summary>Gets how many connections and objects one client can have. A test has a smaller limit, because it also holds the other ends.</summary>
    internal int MaxConnectionsOfClient { get; init; } = ServicePlatform.MaxConnectionsOfClient;

    internal override string Id => Service.Id;

    /// <summary>Gets a task that ends when the settings of the process are saved.</summary>
    internal Task SettingsSaved => _settingsSaved.Task;

    /// <summary>The process uses settings from now on that are not saved.</summary>
    internal void TrySettings() => _settingsSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private protected override bool HasStopped => _stopped is { IsCompletedSuccessfully: true };

    public override Task StartAsync(StartInfo info, CancellationToken cancellationToken)
    {
        if (_started is not null || IsEnding || _stopped is not null) throw RefuseStart(info);
        _started = StartServiceAsync(info, cancellationToken);
        _ = EndAfterFailedStartAsync(_started);
        return _started;
    }

    public override Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        MelodySettingsInfo settings = FindSettings(group);
        try
        {
            return Task.FromResult(settings.Check(values));
        }
        catch (Exception exception)
        {
            ReportFailure("check", group, exception);
            return Task.FromResult<SettingProblem[]>([new SettingProblem(string.Empty, $"The service cannot check these values: its code failed with {exception.GetType().Name}. The log has more.")]);
        }
    }

    public override Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        MelodySettingsInfo settings = FindSettings(group);
        string? result;
        try
        {
            result = settings.Replace(values);
        }
        catch (Exception exception)
        {
            ReportFailure("conversion", group, exception);
            throw new JsonRpcException(JsonRpcErrorCodes.InternalError, $"The service cannot convert this value: its code failed with {exception.GetType().Name}. The log has more.");
        }
        return Task.FromResult(result ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The settings '{group}' have none that is replaced."));
    }

    public override async Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        MelodySettingsInfo settings = FindSettings(group);
        if (!_isReady || _stopped is not null || IsEnding) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The service '{Service.Id}' can use other settings only while it is ready.");

        // It is not disposed, because the service can keep its token.
        CancellationToken isOver = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping).Token;
        try
        {
            await _context!.UseSettingsAsync(settings, values, values => settings.UseAsync(_instance!, values, isOver), isOver);
            return null;
        }
        catch (Exception exception) when (!isOver.IsCancellationRequested)
        {
            Platform.Report(Id, LogLevel.Error, $"The service cannot use other settings of '{group}'.", exception);
            return exception.Message;
        }
    }

    private MelodySettingsInfo FindSettings(string group) =>
        Service.Settings.FirstOrDefault(settings => settings.Name == group) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The program of '{Service.Id}' has no settings '{group}'.");

    /// <summary>Logs that code of the record failed. Not the message, which can repeat a value: whoever reads the log may not have the right to read the settings.</summary>
    private void ReportFailure(string what, string group, Exception exception) =>
        Platform.Report(Id, LogLevel.Error, $"The {what} of the settings '{group}' failed with {exception.GetType()}.\n{exception.StackTrace}");

    public override Task KeepSettingsAsync(CancellationToken cancellationToken)
    {
        _settingsSaved.TrySetResult();
        return Task.CompletedTask;
    }

    public override async Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken)
    {
        // A client can have many connections, and an object that it gets has one of its own. The other clients must not wait for all of them.
        if (!_shares.TryGetValue(caller.User, out LoopShare? share)) _shares.Add(caller.User, share = new LoopShare(Loop) { MaxConnections = MaxConnectionsOfClient });
        JsonRpcException? refusal = share.GetRefusal();
        IJsonRpcTransport transport = Platform.CreateTransport(share, connection, GetMaxAttachments(contract, version));
        var client = new JsonRpcConnection(transport, new JsonRpcOptions
        {
            Context = Loop,
            State = caller,
            Authorize = static authorization => ((ServiceCaller)authorization.Connection.State!).HasPermission(authorization.Permission),
            IsTracingEnabled = IsDevelopment,
            MaxQueuedBytes = ServicePlatform.MaxQueuedBytes,
            TimeProvider = Time,
            OnFailure = OnCallFailed,
            CreateObjectPair = () => Platform.CreateObjectPair(share),
        });

        if (!_isReady || _stopped is not null || IsEnding)
        {
            // Without a reason, the calls of the client go to the next process.
            await client.CloseAsync();
        }
        else if (refusal is not null)
        {
            await client.CloseAsync(refusal);
        }
        else if (!Service.ServeService(client, _instance!, contract, version))
        {
            await client.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The service '{Service.Id}' does not offer {contract} {version}."));
        }
        else
        {
            _clients.Add(client, ForgetAfterEndAsync(client));

            // Its first call can already be there. It is not a part of this one, so it gets a turn of its own, unless the service stops before.
            Loop.Post(_ =>
            {
                if (_stopped is null && !IsEnding) client.Start();
            }, null);
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopped is null)
        {
            _stopped = StopServiceAsync(cancellationToken);
            _ = EndAfterStopAsync(_stopped);
        }
        return _stopped;
    }

    internal override string DescribeMissing(Type type, JsonRpcContractInfo contract) => Platform.DescribeMissing(Id, isApp: false, type, contract);

    /// <summary>The connections of a service end with the service.</summary>
    internal override ValueTask DisposeClientAsync() => ValueTask.CompletedTask;

    /// <summary>From any thread.</summary>
    internal void RunInBackground(Func<CancellationToken, Task> work)
    {
        Task task = RunAsync(work);
        lock (_gate)
        {
            _background.RemoveWhere(static task => task.IsCompleted);
            _background.Add(task);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        try
        {
            await Loop.InvokeAsync(() => work(Stopping)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
        }
        catch (InvalidOperationException) when (Loop.HasEnded)
        {
            // The service has ended before the work has started.
        }
        catch (Exception exception)
        {
            if (Stopping.IsCancellationRequested) Platform.Report(Id, LogLevel.Warn, "Work in the background failed while the service stopped.", exception);
            else Fail("Work in the background failed.", exception);
        }
    }

    private async Task StartServiceAsync(StartInfo info, CancellationToken cancellationToken)
    {
        Take(info);
        if (!info.IsTrial) _settingsSaved.TrySetResult();
        try
        {
            if (info.Id != Service.Id) throw new InvalidOperationException($"This program is the service '{Service.Id}', and not '{info.Id}'.");
            if (IsDevelopment) LoopMethods.Follow();
            _context = new ServiceContext(this, info);
            _instance = Platform.CreateService(Service, _context);
            if (_instance is IServiceStart service)
            {
                // It is not disposed, because the service can keep its token.
                await service.StartAsync(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stopping).Token);
            }
            Stopping.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Platform.Report(Id, LogLevel.Fatal, "The service cannot start.", exception);
            throw new JsonRpcException(ServiceErrorCodes.StartFailed, exception.Message, exception);
        }

        _isReady = true;

        // Not before: the first code of a program always takes long, because it is compiled.
        Loop.OnBlocked = OnBlocked;
    }

    private async Task EndAfterFailedStartAsync(Task started)
    {
        try
        {
            await started;
        }
        catch (Exception exception)
        {
            await WaitForAnswerAsync();

            // A stop during the start ends the service itself.
            if (_stopped is null) await EndAsync(exception.InnerException ?? exception, null);
        }
    }

    private async Task StopServiceAsync(CancellationToken cancellationToken)
    {
        CancelStopping();
        foreach (JsonRpcConnection client in _clients.Keys.ToArray()) _ = client.CloseAsync();
        await WaitForWorkAsync();

        try
        {
            if (_isReady && _instance is IServiceStop service) await service.StopAsync(cancellationToken);
            if (_instance is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else if (_instance is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception exception)
        {
            Platform.Report(Id, LogLevel.Error, "The service failed while it stopped.", exception);
            throw new JsonRpcException(ServiceErrorCodes.Failed, exception.Message, exception);
        }
    }

    /// <summary>Waits for the calls, the work in the background and the start, whose tokens are cancelled.</summary>
    private async Task WaitForWorkAsync()
    {
        List<Task> tasks = [.. _clients.Values];
        lock (_gate) tasks.AddRange(_background);
        if (_started is not null) tasks.Add(_started);

        Task all = Task.WhenAll(tasks);
        using var isOver = new CancellationTokenSource();
        if (await Task.WhenAny(all, Task.Delay(s_stopTimeout, Loop.Time, isOver.Token)) != all)
        {
            Platform.Report(Id, LogLevel.Warn, $"Something still runs {s_stopTimeout.TotalSeconds:0} seconds after its {nameof(CancellationToken)} was cancelled. The service stops without waiting for it.");
        }
        await isOver.CancelAsync();
    }

    private async Task EndAfterStopAsync(Task stopped)
    {
        Exception? failure = null;
        try
        {
            await stopped;
        }
        catch (Exception exception)
        {
            failure = exception.InnerException ?? exception;
        }
        await WaitForAnswerAsync();
        await EndAsync(failure, null);
    }

    private async Task ForgetAfterEndAsync(JsonRpcConnection client)
    {
        try
        {
            await client.Completion;
        }
        catch (JsonRpcException)
        {
            // How a client ends is its own matter.
        }
        _clients.Remove(client);
    }

    private protected override IEnumerable<Task> CloseClients() => _clients.Keys.ToArray().Select(static client => client.CloseAsync().AsTask());

    private int GetMaxAttachments(string contract, int version)
    {
        foreach (JsonRpcContractInfo info in Service.Provides)
        {
            if (info.Name == contract && info.Version == version) return ServicePlatform.GetMaxAttachments(info);
        }
        return 0;
    }

    private void OnBlocked(TimeSpan time, string? method) =>
        Platform.Report(Id, LogLevel.Warn, $"{method ?? "Something"} blocked the service for {time.TotalMilliseconds:0} ms. Nothing else ran meanwhile. Give long work to Task.Run.");
}
