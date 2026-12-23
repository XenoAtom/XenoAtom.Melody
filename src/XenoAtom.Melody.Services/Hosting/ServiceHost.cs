// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The life of one service, from the start that System asks for to its end. <see cref="MelodyHost"/> and the tests use the same class.
/// </summary>
/// <remarks>Everything runs on the loop, except what is marked.</remarks>
internal sealed class ServiceHost : IMelodyProcess
{
    /// <summary>How long a stop waits for calls and for work in the background after their tokens are cancelled.</summary>
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(2);

    private readonly JsonRpcConnection _control;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Exception?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<JsonRpcConnection, Task> _clients = [];
    private MelodyClient? _client;
    private object? _instance;
    private Task? _started;
    private Task? _stopped;
    private bool _isDevelopment;
    private bool _isReady;
    private bool _isEnding;

    // Any thread can use these, under the lock.
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _background = [];
    private readonly Dictionary<string, OwnedFd> _descriptors = [];

    /// <summary>Creates the host. It does nothing before <see cref="Start"/>.</summary>
    /// <param name="service">The generated code of the service.</param>
    /// <param name="loop">The loop for the service. The caller ends it after <see cref="Ended"/>.</param>
    /// <param name="control">The connection to System.</param>
    /// <param name="platform">The machine, or a test.</param>
    internal ServiceHost(MelodyServiceInfo service, ServiceLoop loop, IJsonRpcTransport control, ServicePlatform platform)
    {
        Service = service;
        Loop = loop;
        Platform = platform;
        Time = platform.GetTime(loop);
        Stopping = _stopping.Token;
        loop.OnFailure = exception => Fail("An exception that nobody has caught ends the service.", exception);
        _control = new JsonRpcConnection(control, new JsonRpcOptions { Context = loop, IsTracingEnabled = false, OnFailure = OnCallFailed });
        _control.Serve<IMelodyProcess>(this);
        System = _control.GetClient<IMelodySystem>();
    }

    internal MelodyServiceInfo Service { get; }

    internal ServiceLoop Loop { get; }

    internal ServicePlatform Platform { get; }

    internal TimeProvider Time { get; }

    internal IMelodySystem System { get; }

    internal CancellationToken Stopping { get; }

    /// <summary>Gets the access to other services. It exists since the start.</summary>
    internal MelodyClient Client => _client ?? throw new InvalidOperationException("The service has not started.");

    /// <summary>Gets a task that ends when all connections are closed. Its result is <see langword="null"/> after a stop, or why the service has failed.</summary>
    internal Task<Exception?> Ended => _ended.Task;

    /// <summary>Begins to listen to System. From any thread.</summary>
    internal void Start()
    {
        _control.Closed.UnsafeRegister(static state =>
        {
            var host = (ServiceHost)state!;
            host.Loop.Post(static state => ((ServiceHost)state!).OnControlClosed(), host);
        }, this);
        _control.Start();
    }

    public Task StartAsync(StartInfo info, CancellationToken cancellationToken)
    {
        if (_started is not null || _isEnding || _stopped is not null)
        {
            foreach (NamedDescriptor descriptor in info.Descriptors) descriptor.Descriptor.Dispose();
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "A process starts its service only once.");
        }

