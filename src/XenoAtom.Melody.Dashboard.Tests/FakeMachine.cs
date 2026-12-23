// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LogEntry = XenoAtom.Melody.Contracts.LogEntry;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.Dashboard.Tests;

/// <summary>The services of a machine that does what the test says.</summary>
internal sealed class FakeServices : IServices
{
    private readonly Channel<ServiceStatus[]> _states = Channel.CreateUnbounded<ServiceStatus[]>();

    /// <summary>Gets a task that ends with the first call of <see cref="StartAsync"/>, with the service.</summary>
    internal TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets what ends <see cref="StartAsync"/>.</summary>
    internal TaskCompletionSource StartResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal int StartCount { get; private set; }

    internal void Send(params ServiceStatus[] services) => _states.Writer.TryWrite(services);

    public async IAsyncEnumerable<ServiceStatus[]> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (ServiceStatus[] services in _states.Reader.ReadAllAsync(cancellationToken)) yield return services;
    }

    public Task StartAsync(string service, CancellationToken cancellationToken)
    {
        StartCount++;
        Started.TrySetResult(service);
        return StartResult.Task;
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StopAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RestartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task PowerOffAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RebootAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>A log with the messages of the test.</summary>
internal sealed class FakeLog : ILog
{
    private Channel<LogEntry> _messages = Channel.CreateUnbounded<LogEntry>();

    internal void Send(LogEntry message) => _messages.Writer.TryWrite(message);

    /// <summary>Ends the stream as a log that has removed messages does. The next one begins with what is sent afterwards.</summary>
    internal void Fail(string reason)
    {
        Channel<LogEntry> failed = _messages;
        _messages = Channel.CreateUnbounded<LogEntry>();
        failed.Writer.Complete(new JsonRpcException(JsonRpcErrorCodes.Exhausted, reason));
    }

    public async IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (LogEntry message in _messages.Reader.ReadAllAsync(cancellationToken)) yield return message;
    }

    public IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken) => throw new NotSupportedException();
}
