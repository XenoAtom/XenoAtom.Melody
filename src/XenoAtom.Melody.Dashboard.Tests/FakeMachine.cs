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

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StopAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RestartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task PowerOffAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RebootAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>A network that has one state after the other.</summary>
internal sealed class FakeNetwork : INetwork
{
    private readonly Channel<NetworkState> _states = Channel.CreateUnbounded<NetworkState>();

    /// <summary>Creates a network whose cards have these addresses.</summary>
    internal FakeNetwork(params NetworkCard[] cards) => Send(cards);

    internal void Send(params NetworkCard[] cards) => _states.Writer.TryWrite(new NetworkState(IsOnline: cards.Length > 0, cards, [], []));

    /// <summary>Creates a card.</summary>
    internal static NetworkCard Card(string? gateway, params string[] addresses) => new("eth0", "52:54:00:12:34:56", HasCable: true, addresses, gateway, "dhcp", null);

    public async IAsyncEnumerable<NetworkState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (NetworkState state in _states.Reader.ReadAllAsync(cancellationToken)) yield return state;
    }

    public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>A clock that tells when it was set.</summary>
internal sealed class FakeTime : ITime
{
    private readonly Channel<ClockState> _states = Channel.CreateUnbounded<ClockState>();

    internal void SendSet(DateTimeOffset now) => _states.Writer.TryWrite(new ClockState(now, IsSynchronized: true, "10.0.2.2", 0, now));

    public async IAsyncEnumerable<ClockState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (ClockState state in _states.Reader.ReadAllAsync(cancellationToken)) yield return state;
    }

    public Task<ClockState> GetStateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task SetTimeAsync(DateTimeOffset time, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>System, which tells the name and the time zone of the machine.</summary>
internal sealed class FakeSystem : IMachine
{
    private readonly Channel<MachineState> _states = Channel.CreateUnbounded<MachineState>();

    internal FakeSystem() => Send("UTC");

    internal void Send(string timeZone) => _states.Writer.TryWrite(new MachineState("lab-pc", timeZone));

    public async IAsyncEnumerable<MachineState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (MachineState state in _states.Reader.ReadAllAsync(cancellationToken)) yield return state;
    }
}

/// <summary>The door for the PCs, which come and go as the test says.</summary>
internal sealed class FakeDevlink : IDevlink
{
    private readonly Channel<DevlinkSession[]> _sessions = Channel.CreateUnbounded<DevlinkSession[]>();

    internal void Send(params string[] pcs) => _sessions.Writer.TryWrite([.. pcs.Select(static pc => new DevlinkSession(pc, "192.168.1.2", Samples.Time))]);

    public async IAsyncEnumerable<DevlinkSession[]> WatchSessionsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (DevlinkSession[] sessions in _sessions.Reader.ReadAllAsync(cancellationToken)) yield return sessions;
    }

    public Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<string[]> GetMissingFilesAsync(string[] hashes, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<OwnedFd> OpenFileAsync(string sha256, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<DeviceClaim> ClaimAsync(string owner, int minutes, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ReleaseAsync(string owner, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<PairedPc[]> ListPcsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddPcAsync(string name, string key, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RemovePcAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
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