        _started = StartServiceAsync(info, cancellationToken);
        _ = EndAfterFailedStartAsync(_started);
        return _started;
    }

    public async Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken)
    {
        IJsonRpcTransport transport = Platform.CreateTransport(Loop, connection, GetMaxAttachments(contract, version));
        var client = new JsonRpcConnection(transport, new JsonRpcOptions
        {
            Context = Loop,
            State = caller,
            Authorize = static authorization => ((ServiceCaller)authorization.Connection.State!).HasPermission(authorization.Permission),
            IsTracingEnabled = _isDevelopment,

            // One client can have 128 connections and read none of them. The answers that wait must fit into the memory of the service.
            MaxQueuedBytes = 256 * 1024,
            TimeProvider = Time,
            OnFailure = OnCallFailed,
        });

        if (!_isReady || _stopped is not null || _isEnding)
        {
            // Without a reason, the calls of the client go to the next process.
            await client.CloseAsync();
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
                if (_stopped is null && !_isEnding) client.Start();
            }, null);
        }
    }

    public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> IsDebuggerAttachedAsync(CancellationToken cancellationToken) => Task.FromResult(Platform.IsDebuggerAttached);

    public Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse(level, ignoreCase: true, out LogLevel value) || !Enum.IsDefined(value)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{level}' is not a level of the log.");
        Platform.SetLogLevel(logger, value);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopped is null)
        {
            _stopped = StopServiceAsync(cancellationToken);
            _ = EndAfterStopAsync(_stopped);
        }
        return _stopped;
    }

    /// <summary>For <see cref="MelodyClient"/>, from any thread.</summary>
    internal Task OpenAsync(JsonRpcContractInfo contract, OwnedFd other) => System.OpenAsync(contract.Name, contract.Version, other, CancellationToken.None);

    /// <summary>For <see cref="MelodyClient"/>, from any thread.</summary>
    internal JsonRpcOptions CreateClientOptions() => new() { IsTracingEnabled = _isDevelopment, TimeProvider = Time, OnFailure = OnCallFailed };

    /// <summary>From any thread.</summary>
    internal OwnedFd? TakeDescriptor(string name)
    {
        lock (_gate) return _descriptors.Remove(name, out OwnedFd? descriptor) ? descriptor : null;
    }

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
            if (Stopping.IsCancellationRequested) Platform.Report(Service.Id, LogLevel.Warn, "Work in the background failed while the service stopped.", exception);
            else Fail("Work in the background failed.", exception);
        }
    }

    private async Task StartServiceAsync(StartInfo info, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            foreach (NamedDescriptor descriptor in info.Descriptors)
            {
                if (_descriptors.Remove(descriptor.Name, out OwnedFd? previous)) previous.Dispose();
                _descriptors.Add(descriptor.Name, descriptor.Descriptor);
            }
        }

        try
        {
            if (info.Id != Service.Id) throw new InvalidOperationException($"This program is the service '{Service.Id}', and not '{info.Id}'.");
            _isDevelopment = info.IsDevelopment;
            if (_isDevelopment) LoopMethods.Follow();
            if (info.WaitForDebugger) await DebuggerWait.RunAsync(Service.Id, Platform, Time, Stopping);
            _client = new MelodyClient(this, info.Contracts);
            _instance = Platform.CreateService(Service, new ServiceContext(this, info));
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
            Platform.Report(Service.Id, LogLevel.Fatal, "The service cannot start.", exception);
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
            Platform.Report(Service.Id, LogLevel.Error, "The service failed while it stopped.", exception);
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
            Platform.Report(Service.Id, LogLevel.Warn, $"Something still runs {s_stopTimeout.TotalSeconds:0} seconds after its {nameof(CancellationToken)} was cancelled. The service stops without waiting for it.");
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

    /// <summary>Waits until the answer of a method that has just ended is on its way. The connection writes it on the loop, at the latest with the next callback.</summary>
    private static async Task WaitForAnswerAsync()
    {
        await Task.Yield();
        await Task.Yield();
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

    private void OnControlClosed()
    {
        // After a stop, System can be faster than this side.
        bool isExpected = _stopped is { IsCompletedSuccessfully: true };
        _ = EndAsync(isExpected ? null : new InvalidOperationException("The connection to System has ended."), null);
    }

    /// <summary>Ends the service because of an exception. From any thread.</summary>
    private void Fail(string message, Exception exception)
    {
        Platform.Report(Service.Id, LogLevel.Fatal, message, exception);
        Loop.Post(_ => _ = EndAsync(exception, new JsonRpcException(ServiceErrorCodes.Failed, exception.Message)), null);
    }

    /// <summary>Closes everything at once. The first reason counts.</summary>
    private async Task EndAsync(Exception? failure, JsonRpcException? reason)
    {
        if (_isEnding) return;
        _isEnding = true;
        CancelStopping();

        // All at the same time: a side that does not read holds its connection for up to one second.
        List<Task> closed = [_control.CloseAsync(reason).AsTask()];
        foreach (JsonRpcConnection client in _clients.Keys.ToArray()) closed.Add(client.CloseAsync().AsTask());
        if (_client is not null) closed.Add(_client.CloseAsync());
        await Task.WhenAll(closed);

        lock (_gate)
        {
            foreach (OwnedFd descriptor in _descriptors.Values) descriptor.Dispose();
            _descriptors.Clear();
        }
        _ended.TrySetResult(failure);
    }

    private void CancelStopping()
    {
        try
        {
            _stopping.Cancel();
        }
        catch (AggregateException exception)
        {
            Platform.Report(Service.Id, LogLevel.Error, "Code that waits for the stop of the service failed.", exception);
        }
    }

    private int GetMaxAttachments(string contract, int version)
    {
        foreach (JsonRpcContractInfo info in Service.Provides)
        {
            if (info.Name == contract && info.Version == version) return ServicePlatform.GetMaxAttachments(info);
        }
        return 0;
    }

    private void OnCallFailed(JsonRpcFailure failure) =>
        Platform.Report(Service.Id, LogLevel.Error, $"{failure.Method?.Name ?? "A connection"} failed with an unexpected exception, reference {failure.Reference}.", failure.Exception);

    private void OnBlocked(TimeSpan time, string? method) =>
        Platform.Report(Service.Id, LogLevel.Warn, $"{method ?? "Something"} blocked the service for {time.TotalMilliseconds:0} ms. Nothing else ran meanwhile. Give long work to Task.Run.");
}
