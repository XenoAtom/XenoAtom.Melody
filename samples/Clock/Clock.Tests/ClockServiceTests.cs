// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;
using Clock.Service;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services.Testing;

namespace Clock.Tests;

[TestClass]
public sealed class ClockServiceTests
{
    private static readonly DateTimeOffset s_wrongTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeNetwork _network = new();

    [TestMethod]
    public async Task Clock_IsSynchronizedWhenTheNetworkArrives()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        IClock clock = machine.Open<IClock>();
        Assert.IsFalse((await clock.GetStateAsync()).IsSynchronized);

        _network.GoOnline();

        await machine.WaitForConditionAsync("clock.synchronized");
        Assert.IsTrue((await clock.GetStateAsync()).IsSynchronized);
        Assert.IsTrue(_network.IsUsed);
    }

    [TestMethod]
    public async Task ClockWithoutTheNetwork_IsSetByHand()
    {
        var options = new TestMachineOptions { Provide = [_network], Settings = [new ClockSettings { UseNetwork = false }], Time = new FakeTimeProvider(s_wrongTime) };
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(options);
        IClock clock = machine.Open<IClock>();
        _network.GoOnline();

        await clock.SetTimeAsync(FakeNetwork.Time);
        Assert.AreEqual(new ClockState(FakeNetwork.Time - s_wrongTime, IsSynchronized: false), await clock.GetStateAsync());
        await machine.StopAsync();
        Assert.IsFalse(_network.IsUsed);
    }

    [TestMethod]
    public async Task Offset_CorrectsTheClockOfTheMachine()
    {
        // The clock of the machine stands still at a wrong time.
        var options = new TestMachineOptions { Provide = [_network], Time = new FakeTimeProvider(s_wrongTime) };
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(options);
        _network.GoOnline();
        await machine.WaitForConditionAsync("clock.synchronized");
        Assert.AreEqual(FakeNetwork.Time - s_wrongTime, (await machine.Open<IClock>().GetStateAsync()).Offset);
    }

    [TestMethod]
    public async Task SetTime_NeedsThePermission()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        IClock visitor = machine.Open<IClock>(permissions: []);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => visitor.SetTimeAsync(s_wrongTime));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual("sample.clock/set", exception.Permission);

        // Everybody can read it.
        Assert.AreEqual(TimeSpan.Zero, (await visitor.GetStateAsync()).Offset);
    }

    [TestMethod]
    public async Task SetTime_EndsTheSynchronizationUntilTheNetworkComesBack()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        _network.GoOnline();
        await machine.WaitForConditionAsync("clock.synchronized");

        await machine.Open<IClock>().SetTimeAsync(s_wrongTime);
        Assert.IsFalse(machine.GetCondition("clock.synchronized"));

        _network.GoOffline();
        _network.GoOnline();
        await machine.WaitForConditionAsync("clock.synchronized");
    }

    [TestMethod]
    public async Task ClientsOfBothVersions_UseTheSameClock()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(new TestMachineOptions { Provide = [_network], Time = new FakeTimeProvider(s_wrongTime) });
        IClock first = machine.Open<IClock>();
        IClock2 second = machine.Open<IClock2>();
        Assert.AreEqual(new ClockState(TimeSpan.Zero, IsSynchronized: false), await first.GetStateAsync());
        Assert.AreEqual(new ClockState2(TimeSpan.Zero, "machine"), await second.GetStateAsync());

        // What a client of one version changes, the clients of the other one see.
        await using IAsyncEnumerator<ClockState> firstStates = first.WatchStateAsync().GetAsyncEnumerator();
        await using IAsyncEnumerator<ClockState2> secondStates = second.WatchStateAsync().GetAsyncEnumerator();
        Assert.IsTrue(await firstStates.MoveNextAsync());
        Assert.IsTrue(await secondStates.MoveNextAsync());
        await second.SetTimeAsync(s_wrongTime.AddHours(1));
        Assert.IsTrue(await firstStates.MoveNextAsync());
        Assert.AreEqual(new ClockState(TimeSpan.FromHours(1), IsSynchronized: false), firstStates.Current);
        Assert.IsTrue(await secondStates.MoveNextAsync());
        Assert.AreEqual(new ClockState2(TimeSpan.FromHours(1), "hand"), secondStates.Current);
        await first.SetTimeAsync(s_wrongTime.AddHours(2));
        Assert.AreEqual(new ClockState2(TimeSpan.FromHours(2), "hand"), await second.GetStateAsync());

        _network.GoOnline();
        await machine.WaitForConditionAsync("clock.synchronized");
        Assert.AreEqual(new ClockState(FakeNetwork.Time - s_wrongTime, IsSynchronized: true), await first.GetStateAsync());
        Assert.AreEqual(new ClockState2(FakeNetwork.Time - s_wrongTime, "network"), await second.GetStateAsync());
    }

    [TestMethod]
    public async Task SetTime_NeedsThePermissionInTheSecondVersionToo()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<IClock2>(permissions: []).SetTimeAsync(s_wrongTime));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual("sample.clock/set", exception.Permission);
    }

    [TestMethod]
    public async Task SlowReader_GetsOnlyTheLatestState()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(new TestMachineOptions { Provide = [_network], Time = new FakeTimeProvider(s_wrongTime) });
        IClock clock = machine.Open<IClock>();
        await using IAsyncEnumerator<ClockState> states = clock.WatchStateAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());

        for (int i = 1; i <= 1000; i++) await clock.SetTimeAsync(s_wrongTime.AddSeconds(i));
        int count = 0;
        do
        {
            Assert.IsTrue(await states.MoveNextAsync());
            count++;
        }
        while (states.Current.Offset < TimeSpan.FromSeconds(1000));
        Assert.IsLessThan(100, count);
    }

    [TestMethod]
    public async Task Restart_IsNotSeenByReaders()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        IClock clock = machine.Open<IClock>();
        await clock.SetTimeAsync(s_wrongTime);
        await using IAsyncEnumerator<ClockState> states = clock.WatchStateAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.AreNotEqual(TimeSpan.Zero, states.Current.Offset);
        Task<bool> next = states.MoveNextAsync().AsTask();

        // Calls are under way the whole time: each reader makes its first one here, before the restart. None of them may fail.
        using var enough = new CancellationTokenSource();
        async Task ReadAsync()
        {
            while (!enough.IsCancellationRequested) await clock.GetStateAsync();
        }
        Task[] readers = [.. Enumerable.Range(0, 8).Select(_ => ReadAsync())];
        await machine.RestartAsync();
        await enough.CancelAsync();
        await Task.WhenAll(readers);

        // The stream goes on with the state of the new process, which has forgotten the time.
        Assert.IsTrue(await next);
        Assert.AreEqual(TimeSpan.Zero, states.Current.Offset);
    }

    [TestMethod]
    public async Task Stop_EndsTheStreamsOfTheClients()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ClockService>(provide: _network);
        await using IAsyncEnumerator<ClockState> states = machine.Open<IClock>().WatchStateAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Task<bool> next = states.MoveNextAsync().AsTask();

        await machine.StopAsync();

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => next);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
    }
}
