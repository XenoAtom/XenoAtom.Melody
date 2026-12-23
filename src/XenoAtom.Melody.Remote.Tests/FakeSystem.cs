// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>System with two services, <c>test.good</c> and <c>test.bad</c>, which does not start.</summary>
internal sealed class FakeServices(FakeLog log) : IServices
{
    internal static readonly DateTimeOffset Since = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    internal List<string> Calls { get; } = [];

    internal Action? OnPowerOff { get; init; }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult<ServiceStatus[]>(
        [new("test.bad", "1.0.0", ServiceState.Failed, Since, null, 5), new("test.good", "1.2.3", ServiceState.Ready, Since, 42, 0)]);

    public async Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken)
    {
        ServiceStatus status = (await ListAsync(cancellationToken)).FirstOrDefault(status => status.Id == service) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The image has no service '{service}'.");
        return new ServiceExplanation(status, "demand", "test.client", ["the network"], 2, status.State == ServiceState.Failed ? "It has ended with the signal 6." : null, null);
    }

    public async IAsyncEnumerable<ServiceStatus[]> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (int i = 0; ; i++)
        {
            yield return [new ServiceStatus("test.good", "1.2.3", ServiceState.Ready, Since, i, 0)];
            await Task.Delay(1, cancellationToken);
        }
    }

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => Task.FromResult(new BootTrace("normal", [new("test.good", "boot", "normal", 100_000, 150_000, 400_000)]));

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => Task.FromResult<ContractInfo[]>([new("melody.services", "1.0", "melody.system", ["control", "power"])]);

    public async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        await ExplainAsync(service, cancellationToken);
        Calls.Add($"start {service}");
        log.Add(service, $"{service} starts");
        log.Add("melody.system", $"The service {service} was started.");
        log.Add("test.other", "Something else.");
        if (service == "test.bad") throw new JsonRpcException(ServicesErrorCodes.StartFailed, "The service test.bad has ended before it was ready.");
    }

    public Task StopAsync(string service, CancellationToken cancellationToken) => Record($"stop {service}");

    public Task RestartAsync(string service, CancellationToken cancellationToken) => Record($"restart {service}");

    public Task PowerOffAsync(CancellationToken cancellationToken)
    {
        OnPowerOff?.Invoke();
        return Record("power off");
    }

    public Task RebootAsync(CancellationToken cancellationToken) => Record("reboot");

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }
}

/// <summary>A log in memory.</summary>
internal sealed class FakeLog : ILog
{
    private readonly List<LogEntry> _entries = [];

    /// <summary>Gets after how many messages the next stream breaks, or 0.</summary>
    internal int BreaksAfter { get; set; }

    internal void Add(string component, string text, LogLevel level = LogLevel.Info)
    {
        lock (_entries) _entries.Add(new LogEntry(_entries.Count + 1, FakeServices.Since.AddSeconds(_entries.Count), TimeSpan.FromSeconds(_entries.Count), level, component, 42, "Test", 0, text, null));
    }

    public IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken) => new[] { new LogBoot(0, FakeServices.Since, null, "7.0.1") }.ToAsyncEnumerable();

    public IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken) => Get(query).ToAsyncEnumerable();

    public async IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (int breaksAfter, BreaksAfter) = (BreaksAfter, 0);
        long last = 0;
        for (int i = 1; ; await Task.Delay(10, cancellationToken))
        {
            foreach (LogEntry entry in Get(last == 0 ? query : query with { Count = 1000 }).Where(entry => entry.Id > last))
            {
                yield return entry;
                last = entry.Id;
                if (i++ == breaksAfter) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The log has started again.");
            }
        }
    }

    public Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken) => throw new NotSupportedException();

    private LogEntry[] Get(LogQuery query)
    {
        lock (_entries) return [.. _entries.Where(entry => entry.Level >= query.Level && (query.Component is null || entry.Component == query.Component)).TakeLast(query.Count)];
    }
}
