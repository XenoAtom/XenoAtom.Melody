// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>A manager with processes and a clock of the test. It also plays the broker: it notes which clients wait, and checks that none of them is forgotten.</summary>
internal sealed class ManagerHarness : IAsyncDisposable
{
    /// <summary>Only for a test that fails. No test waits for the real time.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, int> _connections = [];

    internal ManagerHarness(params ServiceEntry[] services) : this(new BootPlan
    {
        DefaultTarget = "test",
        Targets = new() { ["test"] = new PlannedTarget { Services = [.. services.Select(static service => service.Id)] } },
        Services = services,
    }, new FixedRandom(0.5))
    {
    }

    internal ManagerHarness(BootPlan plan, Random random, ServicePolicy? policy = null)
    {
        Launcher = new FakeLauncher(() => Manager!.Loop, Time);
        Manager = new ServiceManager(plan, policy ?? new ServicePolicy { Rules = [] }, Launcher, Time, random);
        Manager.Ready += (service, process) =>
        {
            Launcher.Check(process == Launcher.Last(service) && Launcher.Last(service).DisposeCount == 0, $"{service} is ready with a process that is gone.");
            _connections.Remove(service);
            Events.Add($"ready {service}");
        };
        Manager.Down += (service, reason) =>
        {
            Launcher.Check(!string.IsNullOrEmpty(reason), $"{service} is down without a reason.");
            _connections.Remove(service);
            Events.Add($"down {service}: {reason}");
        };
        Manager.Changed += () => ChangeCount++;
    }

    internal ManualTime Time { get; } = new();

    internal FakeLauncher Launcher { get; }

    internal ServiceManager Manager { get; }

    internal List<string> Events { get; } = [];

    internal int ChangeCount { get; private set; }

    /// <summary>Describes a service. It offers a contract with its own id.</summary>
    internal static ServiceEntry Service(string id, string[]? uses = null, string[]? waitFor = null, string[]? sets = null, ServiceStart start = ServiceStart.Demand) => new()
    {
        Path = $"services/{id}",
        Manifest = new ServiceManifest
        {
            Id = id,
            Version = "1.0.0",
            Entry = "Test.dll",
            Start = start,
            Provides = [new ProvidedContract { Contract = id, Version = new(1, 0), Hash = string.Empty }],
            Use = new ServiceRequests { Contracts = [.. (uses ?? []).Select(static used => new ContractRequest { Contract = used, Version = new(1, 0) })] },
            WaitFor = waitFor ?? [],
            Sets = sets ?? [],
        },
    };

    /// <summary>Describes an app. It starts with its target.</summary>
    internal static ServiceEntry App(string id, string[]? uses = null, string[]? waitFor = null)
    {
        ServiceEntry service = Service(id, uses, waitFor, start: ServiceStart.Boot);
        return service with { Manifest = service.Manifest with { Kind = ServiceKind.App, Provides = [] } };
    }

    /// <summary>Uses the manager on its loop, then waits until it has nothing to do before the next timer.</summary>
    internal async Task<T> RunAsync<T>(Func<ServiceManager, T> action)
    {
        T result = default!;
        await Manager.Loop.InvokeAsync(() =>
        {
            result = action(Manager);
            return Task.CompletedTask;
        }).WaitAsync(Timeout);
        await SettleAsync();
        return result;
    }

    internal Task RunAsync(Action<ServiceManager> action) => RunAsync(manager =>
    {
        action(manager);
        return true;
    });

    /// <summary>Plays a client that calls a service.</summary>
    /// <returns>Why it cannot, or <see langword="null"/>. Then it has its connection or waits for it.</returns>
    internal Task<string?> ConnectAsync(string service, string client = "client") => RunAsync(manager => Connect(service, client));

