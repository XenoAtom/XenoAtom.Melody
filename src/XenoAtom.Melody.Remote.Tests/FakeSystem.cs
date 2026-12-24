// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>System with two services, <c>test.good</c> and <c>test.bad</c>, which does not start.</summary>
internal sealed class FakeServices(FakeLog log) : IServices
{
    internal const string UpdateContract = "melody.update";

    internal static readonly DateTimeOffset Since = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    private string? _text;

    internal List<string> Calls { get; } = [];

    /// <summary>Gets the contracts besides the one of System.</summary>
    internal ContractInfo[] Contracts { get; init; } = [];

    /// <summary>Gets or sets the state of <c>test.sample</c>, which exists only while it is deployed, and why it has failed.</summary>
    internal (ServiceState State, string? Failure)? Sample { get; set; }

    /// <summary>Gets the settings of other groups. A change writes the path in small letters, as System does with a hardware address.</summary>
    internal Dictionary<string, List<ServiceSetting>> Groups { get; } = [];

    internal Action? OnPowerOff { get; init; }

    /// <summary>Gets or sets what ends the connection while System stops, before its answer has left. Without it, System answers first.</summary>
    internal Func<Task>? LosesAnswer { get; set; }

    internal Action? OnStart { get; init; }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult<ServiceStatus[]>(
        [new("test.bad", "1.0.0", ServiceState.Failed, Since, null, 5), new("test.good", "1.2.3", ServiceState.Ready, Since, 42, 0)]);

    public async Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken)
    {
        if (service == "test.sample" && Sample is { } sample) return new ServiceExplanation(new(service, "1.0.0", sample.State, Since, null, 0), "hand", "test.client", [], 0, sample.Failure, null);
        ServiceStatus status = (await ListAsync(cancellationToken)).FirstOrDefault(status => status.Id == service) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The image has no service '{service}'.");
        return new ServiceExplanation(status, "demand", "test.client", ["the network"], 2, status.State == ServiceState.Failed ? "It has ended with the signal 6." : null, null);
    }

    public async IAsyncEnumerable<ServiceStatus[]> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (int i = 0; ; i++)
        {
            ServiceStatus good = new("test.good", "1.2.3", ServiceState.Ready, Since, i, 0);
            yield return Sample is { } sample ? [good, new ServiceStatus("test.sample", "1.0.0", sample.State, Since, null, 0)] : [good];
            await Task.Delay(1, cancellationToken);
        }
    }

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => Task.FromResult(new BootTrace("normal", [new("test.good", "boot", "normal", 100_000, 150_000, 400_000)]));

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => Task.FromResult<ContractInfo[]>([new("melody.services", "1.0", "melody.system", ["change-settings", "control", "power", "read-settings"]), .. Contracts]);

    public async Task StartAsync(string service, CancellationToken cancellationToken)
    {
        await ExplainAsync(service, cancellationToken);
        Calls.Add($"start {service}");
        OnStart?.Invoke();
        log.Add(service, $"{service} starts");
        log.Add("melody.system", $"The service {service} was started.");
        log.Add("test.other", "Something else.");
        if (service == "test.bad") throw new JsonRpcException(ServicesErrorCodes.StartFailed, "The service test.bad has ended before it was ready.");
    }

    public Task StopAsync(string service, CancellationToken cancellationToken) => Record($"stop {service}");

    public Task RestartAsync(string service, CancellationToken cancellationToken) => EndConnectionAsync($"restart {service}", cancellationToken);

    /// <summary>Only <c>test.good</c> has settings: <c>text</c>, and <c>fixed</c> with a value of the kernel command line.</summary>
    public async Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken)
    {
        if (Groups.TryGetValue(service, out List<ServiceSetting>? group)) return [.. group];
        await ExplainAsync(service, cancellationToken);
        return service != "test.good" ? [] : [new("text", _text ?? "hello", _text is null ? "default" : "machine", "What it says."), new("fixed", "1", "command-line", "It never changes.")];
    }

    public async Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken)
    {
        if (Groups.TryGetValue(service, out List<ServiceSetting>? group))
        {
            if (name.StartsWith("cards/", StringComparison.Ordinal)) name = name.Replace('-', ':');
            group.RemoveAll(setting => $"{setting.Name}/".StartsWith($"{name}/", StringComparison.OrdinalIgnoreCase));
            if (value is not null) group.Add(new ServiceSetting(name.ToLowerInvariant(), value, "machine", "What it is."));
            return;
        }
        if ((await ListSettingsAsync(service, cancellationToken)).All(setting => setting.Name != name)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"{service} has no setting '{name}'.");
        if (name == "text") _text = value;
        await Record($"set {service} {name}={value ?? "nothing"}");
        log.Add(service, $"It starts with '{value}'.");
        if (value == "bad") throw new JsonRpcException(ServicesErrorCodes.StartFailed, "The service test.good does not like the text.");
    }

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task PowerOffAsync(CancellationToken cancellationToken)
    {
        OnPowerOff?.Invoke();
        return EndConnectionAsync("power off", cancellationToken);
    }

    public Task RebootAsync(CancellationToken cancellationToken)
    {
        log.Restart(keepsMessages: false);
        return EndConnectionAsync("reboot", cancellationToken);
    }

    private async Task EndConnectionAsync(string call, CancellationToken cancellationToken)
    {
        await Record(call);
        if (LosesAnswer is null) return;
        _ = Task.Run(LosesAnswer, CancellationToken.None);
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }
}

/// <summary>The devices of a small PC: a bridge, a network card that works, one without a driver, and a keyboard at USB.</summary>
internal sealed class FakeDevices : IDevices
{
    private const string Usb = "/devices/pci0000:00/0000:00:14.0/usb1";

