// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The real manager and broker, with one service that the test plays: the derived class is its contract. A second service, <c>test.app</c>, does nothing.</summary>
/// <typeparam name="T">The contract. Its name is also the id of the service.</typeparam>
internal abstract class ServiceMachine<T> : IAsyncDisposable where T : class
{
    private readonly string _id = JsonRpcContract<T>.Info.Name;
    private readonly ServiceLoop _service;
    private readonly List<JsonRpcConnection> _connections = [];

    /// <param name="isReal">Whether the sockets are those of the kernel.</param>
    /// <param name="hasService">Whether the image has the service.</param>
    /// <param name="permissions">The permissions of the contract.</param>
    protected ServiceMachine(bool isReal, bool hasService, SortedDictionary<string, PermissionLevel> permissions)
    {
        Sockets = TestSockets.Create(isReal);
        _service = ServiceLoop.Start("service");
        ServiceEntry service = ManagerHarness.Service(_id);
        service = service with { Manifest = service.Manifest with { Provides = [service.Manifest.Provides[0] with { Permissions = permissions }] } };
        ServiceEntry[] services = hasService ? [service, ManagerHarness.Service("test.app")] : [ManagerHarness.Service("test.app")];
        Plan = new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget() }, Services = services };
        Harness = new ManagerHarness(Plan, new FixedRandom(0.5));
        Broker = new ConnectionBroker(Harness.Manager, Sockets, Harness.Time);
        Harness.Launcher.Created = process => process.OnAccept = Accept;
    }

    internal TestSockets Sockets { get; }

    internal ManagerHarness Harness { get; }

    protected BootPlan Plan { get; }

    protected ConnectionBroker Broker { get; }

    internal int OpenConnections
    {
        get
        {
            lock (_connections) return _connections.Count(static connection => !connection.Completion.IsCompleted);
        }
    }

    internal async Task<TResult> RunAsync<TResult>(Func<TResult> action) => await Harness.RunAsync(_ => action());

    internal Task RunAsync(Action action) => Harness.RunAsync(_ => action());

    /// <summary>Waits for something that other threads do.</summary>
    internal async Task UntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string text = "")
    {
        for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; !await OnServiceAsync(condition);)
        {
            Assert.IsLessThan(end, Environment.TickCount64, text);
            await Harness.SettleAsync();
            await Task.Delay(1);
        }
    }

    internal async Task StartServiceAsync()
    {
        Assert.IsNull(await RunAsync(() => Harness.Manager.Request(_id, StartReason.Boot, "test")));
        Assert.AreEqual(ServiceState.Ready, await Harness.GetStateAsync(_id));
    }

    internal async Task CrashServiceAsync()
    {
        await Harness.ProcessAsync(_id, static process => process.End(signal: 11));

        // The kernel closes the sockets of a process.
        await CloseConnectionsAsync();
    }

    internal async Task StopServiceAsync()
    {
        Task stopping = await Harness.RunAsync(manager => manager.StopAsync(_id));
        await stopping.WaitAsync(ManagerHarness.Timeout);
        await CloseConnectionsAsync();
    }

    internal async Task CloseConnectionsAsync()
    {
        foreach (JsonRpcConnection connection in TakeConnections()) await connection.CloseAsync();
        await Harness.SettleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await RunAsync(() =>
        {
            CloseSystem();
            Broker.Dispose();
        });
        foreach (JsonRpcConnection connection in TakeConnections()) await connection.CloseAsync();
        await OnServiceAsync(() =>
        {
            CloseService();
            return true;
        });
        if (Sockets.OpenCount is not null) await UntilAsync(() => Sockets.OpenCount == 0);
        await Harness.DisposeAsync();
        _service.Stop();
        await _service.Ended;
    }

    /// <summary>Closes what the part of System has open that the test checks. On the loop of the manager.</summary>
    protected abstract void CloseSystem();

    /// <summary>Closes what the service has received. On the loop of the service.</summary>
    protected virtual void CloseService()
    {
    }

    private JsonRpcConnection[] TakeConnections()
    {
        lock (_connections)
        {
            JsonRpcConnection[] all = [.. _connections];
            _connections.Clear();
            return all;
        }
    }

    private async Task<TResult> OnServiceAsync<TResult>(Func<TResult> action)
    {
        TResult result = default!;
        await _service.InvokeAsync(() =>
        {
            result = action();
            return Task.CompletedTask;
        });
        return result;
    }

    private Task Accept(string contract, int version, ServiceCaller caller, OwnedFd end)
    {
        var connection = new JsonRpcConnection(Sockets.Accept(_service, end, ServicePlatform.GetMaxAttachments(JsonRpcContract<T>.Info)),
            new JsonRpcOptions { Context = _service, State = caller, Authorize = authorization => caller.HasPermission(authorization.Permission) });
        lock (_connections) _connections.Add(connection);
        connection.Serve<T>((T)(object)this);
        connection.Start();
        return Task.CompletedTask;
    }
}