    /// <summary>As <see cref="ConnectAsync"/>, on the loop.</summary>
    internal string? Connect(string service, string client = "client")
    {
        if (Manager.GetReadyProcess(service) is not null) return null;
        int events = Events.Count;
        int launched = Launcher.Processes.Count;
        string? refusal = Manager.Request(service, StartReason.Demand, client);
        Assert.AreEqual(launched, Launcher.Processes.Count, "Nothing starts before the member returns.");
        Assert.AreEqual(events, Events.Count, "The client does not wait yet, so it would miss the event.");
        if (refusal is null) _connections[service] = _connections.GetValueOrDefault(service) + 1;
        return refusal;
    }

    /// <summary>Gets the clients that wait for a service.</summary>
    internal int GetWaiting(string service) => _connections.GetValueOrDefault(service);

    /// <summary>Everything the manager does without a timer comes over its loop. After so many turns nothing of it is left.</summary>
    internal async Task SettleAsync() => await Manager.Loop.InvokeAsync(static async () =>
    {
        for (int i = 0; i < 100; i++) await Task.Yield();
    }).WaitAsync(Timeout);

    internal async Task AdvanceAsync(TimeSpan time)
    {
        await SettleAsync();
        TimeSpan end = Time.SinceBoot + time;
        while (Time.MoveToNext(end)) await SettleAsync();
    }

    internal Task AdvanceAsync(double seconds) => AdvanceAsync(TimeSpan.FromSeconds(seconds));

    internal async Task<ServiceStatus> GetStatusAsync(string service) => (await RunAsync(static manager => manager.List())).Single(status => status.Id == service);

    internal async Task<ServiceState> GetStateAsync(string service) => (await GetStatusAsync(service)).State;

    internal Task<ServiceExplanation> ExplainAsync(string service) => RunAsync(manager => manager.Explain(service, GetWaiting(service)));

    /// <summary>Changes something in the last process of a service, then lets the manager see it.</summary>
    internal async Task ProcessAsync(string service, Action<FakeProcess> action)
    {
        action(Launcher.Last(service));
        await SettleAsync();
    }

    /// <summary>Waits for a call that has to fail.</summary>
    internal static async Task<string> GetFailureAsync(Task task, int code = ServicesErrorCodes.StartFailed)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => task.WaitAsync(Timeout));
        Assert.AreEqual(code, exception.Code);
        return exception.Message;
    }

    /// <summary>Checks that something will still happen to each client that waits. It is the most important promise of the manager.</summary>
    internal async Task VerifyNobodyIsForgottenAsync()
    {
        ServiceStatus[] all = await RunAsync(static manager => manager.List());
        foreach (string service in _connections.Keys) await VerifyComesAsync(service, service);

        async Task VerifyComesAsync(string waiting, string service)
        {
            ServiceState state = all.Single(status => status.Id == service).State;
            Assert.IsFalse(state is ServiceState.Stopped or ServiceState.Failed || (state == ServiceState.Ready && waiting == service), $"A client waits for ever for {waiting}: {service} is {state}.");
            if (state != ServiceState.Waiting) return;
            foreach (string condition in (await ExplainAsync(service)).WaitsFor)
                await VerifyComesAsync(waiting, Manager.Plan.Services.Single(entry => entry.Manifest.Sets.Contains(condition)).Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await VerifyNobodyIsForgottenAsync();
        foreach (FakeProcess process in Launcher.Processes)
        {
            Assert.AreEqual(process.HasEnded ? 1 : 0, process.DisposeCount, $"Process {process.ProcessId} of {process.Id}");
        }
        await Manager.DisposeAsync().AsTask().WaitAsync(Timeout);
        Assert.IsEmpty(_connections);
        Assert.AreEqual(string.Empty, string.Join("\n", Launcher.Problems));
        Assert.IsTrue(Launcher.Processes.All(static process => process.HasEnded || process.IsKillIgnored));
    }
}

/// <summary>Always gives the same number. With 0.5, a delay is not changed.</summary>
internal sealed class FixedRandom(double value) : Random
{
    public override double NextDouble() => value;
}
