// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Testing;
using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;

namespace XenoAtom.Melody.NetworkService.Tests;

[TestClass]
public sealed partial class NetworkServiceTests : IDisposable
{
    // The clock of the machine is years off. Nothing depends on it.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly string _folder = Directory.CreateTempSubdirectory("melody-network-").FullName;
    private readonly DhcpServer _server = new();
    private readonly FakeKernel _kernel;
    private readonly List<string> _log = [];

    public NetworkServiceTests()
    {
        _kernel = new FakeKernel(_time) { Servers = { _server } };
        Directory.CreateDirectory(RunDirectory);
        Directory.CreateDirectory(StateDirectory);
    }

    private string RunDirectory => Path.Combine(_folder, "run");

    private string StateDirectory => Path.Combine(_folder, "state");

    private string ResolverPath => Path.Combine(RunDirectory, "resolv.conf");

    private string LeasesPath => Path.Combine(StateDirectory, "leases.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task A_card_gets_an_address_and_the_services_get_names()
    {
        _kernel.AddCard(2);
        _server.TimeServers = [Ip("10.0.2.4")];
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();

        NetworkState state = await WaitAsync(network, static state => state.IsOnline);
        await machine.WaitForConditionAsync("network.address");
        Assert.AreEqual(new NetworkState(true, [new NetworkCard("eth0", "52:54:00:12:34:02", true, ["10.0.2.15/24"], "10.0.2.2", "dhcp", null)], ["10.0.2.3"], ["10.0.2.4"]), state);
        Assert.AreEqual("# Written by melody.network. Changes are lost.\nnameserver 10.0.2.3\n", File.ReadAllText(ResolverPath));

        Assert.AreEqual(86400u, _kernel.GetIPv4(2).Single().ValidSeconds);
        Assert.AreEqual(new RtRoute(2, IPAddress.Any, 0, IPAddress.Parse("10.0.2.2")) { Metric = 102, Protocol = RtProtocol.Dhcp, Source = IPAddress.Parse("10.0.2.15") }, _kernel.GetRoutes(2).Single());
        CollectionAssert.AreEqual(new[] { "up 2", "set 10.0.2.15/24", "route 10.0.2.2" }, _kernel.Changes);
        AssertLog("eth0: 10.0.2.15/24 (dhcp), router 10.0.2.2");
    }

    [TestMethod]
    public async Task Without_a_card_the_service_runs_and_waits_for_one()
    {
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        Assert.AreEqual(new NetworkState(false, [], [], []), await network.GetStateAsync());
        Assert.IsFalse(machine.GetCondition("network.address"));

        _kernel.AddCard(2);
        await WaitAsync(network, static state => state.IsOnline);

        _kernel.RemoveCard("eth0");
        NetworkState state = await WaitAsync(network, static state => !state.IsOnline);
        Assert.IsEmpty(state.Cards);
        await machine.WaitForConditionAsync("network.address", false);
    }

    [TestMethod]
    public async Task A_silent_server_is_asked_until_it_answers()
    {
        _kernel.AddCard(2);
        _server.IsSilent = true;
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        for (int i = 1; i <= 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1 << (i - 1)));
            await WaitForMessagesAsync(i + 1);
        }

        NetworkState state = await WaitAsync(network, static state => state.Cards is [{ Problem: not null }]);
        Assert.AreEqual("No DHCP server answers.", state.Cards[0].Problem);
        Assert.IsNull(state.Cards[0].Source);

