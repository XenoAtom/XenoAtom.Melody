// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services;

/// <summary>
/// What the process of a service and the one of an app have in common: the connection to System, and what the process got at its start.
/// </summary>
/// <remarks>Everything runs on the loop, except what is marked.</remarks>
internal abstract class ProcessHost : IMelodyProcess
{
    private readonly JsonRpcConnection _control;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Exception?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MelodyClient? _client;

    // Any thread can use these, under the lock.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OwnedFd> _descriptors = [];

    /// <summary>Creates the host. It does nothing before <see cref="Start"/>.</summary>
    /// <param name="loop">The loop of the process. The caller ends it after <see cref="Ended"/>.</param>
    /// <param name="control">The connection to System.</param>
    /// <param name="platform">The machine, or a test.</param>
    private protected ProcessHost(ServiceLoop loop, IJsonRpcTransport control, ServicePlatform platform)
    {
        Loop = loop;
        Platform = platform;
        Time = platform.GetTime(loop);
        Stopping = _stopping.Token;
        loop.OnFailure = exception => Fail("An exception that nobody has caught ends the process.", exception);
        _control = new JsonRpcConnection(control, new JsonRpcOptions { Context = loop, IsTracingEnabled = false, OnFailure = OnCallFailed });
        _control.Serve<IMelodyProcess>(this);
        System = _control.GetClient<IMelodySystem>();
    }

    /// <summary>Gets the id of the service or of the app.</summary>
    internal abstract string Id { get; }

    internal ServiceLoop Loop { get; }

    internal ServicePlatform Platform { get; }

    internal TimeProvider Time { get; }

    internal IMelodySystem System { get; }

    internal CancellationToken Stopping { get; }

    /// <summary>Gets the access to other services. It exists since the start.</summary>
    internal MelodyClient Client => _client ?? throw new InvalidOperationException("The process has not started.");

    /// <summary>Gets a task that ends when all connections are closed. Its result is <see langword="null"/> after a stop, or why the process has failed.</summary>
    internal Task<Exception?> Ended => _ended.Task;

    /// <summary>Gets whether System wanted a development image.</summary>
    private protected bool IsDevelopment { get; private set; }

    /// <summary>Gets whether <see cref="EndAsync"/> was called.</summary>
    private protected bool IsEnding { get; private set; }

    /// <summary>Gets whether the end of the connection to System is no failure, because the process has already stopped. System can be faster than this side.</summary>
    private protected abstract bool HasStopped { get; }

    /// <summary>Begins to listen to System. From any thread.</summary>
    internal void Start()
    {
        _control.Closed.UnsafeRegister(static state =>
        {
            var host = (ProcessHost)state!;
            host.Loop.Post(static state => ((ProcessHost)state!).OnControlClosed(), host);
        }, this);
        _control.Start();
    }

    public abstract Task StartAsync(StartInfo info, CancellationToken cancellationToken);

    public abstract Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken);

    public abstract Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken);

    public abstract Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken);

    public virtual Task KeepSettingsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public abstract Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken);

    public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse(level, ignoreCase: true, out LogLevel value) || !Enum.IsDefined(value)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{level}' is not a level of the log.");
        Platform.SetLogLevel(logger, value);
        return Task.CompletedTask;
    }

    public abstract Task StopAsync(CancellationToken cancellationToken);

    /// <summary>For <see cref="MelodyClient"/>: tells why it cannot open a contract.</summary>
    internal abstract string DescribeMissing(Type type, JsonRpcContractInfo contract);

    /// <summary>For <see cref="MelodyClient"/>: the program does not need it anymore. From any thread.</summary>
    internal abstract ValueTask DisposeClientAsync();

    /// <summary>For <see cref="MelodyClient"/>, from any thread.</summary>
    internal Task OpenAsync(JsonRpcContractInfo contract, OwnedFd other) => System.OpenAsync(contract.Name, contract.Version, other, CancellationToken.None);

    /// <summary>For <see cref="MelodyClient"/>, from any thread.</summary>
    internal JsonRpcOptions CreateClientOptions() => new() { IsTracingEnabled = IsDevelopment, TimeProvider = Time, OnFailure = OnCallFailed, OpenObject = end => Platform.OpenObject(Loop, end) };

    /// <summary>From any thread.</summary>
    internal OwnedFd? TakeDescriptor(string name)
    {
        lock (_gate) return _descriptors.Remove(name, out OwnedFd? descriptor) ? descriptor : null;
    }

    /// <summary>Takes what System gives to the process.</summary>
    private protected void Take(StartInfo info)
    {
        lock (_gate)
        {
            foreach (NamedDescriptor descriptor in info.Descriptors)
            {
                if (_descriptors.Remove(descriptor.Name, out OwnedFd? previous)) previous.Dispose();
                _descriptors.Add(descriptor.Name, descriptor.Descriptor);
            }
        }
        IsDevelopment = info.IsDevelopment;
        _client = new MelodyClient(this, info);
    }

    /// <summary>Refuses a second start.</summary>
    private protected static JsonRpcException RefuseStart(StartInfo info)
    {
        foreach (NamedDescriptor descriptor in info.Descriptors) descriptor.Descriptor.Dispose();
        return new JsonRpcException(JsonRpcErrorCodes.WrongState, "A process starts only once.");
    }

    /// <summary>Closes the connections of the clients at once.</summary>
    private protected virtual IEnumerable<Task> CloseClients() => [];

    /// <summary>Waits until the answer of a method that has just ended is on its way. The connection writes it on the loop, at the latest with the next callback.</summary>
    private protected static async Task WaitForAnswerAsync()
    {
        await Task.Yield();
        await Task.Yield();
    }

    /// <summary>Ends the process because of an exception. From any thread.</summary>
    private protected void Fail(string message, Exception exception)
    {
        Platform.Report(Id, LogLevel.Fatal, message, exception);
        Loop.Post(_ => _ = EndAsync(exception, new JsonRpcException(ServiceErrorCodes.Failed, exception.Message)), null);
    }

    /// <summary>Closes everything at once. The first reason counts.</summary>
    private protected async Task EndAsync(Exception? failure, JsonRpcException? reason)
    {
        if (IsEnding) return;
        IsEnding = true;
        CancelStopping();

        // All at the same time: a side that does not read holds its connection for up to one second.
        List<Task> closed = [_control.CloseAsync(reason).AsTask(), .. CloseClients()];
        if (_client is not null) closed.Add(_client.CloseAsync());
        await Task.WhenAll(closed);

        lock (_gate)
        {
            foreach (OwnedFd descriptor in _descriptors.Values) descriptor.Dispose();
            _descriptors.Clear();
        }
        _ended.TrySetResult(failure);
    }

    private protected virtual void CancelStopping()
    {
        try
        {
            _stopping.Cancel();
        }
        catch (AggregateException exception)
        {
            Platform.Report(Id, LogLevel.Error, "Code that waits for the stop failed.", exception);
        }
    }

    private protected void OnCallFailed(JsonRpcFailure failure) =>
        Platform.Report(Id, LogLevel.Error, $"{failure.Method?.Name ?? "A connection"} failed with an unexpected exception, reference {failure.Reference}.", failure.Exception);

    private void OnControlClosed() => _ = EndAsync(HasStopped ? null : new InvalidOperationException("The connection to System has ended."), null);
}
