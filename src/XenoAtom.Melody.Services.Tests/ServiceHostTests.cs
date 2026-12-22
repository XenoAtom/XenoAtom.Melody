// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>The host of a service over real sockets. The test is System.</summary>
[TestClass]
public sealed class ServiceHostTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private Machine _machine = null!;
    private string[] _descriptors = [];

    [TestInitialize]
    public async Task InitializeAsync()
    {
        LinuxOnly.Require();

        // What the runtime opens once does not count.
        await using (_ = new Machine()) { }
        _descriptors = LinuxOnly.GetDescriptors();
        _machine = new Machine();
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        if (_machine is null) return;
        await _machine.DisposeAsync();

        // The threads of the loops close their descriptors after the last callback.
        string[] left = [];
        for (int i = 0; i < 100; i++)
        {
            left = [.. LinuxOnly.GetDescriptors().Except(_descriptors)];
            if (left.Length == 0) return;
            await Task.Delay(20);
        }
        Assert.Fail($"These descriptors are still open: {string.Join(", ", left)}");
    }

    [TestMethod]
    public async Task WholeLife()
    {
        _machine.Store.Value = 5;
        await _machine.StartAsync();
        ICounter counter = _machine.Connect();
        Assert.AreEqual(100, await counter.AddAsync(95).WaitAsync(s_timeout));
        Assert.AreEqual("sample.app 1000 True", await counter.DoAsync("caller").WaitAsync(s_timeout));
        CollectionAssert.AreEqual(new[] { "counter.full True" }, _machine.Conditions);
        await _machine.Process.PingAsync(default).WaitAsync(s_timeout);
        await _machine.Process.SetLogLevelAsync("", "debug", default).WaitAsync(s_timeout);

        await counter.DoAsync("keep").WaitAsync(s_timeout);
        Assert.AreEqual("memfd:kept (deleted)", Files.GetName(_machine.Kept["file"]));

        await _machine.Process.StopAsync(default).WaitAsync(s_timeout);
        Assert.IsNull(await _machine.Host.Ended.WaitAsync(s_timeout));
        Assert.AreEqual(1100, _machine.Store.Value);
    }

    [TestMethod]
    public async Task FirstCall_WaitsInTheSocket()
    {
        // The client does not know whether the service runs.
        (ICounter counter, OwnedFd other) = _machine.CreateClient();
        Task<int> call = counter.AddAsync(1);
        await _machine.StartAsync();
        await _machine.AcceptAsync("test.counter", 1, other);
        Assert.AreEqual(1, await call.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task KeptDescriptor_ComesWithTheStart()
    {
        using (OwnedFd file = Files.Create("from before")) await _machine.StartAsync(new NamedDescriptor("file", file));
        Assert.AreEqual("memfd:from before (deleted), then nothing", await _machine.Connect().DoAsync("take").WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task SecondStart_IsRefusedAndTheServiceGoesOn()
    {
        await _machine.StartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () =>
        {
            using OwnedFd file = Files.Create("never taken");
            await _machine.StartAsync(new NamedDescriptor("file", file));
        });
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.AreEqual(1, await _machine.Connect().AddAsync(1).WaitAsync(s_timeout));
    }

    [TestMethod]
    [DataRow("test.other", 0, "This program is the service 'test.counter', and not 'test.other'.")]
    [DataRow("test.counter", -1, "The store is damaged.")]
    public async Task StartThatFails_TellsWhyAndEnds(string id, int value, string message)
    {
        _machine.Store.Value = value;
        _machine.Id = id;
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => _machine.StartAsync());
        Assert.AreEqual(ServiceErrorCodes.StartFailed, exception.Code);
        Assert.AreEqual(message, exception.Message);
        Assert.AreEqual(message, (await _machine.Host.Ended.WaitAsync(s_timeout))?.Message);
    }

    [TestMethod]
    [DataRow("test.other", 1)]
    [DataRow("test.counter", 2)]
    public async Task ContractThatTheServiceDoesNotHave_IsRefusedWithAReason(string contract, int version)
    {
        await _machine.StartAsync();
        (ICounter counter, OwnedFd other) = _machine.CreateClient();
        Task<int> call = counter.AddAsync(1);
        await _machine.AcceptAsync(contract, version, other);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, exception.Code);
        Assert.AreEqual($"The service 'test.counter' does not offer {contract} {version}.", exception.Message);
        await _machine.Process.PingAsync(default).WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task ClientBeforeTheStart_CanGoToTheNextProcess()
    {
        (ICounter counter, OwnedFd other) = _machine.CreateClient();
        Task<int> call = counter.AddAsync(1);
        await _machine.AcceptAsync("test.counter", 1, other);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.IsFalse(exception.MayHaveRun);
    }

    [TestMethod]
    public async Task SystemThatRefusesAContract_TellsTheServiceWhy()
    {
        _machine.Refusal = new JsonRpcException(JsonRpcErrorCodes.Denied, "The service 'test.counter' may not call test.store.") { Permission = "test.store/read" };
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => _machine.StartAsync());
        Assert.AreEqual(ServiceErrorCodes.StartFailed, exception.Code);
        Assert.AreEqual("The service 'test.counter' may not call test.store.", exception.Message);
    }

    [TestMethod]
    public async Task SystemThatEnds_EndsTheService()
    {
        await _machine.StartAsync();
        ICounter counter = _machine.Connect();
        Task<string> call = counter.DoAsync("ignore");
        await counter.DoAsync("thread").WaitAsync(s_timeout);
        await _machine.CloseAsync();
        Assert.AreEqual("The connection to System has ended.", (await _machine.Host.Ended.WaitAsync(s_timeout))?.Message);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout))).Code);
        Assert.AreEqual(0, _machine.Store.Value);
    }

    [TestMethod]
    public async Task StopRightAfterAClient_IsAStop()
    {
        for (int i = 0; i < 50; i++)
        {
            await using var machine = new Machine();
            await machine.StartAsync();
            (ICounter counter, OwnedFd other) = machine.CreateClient();
            Task<int> call = counter.AddAsync(1);

            // The service reads both in the same turn of its loop.
            Task accepted = Task.CompletedTask, stopped = Task.CompletedTask;
            machine.Host.Loop.Send(_ =>
            {
                accepted = machine.AcceptAsync("test.counter", 1, other);
                stopped = machine.Process.StopAsync(default);
            }, null);
            await accepted.WaitAsync(s_timeout);
            await stopped.WaitAsync(s_timeout);
            Assert.IsNull(await machine.Host.Ended.WaitAsync(s_timeout));
            try
            {
                await call.WaitAsync(s_timeout);
            }
            catch (JsonRpcException exception)
            {
                Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
            }
        }
    }

    [TestMethod]
    public async Task Stop_DuringTheStart_EndsIt()
    {
        _machine.Store.NeverAnswers = true;
        Task start = _machine.StartAsync();
        await _machine.Process.PingAsync(default).WaitAsync(s_timeout);
        await _machine.Process.StopAsync(default).WaitAsync(s_timeout);
        Assert.IsNull(await _machine.Host.Ended.WaitAsync(s_timeout));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => start.WaitAsync(s_timeout));
        Assert.AreEqual(0, _machine.Store.Value);
    }

    /// <summary>System, a service and its host in one process, with a socket between them.</summary>
    private sealed class Machine : IMelodySystem, IAsyncDisposable
    {
        private readonly ServiceLoop _loop = ServiceLoop.Start("system");
        private readonly ServiceLoop _serviceLoop = ServiceLoop.Start("test.counter");
        private readonly JsonRpcConnection _control;
        private readonly List<JsonRpcConnection> _connections = [];

        internal Machine()
        {
            (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            _control = new JsonRpcConnection(new PacketTransport(_loop, own, maxAttachments: 16), new JsonRpcOptions { Context = _loop });
            _control.Serve<IMelodySystem>(this);
            Process = _control.GetClient<IMelodyProcess>();
            _control.Start();

            var platform = new MachinePlatform();
            Host = new ServiceHost(MelodyServiceInfo<CounterService>.Info, _serviceLoop, platform.CreateTransport(_serviceLoop, other, 16), platform);
            Host.Start();
        }

        internal ServiceHost Host { get; }

        internal IMelodyProcess Process { get; }

        internal string Id { get; set; } = "test.counter";

        internal FakeStore Store { get; } = new();

        internal JsonRpcException? Refusal { get; set; }

        internal List<string> Conditions { get; } = [];

        internal Dictionary<string, OwnedFd> Kept { get; } = [];

        internal Task StartAsync(params NamedDescriptor[] descriptors) =>
            Process.StartAsync(new StartInfo(Id, "1.2.3", IsDevelopment: true, StateDirectory: null, ["test.store"], descriptors), default).WaitAsync(s_timeout);

        /// <summary>Creates a client and the socket for the service.</summary>
        internal (ICounter Client, OwnedFd Other) CreateClient()
        {
            (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            var connection = new JsonRpcConnection(new PacketTransport(_loop, own, maxAttachments: 1));
            lock (_connections) _connections.Add(connection);
            connection.Start();
            return (connection.GetClient<ICounter>(), other);
        }

        internal ICounter Connect()
        {
            (ICounter client, OwnedFd other) = CreateClient();
            _ = AcceptAsync("test.counter", 1, other);
            return client;
        }

        internal async Task AcceptAsync(string contract, int version, OwnedFd connection)
        {
            using (connection) await Process.AcceptAsync(contract, version, new ServiceCaller("sample.app", 1000, ["test.counter/reset"]), connection, default);
        }

        public async Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken)
        {
            var service = new JsonRpcConnection(new PacketTransport(_loop, connection), new JsonRpcOptions { Context = _loop });
            lock (_connections) _connections.Add(service);
            if (Refusal is not null)
            {
                await service.CloseAsync(Refusal);
                return;
            }
            service.Serve<IStore>(Store);
            service.Start();
        }

        public Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken)
        {
            Conditions.Add($"{name} {value}");
            return Task.CompletedTask;
        }

        public Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken)
        {
            Kept.Add(name, descriptor);
            return Task.CompletedTask;
        }

        internal Task CloseAsync() => _control.CloseAsync().AsTask();

        public async ValueTask DisposeAsync()
        {
            await CloseAsync();
            await Host.Ended.WaitAsync(s_timeout);
            JsonRpcConnection[] connections;
            lock (_connections) connections = [.. _connections];
            foreach (JsonRpcConnection connection in connections) await connection.CloseAsync();
            foreach (OwnedFd descriptor in Kept.Values) descriptor.Dispose();
            _serviceLoop.Stop();
            _loop.Stop();
            await Task.WhenAll(_serviceLoop.Ended, _loop.Ended).WaitAsync(s_timeout);
        }
    }
}