    public async IAsyncEnumerable<DeviceEntry> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return new("/devices/pci0000:00/0000:00:00.0", "pci", "Host Bridge", "pci:8086:4660", null, null);
        yield return new($"{Usb}", "usb", "xHCI Host Controller", "usb:1d6b:0002", "usb", null);
        yield return new($"{Usb}/1-1", "usb", "A keyboard\u001b[2J", "usb:046d:c52b", "usb", null);
        yield return new($"{Usb}/1-1/1-1:1.0", "usb", null, null, "usbhid", null);
        yield return new($"{Usb}/1-1/1-1:1.1", "usb", null, null, null, null) { Problem = "no driver in this image" };
        yield return new("/devices/pci0000:00/0000:00:1f.6", "pci", "Ethernet Controller I225-V", "pci:8086:15f3", "igc", null);
        yield return new("/devices/pci0000:00/0000:00:1f.6/net/eth0", "net", null, "pci:8086:15f3", "igc", null);
        yield return new("/devices/pci0000:00/0000:02:00.0", "pci", "Wi-Fi 6 AX201", "pci:8086:7a70", null, null) { Problem = "no driver in this image" };
    }

    public IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Two crashes. The machine forgets the one of the kernel as soon as somebody reads it.</summary>
internal sealed class FakeCrashes : ICrash
{
    internal static readonly CrashInfo Bad = new("2026-12-23-2", FakeServices.Since, Guid.Empty, "test.bad", 42, "SIGABRT", "System.InvalidOperationException", "Test.Bad.StartAsync()"), Kernel = new("2026-12-22-1", FakeServices.Since.AddDays(-1), Guid.Empty, "kernel", 0, "panic", null, null);

    public Task<CrashInfo[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult<CrashInfo[]>([Bad, Kernel]);

    public async IAsyncEnumerable<string> ReadReportAsync(string id, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (id != Bad.Id) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "There is no such crash report.");
        yield return "test.bad has crashed:\n  at Test.Ba";
        await Task.Yield();
        yield return "d.StartAsync()\u001b[2J\n";
    }

    public IAsyncEnumerable<CrashInfo[]> WatchAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddFileAsync(CrashFile kind, string component, int processId, OwnedFd file, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddExitAsync(string component, int processId, int signal, DateTimeOffset time, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task BootConfirmedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>A log in memory. As the real one, it gives the stored messages in the order of their time, and their ids in the order in which it has stored them.</summary>
internal sealed class FakeLog : ILog
{
    private readonly Lock _gate = new();
    private readonly List<(LogBoot Boot, List<LogEntry> Entries)> _boots = [(new LogBoot(0, FakeServices.Since, null, "7.0.1"), [])]; // The current one last.
    private long _lastId;

    /// <summary>Gets after how many messages the next stream breaks, or 0.</summary>
    internal int BreaksAfter { get; set; }

    /// <summary>Stores a message.</summary>
    /// <param name="second">When it was written, or <see langword="null"/> for after all others.</param>
    internal void Add(string component, string text, LogLevel level = LogLevel.Info, int? second = null)
    {
        lock (_gate)
        {
            List<LogEntry> entries = _boots[^1].Entries;
            int time = second ?? entries.Count;
            entries.Add(new LogEntry(++_lastId, _boots[^1].Boot.Started.AddSeconds(time), TimeSpan.FromSeconds(time), level, component, 42, "Test", 0, text, null));
        }
    }

    /// <summary>Starts the machine again: all streams break.</summary>
    /// <param name="keepsMessages">Whether the log is on a disk. In memory it forgets everything, and its ids begin again.</param>
    internal void Restart(bool keepsMessages)
    {
        lock (_gate)
        {
            var boot = new LogBoot(0, _boots[^1].Boot.Started.AddHours(1), null, "7.0.1");
            if (!keepsMessages)
            {
                _boots.Clear();
                _lastId = 0;
            }
            _boots.Add((boot, []));
        }
    }

    public IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken)
    {
        lock (_gate) return _boots.AsEnumerable().Reverse().Select(static (boot, index) => boot.Boot with { Boot = -index }).ToArray().ToAsyncEnumerable();
    }

    public IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken) => Get(query).ToAsyncEnumerable();

    public async IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        (int breaksAfter, BreaksAfter) = (BreaksAfter, 0);
        LogBoot boot;
        long stored;
        lock (_gate) (boot, stored) = (_boots[^1].Boot, _lastId);
        LogEntry[] entries = Get(query);
        for (int i = 1; ; await Task.Delay(10, cancellationToken))
        {
            foreach (LogEntry entry in entries)
            {
                yield return entry;
                if (i++ == breaksAfter) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The log has started again.");
            }
            lock (_gate)
            {
                if (_boots[^1].Boot != boot) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The machine has started again.");
                entries = [.. _boots[^1].Entries.Where(entry => entry.Id > stored && IsMatch(entry, query))];
                stored = _lastId;
            }
        }
    }

    public Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken) => throw new NotSupportedException();

    private static bool IsMatch(LogEntry entry, LogQuery query) => entry.Level >= query.Level && (query.Component is null || entry.Component == query.Component);

    private LogEntry[] Get(LogQuery query)
    {
        lock (_gate)
        {
            if (-query.Boot >= _boots.Count) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The log does not know the boot {query.Boot}.");
            return [.. _boots[^(1 - query.Boot)].Entries.Where(entry => IsMatch(entry, query)).OrderBy(static entry => entry.Time).TakeLast(query.Count)];
        }
    }
}
