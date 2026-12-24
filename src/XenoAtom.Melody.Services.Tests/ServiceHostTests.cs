// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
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
    public async Task ClientThatReadsNoAnswer_IsNotServedFurther()
    {
        await _machine.StartAsync();
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        using OwnedFd client = own;
        await _machine.AcceptAsync("test.counter", 1, other).WaitAsync(s_timeout);
        for (int i = 0; i < 40; i++)
        {
            using FdLease socket = client.Borrow();
            UnixSocket.SendMsg(socket.Fd, Encoding.UTF8.GetBytes($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"test.counter/do","params":{"what":"count and write much"}}"""), []).ThrowIfError("send");
        }

        // The memory of a service must be enough for the answers to all connections of such a client. Here are 64 KiB of them, the one that is being sent, and those that are already in the socket.
        ICounter counter = _machine.Connect();
        int count = 0, same = 0;
        while (same < 10)
        {
            await Task.Delay(20);
            int now = await counter.AddAsync(0).WaitAsync(s_timeout);
            same = now > 0 && now == count ? same + 1 : 0;
            count = now;
        }
        Assert.IsInRange(4, 7, count);
    }

    [TestMethod]
    public async Task ManyConnectionsOfOneClient_LeaveTheServiceToOthers()
    {
        await _machine.StartAsync();
        (ICounter counter, OwnedFd end) = _machine.CreateClient();
        await _machine.AcceptAsync("test.counter", 1, end, user: 1001).WaitAsync(s_timeout);
        var sockets = new List<OwnedFd>();
        try
        {
            for (int i = 0; i < ServicePlatform.MaxConnectionsOfClient; i++)
            {
                (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
                sockets.Add(own);
                await _machine.AcceptAsync("test.counter", 1, other).WaitAsync(s_timeout);
            }

            // The service has accepted all of them before it answers, and starts to read them in a callback.
            await _machine.Process.PingAsync(default).WaitAsync(s_timeout);
            _machine.Host.Loop.Send(_ => { }, null);

            // All calls are there before the service goes on, and the one of the other client is the last.
            Task<string> counted = Task.FromResult("");
            _machine.Host.Loop.Send(_ =>
            {
                foreach (OwnedFd own in sockets)
                {
                    using FdLease socket = own.Borrow();
                    UnixSocket.SendMsg(socket.Fd, """{"jsonrpc":"2.0","method":"test.counter/do","params":{"what":"count slowly"}}"""u8, []).ThrowIfError("send");
                }
                counted = counter.DoAsync("counted");
            }, null);

            // The kernel reports 64 sockets at once, so the other client comes with the second turn. Each call takes the whole share of a turn.
            Assert.IsInRange(0, 3, int.Parse(await counted.WaitAsync(s_timeout)));
            while (await counter.DoAsync("counted").WaitAsync(s_timeout) != $"{sockets.Count}") await Task.Delay(5);
        }
        finally
        {
            foreach (OwnedFd own in sockets) own.Dispose();
        }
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
    private sealed class Machine : TestSystem
    {
        private readonly ServiceLoop _serviceLoop = ServiceLoop.Start("test.counter");

        internal Machine()
        {
            var platform = new MachinePlatform();
            Host = new ServiceHost(MelodyServiceInfo<CounterService>.Info, _serviceLoop, platform.CreateTransport(_serviceLoop, TakeOther(), 16), platform);
            Host.Start();
            Provide<IStore>("test.store", Store);
        }

        internal ServiceHost Host { get; }

        internal string Id { get; set; } = "test.counter";

        internal FakeStore Store { get; } = new();

        internal Task StartAsync(params NamedDescriptor[] descriptors) =>
            Process.StartAsync(new StartInfo(Id, "1.2.3", IsDevelopment: true, StateDirectory: null, ["test.store"], descriptors), default).WaitAsync(s_timeout);

        internal (ICounter Client, OwnedFd Other) CreateClient() => CreateClient<ICounter>(maxAttachments: 1);

        internal ICounter Connect() => Connect<ICounter>("test.counter", maxAttachments: 1);

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await Host.Ended.WaitAsync(s_timeout);
            _serviceLoop.Stop();
            await _serviceLoop.Ended.WaitAsync(s_timeout);
        }
    }
}