        _server.IsSilent = false;
        _time.Advance(TimeSpan.FromSeconds(8));
        state = await WaitAsync(network, static state => state.IsOnline);
        Assert.IsNull(state.Cards[0].Problem);
    }

    [TestMethod]
    public async Task Time_that_passes_while_the_service_works_does_not_delay_the_next_question()
    {
        _kernel.AddCard(2);
        _server.IsSilent = true;
        await using TestMachine machine = await StartAsync();

        // Only the timer may wake the service, and not the event of the card that was switched on.
        await Task.Delay(200, TestContext.CancellationToken);
        _kernel.Sending = () =>
        {
            // The third question is due before the second one is on its way.
            _kernel.Sending = null;
            _time.Advance(TimeSpan.FromSeconds(2));
        };
        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitForMessagesAsync(3);
    }

    [TestMethod]
    public async Task A_pulled_cable_is_told_at_once_and_counts_after_ten_seconds()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");

        _kernel.SetCable("eth0", false);
        NetworkState state = await WaitAsync(network, static state => !state.Cards[0].HasCable);
        Assert.IsTrue(state.IsOnline);
        _time.Advance(TimeSpan.FromSeconds(9.9));
        Assert.IsTrue((await network.GetStateAsync()).IsOnline);
        Assert.HasCount(1, _kernel.GetRoutes(2));

        _time.Advance(TimeSpan.FromSeconds(0.1));
        await machine.WaitForConditionAsync("network.address", false);
        Assert.IsEmpty(_kernel.GetRoutes(2)); // Another card can take over.
        Assert.HasCount(1, _kernel.GetIPv4(2));

        _kernel.ClearHistory();
        _kernel.SetCable("eth0", true);
        await machine.WaitForConditionAsync("network.address");
        Assert.AreEqual(DhcpMessageType.Request, _kernel.Received.Single().Type);
        Assert.DoesNotContain("remove 10.0.2.15/24", _kernel.Changes);
    }

    [TestMethod]
    public async Task The_servers_of_a_card_without_a_cable_do_not_stand_before_those_of_another_one()
    {
        _kernel.AddCard(2);
        _server.TimeServers = [Ip("10.0.2.4")];
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");

        (_server.Id, _server.Router, _server.Address, _server.DnsServers, _server.TimeServers) = (Ip("10.0.3.2"), Ip("10.0.3.2"), Ip("10.0.3.15"), [Ip("10.0.3.3")], [Ip("10.0.3.4")]);
        _kernel.AddCard(3);
        NetworkState state = await WaitAsync(network, static state => state.DnsServers.Length == 2);
        CollectionAssert.AreEqual(new[] { "10.0.2.3", "10.0.3.3" }, state.DnsServers);

        _kernel.SetCable("eth0", false);
        await WaitAsync(network, static state => !state.Cards[0].HasCable);
        _time.Advance(TimeSpan.FromSeconds(10));
        state = await WaitAsync(network, static state => state.DnsServers.Length == 1);
        CollectionAssert.AreEqual(new[] { "10.0.3.3" }, state.DnsServers);
        CollectionAssert.AreEqual(new[] { "10.0.3.4" }, state.TimeServers);

        // Without any cable there is nothing better than what was right a moment ago.
        _kernel.SetCable("eth1", false);
        await WaitAsync(network, static state => !state.Cards[1].HasCable);
        _time.Advance(TimeSpan.FromSeconds(10));
        state = await WaitAsync(network, static state => !state.IsOnline);
        CollectionAssert.AreEqual(new[] { "10.0.2.3", "10.0.3.3" }, state.DnsServers);
    }

    [TestMethod]
    public async Task A_short_interruption_of_the_cable_changes_nothing()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");
        _kernel.ClearHistory();

        for (int i = 0; i < 5; i++)
        {
            _kernel.SetCable("eth0", false);
            await WaitAsync(network, static state => !state.Cards[0].HasCable);
            _time.Advance(TimeSpan.FromSeconds(8));
            _kernel.SetCable("eth0", true);
            await WaitAsync(network, static state => state.Cards[0].HasCable);
            _time.Advance(TimeSpan.FromSeconds(8));
        }

        Assert.IsTrue(machine.GetCondition("network.address"));
        Assert.IsFalse(_kernel.Changes.Any(static change => change.StartsWith("remove", StringComparison.Ordinal)), string.Join(", ", _kernel.Changes));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_restart_disturbs_nobody(bool isServerThere)
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        NetworkState before = await WaitAsync(network, static state => state.IsOnline);
        _time.Advance(TimeSpan.FromSeconds(100));
        _kernel.ClearHistory();
        _server.IsSilent = !isServerThere;

        await machine.RestartAsync();

        // At once, before anybody has answered.
        await machine.WaitForConditionAsync("network.address");
        Assert.AreEqual(before, await network.GetStateAsync());
        await WaitForMessagesAsync(1);
        Assert.IsTrue(_kernel.Received[0].TryGetAddress(DhcpOption.RequestedAddress, out IPv4 asked) && asked == Ip("10.0.2.15"));
        if (isServerThere) await WaitUntilAsync(() => _kernel.GetIPv4(2).Single().ValidSeconds == 86400);
        else for (int i = 0; i < 10; i++) _time.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(before, await network.GetStateAsync());
        CollectionAssert.AreEqual(isServerThere ? ["set 10.0.2.15/24"] : Array.Empty<string>(), _kernel.Changes); // Only its time
    }

    [TestMethod]
    public async Task A_restart_without_the_file_of_leases_disturbs_nobody()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");
        File.WriteAllText(LeasesPath, "{ \"format\": 1, \"leases\": [ { \"card\"");
        string resolver = File.ReadAllText(ResolverPath);
        _kernel.ClearHistory();
        _server.IsSilent = true;

        await machine.RestartAsync();
        await machine.WaitForConditionAsync("network.address");
        Assert.AreEqual("10.0.2.2", (await network.GetStateAsync()).Cards[0].Gateway);
        Assert.AreEqual(resolver, File.ReadAllText(ResolverPath));
        Assert.IsEmpty(_kernel.Changes);
        AssertLog("The last addresses cannot be read");
    }

    [TestMethod]
    public async Task A_failed_lease_save_is_reported_once_and_retried()
    {
        Directory.CreateDirectory(LeasesPath + ".new");
        _kernel.AddCard(2);
        _server.LeaseSeconds = 100;
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        _kernel.ClearHistory();

        _time.Advance(TimeSpan.FromSeconds(50));
        await WaitUntilAsync(() => _kernel.Changes.Contains("set 10.0.2.15/24"));
        await machine.Open<INetwork>().GetStateAsync();
        lock (_log) Assert.AreEqual(1, _log.Count(static line => line.Contains("cannot be saved")));

        Directory.Delete(LeasesPath + ".new");
        _time.Advance(TimeSpan.FromSeconds(50));
        await WaitUntilAsync(() => File.Exists(LeasesPath));
        var saved = new LeaseFile(LeasesPath);
        Assert.IsNull(saved.Load());
        Assert.AreEqual(Ip("10.0.2.15"), saved.Find(_kernel.Read().Value.Links.Single(static link => link.Index == 2).HardwareAddress)!.Address);
    }

    [TestMethod]
    public async Task After_a_new_start_of_the_machine_the_card_asks_for_its_last_address()
    {
        _kernel.AddCard(2);
        await using (TestMachine machine = await StartAsync()) await machine.WaitForConditionAsync("network.address");

        var kernel = new FakeKernel(_time) { Servers = { _server } };
        kernel.AddCard(2);
        await using TestMachine next = await StartAsync(kernel: kernel);
        await next.WaitForConditionAsync("network.address");
        Assert.AreEqual(DhcpMessageType.Request, kernel.Received.Single().Type);
    }

    [TestMethod]
    public async Task An_address_ends_with_its_lease_and_comes_back()
    {
        _kernel.AddCard(2);
        _server.LeaseSeconds = 100;
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");

        _server.IsSilent = true;
        for (int i = 0; i < 100; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await network.GetStateAsync(); // The service has seen this second.
        }

        await machine.WaitForConditionAsync("network.address", false);
        Assert.IsEmpty(_kernel.GetIPv4(2));
        Assert.IsEmpty(_kernel.GetRoutes(2));

        _server.IsSilent = false;
        _time.Advance(TimeSpan.FromSeconds(30));
        await machine.WaitForConditionAsync("network.address");
    }

    [TestMethod]
    public async Task A_renewal_changes_only_the_time()
    {
        _kernel.AddCard(2);
        _server.LeaseSeconds = 100;
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        _kernel.ClearHistory();

        _time.Advance(TimeSpan.FromSeconds(50));
        await WaitUntilAsync(() => _kernel.GetIPv4(2).Single().ValidSeconds == 100);
        CollectionAssert.AreEqual(new[] { "set 10.0.2.15/24" }, _kernel.Changes);
        Assert.IsTrue(machine.GetCondition("network.address"));
    }

    [TestMethod]
    public async Task Another_address_replaces_the_old_one()
    {
        _kernel.AddCard(2);
        _server.LeaseSeconds = 100;
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");

        _server.Address = Ip("10.0.2.16");
        _server.Router = Ip("10.0.2.1");
        _time.Advance(TimeSpan.FromSeconds(50));
        NetworkState state = await WaitAsync(network, static state => state.Cards[0].Gateway == "10.0.2.1");
        CollectionAssert.AreEqual(new[] { "10.0.2.16/24" }, state.Cards[0].Addresses);
        Assert.HasCount(1, _kernel.GetIPv4(2));
        Assert.HasCount(1, _kernel.GetRoutes(2));
    }

    [TestMethod]
    public async Task Somebody_who_removes_the_address_does_not_keep_the_machine_away()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        Assert.IsTrue(_kernel.RemoveAddress(_kernel.GetIPv4(2).Single()).IsSuccess);
        await WaitUntilAsync(() => _kernel.GetIPv4(2).Length == 1 && _kernel.GetRoutes(2).Length == 1);
    }

    [TestMethod]
    public async Task A_fixed_address_is_used_without_DHCP()
    {
        _kernel.AddCard(2);
        _kernel.AddCard(3);
        await using TestMachine machine = await StartAsync(CreateSettings(3, "10.0.2.50/24", "10.0.2.1") with { NameServers = ["127.0.0.1", "2001:db8::53"] });
        INetwork network = machine.Open<INetwork>();

        // Only the card with this hardware address, whatever its place is. The other one asks DHCP.
        NetworkState state = await WaitAsync(network, static state => state.IsOnline && state.Cards[0].Source is not null);
        Assert.AreEqual(new NetworkCard("eth1", "52:54:00:12:34:03", true, ["10.0.2.50/24"], "10.0.2.1", "setting", null), state.Cards[1]);
        Assert.AreEqual("dhcp", state.Cards[0].Source);
        CollectionAssert.AreEqual(new[] { "127.0.0.1", "2001:db8::53" }, state.DnsServers);
        Assert.AreEqual("# Written by melody.network. Changes are lost.\nnameserver 127.0.0.1\nnameserver 2001:db8::53\n", File.ReadAllText(ResolverPath));
        Assert.AreEqual(RtAddress.Forever, _kernel.GetIPv4(3).Single().ValidSeconds);
        Assert.AreEqual(RtProtocol.Static, _kernel.GetRoutes(3).Single().Protocol);
        Assert.AreEqual(102u, _kernel.GetRoutes(2).Single().Metric);

        // The settings are gone. An address that never ends is not taken for one of DHCP.
        _kernel.RemoveCard("eth0");
        await machine.DisposeAsync();
        await using TestMachine next = await StartAsync();
        state = await WaitAsync(next.Open<INetwork>(), static state => state.IsOnline);
        CollectionAssert.AreEqual(new[] { "10.0.2.15/24" }, state.Cards[0].Addresses);
        Assert.AreEqual("dhcp", state.Cards[0].Source);
    }

    [TestMethod]
    public async Task A_fixed_address_also_replaces_the_one_of_DHCP()
    {
        _kernel.AddCard(2);
        await using (TestMachine machine = await StartAsync()) await machine.WaitForConditionAsync("network.address");
        await using TestMachine next = await StartAsync(CreateSettings(2, "10.0.2.15/24"));
        NetworkState state = await WaitAsync(next.Open<INetwork>(), static state => state.Cards[0].Source == "setting");
        Assert.IsFalse(state.IsOnline); // Without a router, it only reaches its own cable.
        Assert.AreEqual(RtAddress.Forever, _kernel.GetIPv4(2).Single().ValidSeconds);
        Assert.IsEmpty(_kernel.GetRoutes(2));
    }

    [TestMethod]
    public async Task A_card_that_is_missing_is_reported_after_a_while_and_the_others_get_an_address()
    {
        const string Missing = "Fixed addresses for cards that the machine does not have: 1. The cards of the machine: 52:54:00:12:34:02.";
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync(CreateSettings(3, "10.0.2.50/24"));
        INetwork network = machine.Open<INetwork>();
        NetworkState state = await WaitAsync(network, static state => state.IsOnline);
        Assert.AreEqual("dhcp", state.Cards.Single().Source);
        lock (_log) Assert.IsFalse(_log.Exists(static line => line.Contains(Missing)));

        _time.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() =>
        {
            lock (_log) return _log.Exists(static line => line.Contains(Missing));
        });
        lock (_log) Assert.IsFalse(_log.Exists(static line => line.Contains("10.0.2.50") || line.Contains("52:54:00:12:34:03")), "Who reads the log may not have the right to read the settings.");

        // It can still come, for example with a cable of USB.
        _kernel.AddCard(3);
        state = await WaitAsync(network, static state => state.Cards.Length == 2 && state.Cards[1].Source is not null);
        CollectionAssert.AreEqual(new[] { "10.0.2.50/24" }, state.Cards[1].Addresses);
    }

    [TestMethod]
    public async Task Two_cards_with_the_same_hardware_address_do_not_get_the_same_fixed_address()
    {
        const string Problem = "Another card has the same hardware address, so the fixed address of the settings is not used.";
        _kernel.AddCard(2);
        _kernel.AddCard(3, hardwareAddress: 2);
        await using TestMachine machine = await StartAsync(CreateSettings(2, "10.0.2.50/24"));
        INetwork network = machine.Open<INetwork>();
        NetworkState state = await WaitAsync(network, static state => state.Cards.Length == 2 && state.Cards.All(static card => card.Source is not null));
        Assert.IsTrue(state.Cards.All(static card => card is { Source: "dhcp", Problem: Problem }));

        // Now it is clear which one it is.
        _kernel.RemoveCard("eth1");
        state = await WaitAsync(network, static state => state.Cards is [{ Source: "setting" }]);
        Assert.IsNull(state.Cards[0].Problem);
    }

    [TestMethod]
    public async Task What_the_kernel_refuses_is_told_and_does_not_end_the_service()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        await machine.WaitForConditionAsync("network.address");

        _kernel.Refusal = LinuxError.OperationNotPermitted;
        _server.Address = Ip("10.0.2.16");
        _time.Advance(TimeSpan.FromSeconds(43200));
        NetworkState state = await WaitAsync(network, static state => state.Cards[0].Problem is not null);
        Assert.Contains("The kernel refused to", state.Cards[0].Problem!);
    }

    [TestMethod]
    public async Task Without_the_directory_for_names_the_machine_still_gets_an_address()
    {
        Directory.Delete(RunDirectory);
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        AssertLog("The name servers cannot be written");
    }

    [TestMethod]
    [Timeout(30_000)] // A service that only reads the packets never answers and never ends.
    public async Task A_stranger_who_sends_nonsense_changes_nothing()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();
        NetworkState before = await WaitAsync(network, static state => state.IsOnline);
        _kernel.ClearHistory();

        var random = new Random(20261223);
        byte[] answer = _server.Create(new DhcpMessage { Type = DhcpMessageType.Request, HardwareAddress = Card }, DhcpMessageType.Nak).ToBytes();
        for (int i = 0; i < 2000; i++)
        {
            byte[] packet = new byte[random.Next(0, 2000)];
            random.NextBytes(packet);
            _kernel.SendToService("eth0", i % 2 == 0 ? packet : answer);
        }

        // The service answers while it reads them.
        long start = Stopwatch.GetTimestamp();
        Assert.AreEqual(before, await network.GetStateAsync());
        Assert.IsLessThan(TimeSpan.FromSeconds(2), Stopwatch.GetElapsedTime(start));

        // And it still hears its server after them, also when they never end. The next packet wakes the service, which waits for one.
        _kernel.Flood = answer;
        _kernel.SendToService("eth0", answer);
        _time.Advance(TimeSpan.FromSeconds(43200));
        await WaitUntilAsync(() => _kernel.GetIPv4(2).Single().ValidSeconds == 86400);
        Assert.AreEqual(before, await network.GetStateAsync());
        _kernel.Flood = null;
    }

    [TestMethod]
    public async Task A_change_is_not_lost_when_the_kernel_cannot_be_read()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        await Task.Delay(200, TestContext.CancellationToken); // The events of the start

        // The event is gone with the read that fails, and no other one comes.
        _kernel.ReadError = LinuxError.NoBufferSpace;
        _kernel.SetCable("eth0", false);
        await WaitUntilAsync(() => _kernel.FailedReadCount > 0);
        await Task.Delay(200, TestContext.CancellationToken);
        AssertLog("The network cards cannot be read");
        _kernel.ReadError = default;
        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitAsync(machine.Open<INetwork>(), static state => !state.Cards[0].HasCable);
    }

    [TestMethod]
    public async Task IPv6_alone_is_a_network_too()
    {
        _server.IsSilent = true;
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        INetwork network = machine.Open<INetwork>();

        // Not while the kernel still checks whether another computer has the address.
        _kernel.AddIPv6(2, RtAddressFlags.Tentative);
        await Task.Delay(100, TestContext.CancellationToken);
        Assert.IsEmpty((await network.GetStateAsync()).Cards[0].Addresses);
        _kernel.AddIPv6(2);
        NetworkState state = await WaitAsync(network, static state => state.IsOnline);
        CollectionAssert.AreEqual(new[] { "2001:db8::15/64" }, state.Cards[0].Addresses);
        Assert.IsNull(state.Cards[0].Source);
        Assert.IsNull(state.Cards[0].Gateway);
    }

    public TestContext TestContext { get; set; } = null!;

    /// <summary>Gives the card with this index a fixed address.</summary>
    private static NetworkSettings CreateSettings(int card, string address, string? gateway = null) => new() { Cards = { [$"52:54:00:12:34:{card:x2}"] = new FixedAddress { Address = address, Gateway = gateway } } };

    private Task<TestMachine> StartAsync(NetworkSettings? settings = null, FakeKernel? kernel = null, bool isTrial = false) => TestMachine.StartAsync(
        new TestMachineOptions
        {
            Time = _time,
            StateDirectory = StateDirectory,
            Settings = settings is null ? [] : [settings],
            IsTrial = isTrial,
            Output = line =>
            {
                lock (_log) _log.Add(line);
                TestContext.WriteLine(line);
            },
        },
        context => new NetworkService(context.GetSettings<NetworkSettings>(), context, context.Time) { Kernel = kernel ?? _kernel, RunDirectory = RunDirectory, HostName = "melody-vm" });

    private static async Task<NetworkState> WaitAsync(INetwork network, Func<NetworkState, bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        NetworkState? last = null;
        try
        {
            await foreach (NetworkState state in network.WatchStateAsync(timeout.Token))
            {
                last = state;
                if (condition(state)) return state;
            }
        }
        catch (OperationCanceledException)
        {
        }

        throw new AssertFailedException($"The network did not reach the state. The last one: {last}, {string.Join(", ", last?.Cards.AsEnumerable() ?? [])}");
    }

    private Task WaitForMessagesAsync(int count) => WaitUntilAsync(() => _kernel.Received.Length >= count);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(10)) Assert.Fail("It did not happen in 10 seconds.");
            await Task.Delay(5);
        }
    }

    private void AssertLog(string text)
    {
        lock (_log) Assert.IsTrue(_log.Any(line => line.Contains(text, StringComparison.Ordinal)), string.Join("\n", _log));
    }
}
