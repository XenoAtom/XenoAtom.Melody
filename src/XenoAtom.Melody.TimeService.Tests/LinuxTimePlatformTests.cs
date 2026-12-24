// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The real sockets, only inside of this computer, and the real file that System keeps.</summary>
[TestClass]
public sealed class LinuxTimePlatformTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task OnlyTheServer_CanAnswer()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var platform = new LinuxTimePlatform(null!);
        using ITimeConnection connection = platform.Connect(IPAddress.Loopback, ((IPEndPoint)server.Client.LocalEndPoint!).Port);
        using var timeout = new CancellationTokenSource(s_timeout);

        await connection.SendAsync(new byte[] { 1, 2, 3 }, timeout.Token);
        UdpReceiveResult question = await server.ReceiveAsync(timeout.Token);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, question.Buffer);

        await stranger.SendAsync(new byte[] { 9, 9, 9, 9 }, question.RemoteEndPoint, timeout.Token);
        await server.SendAsync(new byte[] { 4, 5 }, question.RemoteEndPoint, timeout.Token);
        byte[] buffer = new byte[16];
        Assert.AreEqual(2, await connection.ReceiveAsync(buffer, timeout.Token));
        Assert.AreEqual(4, buffer[0]);
    }

    [TestMethod]
    public async Task EachConnection_HasItsOwnPort()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var platform = new LinuxTimePlatform(null!);
        using var timeout = new CancellationTokenSource(s_timeout);
        var ports = new HashSet<int>();
        for (int i = 0; i < 10; i++)
        {
            using ITimeConnection connection = platform.Connect(IPAddress.Loopback, ((IPEndPoint)server.Client.LocalEndPoint!).Port);
            await connection.SendAsync(new byte[] { 1 }, timeout.Token);
            ports.Add((await server.ReceiveAsync(timeout.Token)).RemoteEndPoint.Port);
        }
        Assert.IsGreaterThan(5, ports.Count);
    }

    [TestMethod]
    public async Task Receive_CanBeCancelled()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var platform = new LinuxTimePlatform(null!);
        using ITimeConnection connection = platform.Connect(IPAddress.Loopback, ((IPEndPoint)server.Client.LocalEndPoint!).Port);
        using var cancellation = new CancellationTokenSource();
        Task<int> received = connection.ReceiveAsync(new byte[16], cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => received.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task SlowLookup_IsNotStartedTwice()
    {
        using var isOver = new ManualResetEventSlim();
        int count = 0;
        using var platform = new LinuxTimePlatform(null!)
        {
            Lookup = host =>
            {
                Interlocked.Increment(ref count);
                if (host == "slow") isOver.Wait(s_timeout);
                return [IPAddress.Loopback];
            },
        };
        Task<IPAddress[]>[] slow = [.. Enumerable.Range(0, 100).Select(_ => platform.FindAddressesAsync("slow"))];
        await platform.FindAddressesAsync("other");
        isOver.Set();
        await Task.WhenAll(slow);
        Assert.AreEqual(2, count);

        // The next one can have another result.
        await platform.FindAddressesAsync("slow");
        Assert.AreEqual(3, count);
    }

    [TestMethod]
    public async Task WholeRound_OverRealSockets()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(s_timeout);
        Task answers = Task.Run(async () =>
        {
            while (true)
            {
                UdpReceiveResult question = await server.ReceiveAsync(timeout.Token);
                ulong now = Answer.ToNtp(DateTimeOffset.UtcNow.AddHours(1));
                await server.SendAsync(new Answer { Origin = Answer.GetRandom(question.Buffer), Received = now, Transmitted = now }.ToPacket(), question.RemoteEndPoint, timeout.Token);
            }
        });

        // The clock is the one of this computer, and only a fake one is set.
        var fake = new FakePlatform(new MachineClock(DateTimeOffset.UtcNow));
        var network = new FakeNetwork();
        var options = new TestMachineOptions { Provide = [network], Settings = [new TimeSettings { Servers = [server.Client.LocalEndPoint!.ToString()!] }] };
        await using (TestMachine machine = await TestMachine.StartAsync(options, context =>
            new TimeService(context.GetSettings<TimeSettings>(), context, context.Time, context.Melody.Open<INetwork>()) { Platform = new MixedPlatform(fake, new LinuxTimePlatform(context), hasRealSockets: true) }))
        {
            network.Change(true);
            await machine.WaitForConditionAsync("time.synchronized");
            ClockState state = await machine.Open<ITime>().GetStateAsync();
            Assert.AreEqual(3_600_000, state.OffsetMilliseconds, 500);
            CollectionAssert.AreEqual(new[] { "set", "adjust 0" }, fake.Changes);
        }
        await timeout.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => answers);
    }

    [TestMethod]
    public async Task KeptState_IsThereAfterARestart()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        var clock = new MachineClock(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var fake = new FakePlatform(clock);
        var network = new FakeNetwork();
        var options = new TestMachineOptions { Provide = [network], Time = clock };
        await using TestMachine machine = await TestMachine.StartAsync(options, context =>
            new TimeService(context.GetSettings<TimeSettings>(), context, context.Time, context.Melody.Open<INetwork>()) { Platform = new MixedPlatform(fake, new LinuxTimePlatform(context), hasRealSockets: false) });
        ITime time = machine.Open<ITime>();
        for (int i = 1; i <= 3; i++)
        {
            // The second one writes into the file that the process before has kept, and the state is shorter or longer than before.
            await time.SetTimeAsync(clock.GetUtcNow().AddDays(1));
            ClockState before = await time.GetStateAsync();
            await machine.RestartAsync();
            Assert.AreEqual(before, await time.GetStateAsync());
        }

        fake.AddServer("10.0.0.1", clock.GetUtcNow());
        network.Change(true, "10.0.0.1");
        while (!machine.GetCondition("time.synchronized"))
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await time.GetStateAsync();
        }
        for (int i = 0; i < 5; i++) await time.GetStateAsync();
        network.Change(false);
        await machine.RestartAsync();
        await machine.WaitForConditionAsync("time.synchronized");
    }

    /// <summary>The clock is always the fake one. Either the sockets or the file are real.</summary>
    private sealed class MixedPlatform(FakePlatform fake, LinuxTimePlatform real, bool hasRealSockets) : ITimePlatform, IDisposable
    {
        public LinuxResult SetClock(DateTimeOffset time) => fake.SetClock(time);

        public LinuxResult AdjustClock(TimeSpan offset, TimeSpan maxError) => fake.AdjustClock(offset, maxError);

        public byte[]? ReadKept() => hasRealSockets ? fake.ReadKept() : real.ReadKept();

        public Task KeepAsync(ReadOnlyMemory<byte> content) => hasRealSockets ? fake.KeepAsync(content) : real.KeepAsync(content);

        public Task<IPAddress[]> FindAddressesAsync(string host) => fake.FindAddressesAsync(host);

        public ITimeConnection Connect(IPAddress address, int port) => hasRealSockets ? real.Connect(address, port) : fake.Connect(address, port);

        public void Dispose() => real.Dispose();
    }
}
