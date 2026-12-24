// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Testing;
using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;

namespace XenoAtom.Melody.NetworkService.Tests;

// After a change of its settings, the service first tries them. Without a confirmation, a process with the settings from before follows, and nothing of the trial may stay.
public sealed partial class NetworkServiceTests
{
    private const string TrialServers = "# Written by melody.network. Changes are lost.\nnameserver 10.9.9.9\n", ServersOfDhcp = "# Written by melody.network. Changes are lost.\nnameserver 10.0.2.3\n";

    private static readonly NetworkSettings s_trial = CreateSettings(2, "10.0.2.50/24", "10.0.2.1") with { NameServers = ["10.9.9.9"] };

    private string TrialPath => Path.Combine(RunDirectory, NetworkService.TrialFileName);

    private string Describe(int card) => string.Join(' ', _kernel.GetIPv4(card).Select(static address => $"{address.Address}/{address.PrefixLength}{(address.ValidSeconds == RtAddress.Forever ? "" : " ends")}").Concat(_kernel.GetRoutes(card).Select(static route => $"{route.Gateway}")));

    [TestMethod]
    public async Task A_trial_is_ready_when_the_network_agrees_and_is_over_when_it_is_saved()
    {
        await StartWithDhcpAsync();
        await using TestMachine trial = await StartAsync(s_trial, isTrial: true);
        Assert.AreEqual("10.0.2.50/24 10.0.2.1", Describe(2));
        Assert.AreEqual(TrialServers, File.ReadAllText(ResolverPath));
        Assert.IsTrue(File.Exists(TrialPath));

        // It works as each other process meanwhile.
        await trial.WaitForConditionAsync("network.address");
        await trial.SaveSettingsAsync();
        await WaitUntilAsync(() => !File.Exists(TrialPath));
        Assert.AreEqual("10.0.2.50/24 10.0.2.1", Describe(2));
        Assert.AreEqual(TrialServers, File.ReadAllText(ResolverPath));
    }

    [TestMethod]
    public async Task Nothing_of_a_trial_stays_when_the_settings_go_back()
    {
        await StartWithDhcpAsync();
        await using (await StartAsync(s_trial, isTrial: true))
        {
        }
        Assert.AreEqual("10.0.2.50/24 10.0.2.1", Describe(2), "The end of a process changes nothing, however it ends.");

        await using TestMachine next = await StartAsync();
        await next.WaitForConditionAsync("network.address");
        Assert.AreEqual("10.0.2.15/24 ends 10.0.2.2", Describe(2));
        Assert.AreEqual(ServersOfDhcp, File.ReadAllText(ResolverPath));
        await WaitUntilAsync(() => !File.Exists(TrialPath));
    }

    [TestMethod]
    public async Task A_trial_goes_back_to_a_fixed_address_without_any_server()
    {
        _kernel.AddCard(2);
        NetworkSettings before = CreateSettings(2, "10.0.2.40/24", "10.0.2.2") with { NameServers = ["10.0.2.4"] };
        await using (TestMachine machine = await StartAsync(before)) await machine.WaitForConditionAsync("network.address");
        await using (TestMachine trial = await StartAsync(s_trial, isTrial: true)) Assert.AreEqual("10.0.2.50/24 10.0.2.1", Describe(2));

        // Also while nobody is there: the address comes back at once, and the router with the cable.
        _kernel.SetCable("eth0", false);
        await using TestMachine next = await StartAsync(before);
        Assert.AreEqual("10.0.2.40/24", Describe(2));
        Assert.AreEqual("# Written by melody.network. Changes are lost.\nnameserver 10.0.2.4\n", File.ReadAllText(ResolverPath));
        Assert.IsFalse(File.Exists(TrialPath));
        _kernel.SetCable("eth0", true);
        await WaitUntilAsync(() => Describe(2) == "10.0.2.40/24 10.0.2.2");
    }

    [TestMethod]
    public async Task Without_a_server_no_name_servers_and_no_address_of_a_trial_stay()
    {
        await StartWithDhcpAsync();
        await using (await StartAsync(s_trial, isTrial: true))
        {
        }
        _server.IsSilent = true;
        await using TestMachine next = await StartAsync();
        Assert.AreEqual(string.Empty, Describe(2));
        Assert.AreEqual("# Written by melody.network. Changes are lost.\n", File.ReadAllText(ResolverPath));

        _server.IsSilent = false;
        await AdvanceUntilAsync(() => Describe(2) == "10.0.2.15/24 ends 10.0.2.2");
        Assert.AreEqual(ServersOfDhcp, File.ReadAllText(ResolverPath));
    }

    [TestMethod]
    public async Task An_address_that_a_trial_gets_from_DHCP_is_saved_with_the_settings()
    {
        _kernel.AddCard(2);
        NetworkSettings before = CreateSettings(2, "10.0.2.40/24", "10.0.2.2");
        await using (TestMachine machine = await StartAsync(before)) await machine.WaitForConditionAsync("network.address");
        await using (await StartAsync(isTrial: true))
        {
            Assert.AreEqual("10.0.2.15/24 ends 10.0.2.2", Describe(2));
            Assert.AreEqual(ServersOfDhcp, File.ReadAllText(ResolverPath));
            Assert.IsFalse(File.Exists(LeasesPath));
        }

        // It is one of a trial, and nobody has saved it. So the next process does not take it over, and asks for it instead.
        _server.Address = Ip("10.0.2.16");
        await using TestMachine trial = await StartAsync(isTrial: true);
        Assert.AreEqual("10.0.2.16/24 ends 10.0.2.2", Describe(2));
        Assert.IsFalse(File.Exists(LeasesPath));
        await trial.SaveSettingsAsync();
        await WaitUntilAsync(() => File.Exists(LeasesPath) && !File.Exists(TrialPath));
        var saved = new LeaseFile(LeasesPath);
        Assert.IsNull(saved.Load());
        Assert.AreEqual(Ip("10.0.2.16"), saved.Find(_kernel.Read().Value.Links.Single(static link => link.Index == 2).HardwareAddress)!.Address);
    }

    [TestMethod]
    public async Task A_trial_that_changes_only_the_names_does_not_touch_the_address()
    {
        await StartWithDhcpAsync();
        _kernel.ClearHistory();
        _server.IsSilent = true;
        await using TestMachine trial = await StartAsync(new NetworkSettings { NameServers = ["10.9.9.9"] }, isTrial: true);
        Assert.AreEqual(TrialServers, File.ReadAllText(ResolverPath));
        Assert.IsEmpty(_kernel.Changes);
    }

    [TestMethod]
    public async Task Cards_that_had_no_address_do_not_keep_a_trial_from_working()
    {
        await StartWithDhcpAsync();
        _server.IsSilent = true;
        _kernel.AddCard(3);
        _kernel.AddCard(4, hasCable: false);
        NetworkSettings settings = CreateSettings(4, "10.7.0.2/24", "10.7.0.1") with { NameServers = ["10.9.9.9"] };
        await using TestMachine trial = await StartAsync(settings, isTrial: true);
        Assert.AreEqual("10.7.0.2/24", Describe(4), "The router comes with the cable.");
    }

    /// <summary>The other cards of the machine could never change otherwise.</summary>
    [TestMethod]
    public async Task A_card_that_has_never_worked_does_not_keep_a_trial_from_working()
    {
        await StartWithDhcpAsync();
        _kernel.AddCard(3);
        _kernel.DeadCards.Add(3);
        await using TestMachine trial = await StartAsync(s_trial, isTrial: true);
        Assert.AreEqual("10.0.2.50/24 10.0.2.1", Describe(2));
        await trial.SaveSettingsAsync();
        await WaitUntilAsync(() => !File.Exists(TrialPath));
    }

    [TestMethod]
    [DataRow("no server", "eth0 had an address, and gets none from a DHCP server.")]
    [DataRow("kernel", "eth0 does not have its address.")]
    [DataRow("names", "The name servers cannot be written.")]
    [DataRow("two cards", "eth0: Another card has the same hardware address, so the fixed address of the settings is not used.")]
    public async Task A_trial_that_does_not_work_says_why(string failure, string reason)
    {
        _kernel.AddCard(2);
        await using (TestMachine machine = await StartAsync(CreateSettings(2, "10.0.2.40/24", "10.0.2.2"))) await machine.WaitForConditionAsync("network.address");
        switch (failure)
        {
            case "no server": _server.IsSilent = true; break;
            case "kernel": _kernel.Refusal = LinuxError.OperationNotPermitted; break;
            case "names": Directory.CreateDirectory(ResolverPath + ".new"); break;
            case "two cards": _kernel.AddCard(3, hardwareAddress: 2); break;
        }

        Task<TestMachine> start = StartAsync(failure == "no server" ? null : s_trial, isTrial: true);
        await AdvanceUntilAsync(() => start.IsCompleted);
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start);
        Assert.AreEqual($"The service 'melody.network' cannot start: After 6 seconds, the network is not as the new settings say: {reason}", exception.Message);
        Assert.IsTrue(File.Exists(TrialPath));
    }

    [TestMethod]
    public async Task A_trial_that_cannot_be_marked_does_not_begin()
    {
        await StartWithDhcpAsync();
        _kernel.ClearHistory();
        Directory.CreateDirectory(TrialPath);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => StartAsync(s_trial, isTrial: true));
        Assert.IsEmpty(_kernel.Changes);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_card_that_cannot_be_switched_on_is_not_ready(bool isFixed)
    {
        if (isFixed)
        {
            _kernel.AddCard(2);
        }
        else
        {
            await StartWithDhcpAsync();
            _kernel.SetDown("eth0");
        }
        _kernel.DeadCards.Add(2);
        Task<TestMachine> start = StartAsync(isFixed ? s_trial : null, isTrial: true);
        await AdvanceUntilAsync(() => start.IsCompleted);
        if (start.IsCompletedSuccessfully) await (await start).DisposeAsync();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start);
        Assert.Contains("eth0 is not switched on.", error.Message);
    }

    [TestMethod]
    public async Task A_trial_cannot_use_an_address_that_the_kernel_has_not_accepted()
    {
        _kernel.AddCard(2);
        _kernel.SetAddress(new RtAddress(2, System.Net.IPAddress.Parse("10.0.2.50"), 24) { Flags = RtAddressFlags.Duplicate });
        Task<TestMachine> start = StartAsync(s_trial, isTrial: true);
        await AdvanceUntilAsync(() => start.IsCompleted);
        if (start.IsCompletedSuccessfully) await (await start).DisposeAsync();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start);
        Assert.Contains("eth0 does not have its address.", error.Message);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Recovery_retries_even_without_a_network_event(bool resolver)
    {
        _kernel.AddCard(2);
        await using (await StartAsync(s_trial, isTrial: true)) { }
        if (resolver) Directory.CreateDirectory(ResolverPath + ".new");
        else _kernel.Refusal = LinuxError.OperationNotPermitted;
        NetworkSettings saved = CreateSettings(2, "10.0.2.40/24", "10.0.2.2");
        await using TestMachine next = await StartAsync(saved);
        Assert.IsTrue(File.Exists(TrialPath));
        if (resolver) Directory.Delete(ResolverPath + ".new");
        else _kernel.Refusal = default;
        _time.Advance(TimeSpan.FromSeconds(2));
        await next.Open<INetwork>().GetStateAsync();
        Assert.AreEqual("10.0.2.40/24 10.0.2.2", Describe(2));
        Assert.AreEqual("# Written by melody.network. Changes are lost.\n", File.ReadAllText(ResolverPath));
        Assert.IsFalse(File.Exists(TrialPath));
    }

    [TestMethod]
    public async Task A_lease_renewed_during_a_trial_is_only_saved_on_commit()
    {
        _server.LeaseSeconds = 100;
        await StartWithDhcpAsync();
        string before = File.ReadAllText(LeasesPath);
        await using TestMachine trial = await StartAsync(new NetworkSettings { NameServers = ["10.9.9.9"] }, isTrial: true);
        _server.Router = Ip("10.0.2.1");
        await AdvanceUntilAsync(() => Describe(2) == "10.0.2.15/24 ends 10.0.2.1");
        Assert.AreEqual(before, File.ReadAllText(LeasesPath));
        await trial.SaveSettingsAsync();
        await WaitUntilAsync(() => !File.Exists(TrialPath));
        var saved = new LeaseFile(LeasesPath);
        Assert.IsNull(saved.Load());
        Assert.AreEqual(_server.Router, saved.Find(_kernel.Read().Value.Links.Single(static link => link.Index == 2).HardwareAddress)!.Gateway);
    }

    /// <summary>The log has to tell why a machine is not reached.</summary>
    [TestMethod]
    public async Task The_log_has_the_address_of_each_card_also_during_a_trial()
    {
        await StartWithDhcpAsync();
        await WaitForLogAsync("eth0: 10.0.2.15/24 (dhcp), router 10.0.2.2");
        NetworkSettings settings = s_trial with { Cards = new(s_trial.Cards) { ["52:54:00:12:34:03"] = s_trial.Cards.Values.Single() } };
        await using (TestMachine trial = await StartAsync(settings, isTrial: true))
        {
            await WaitForLogAsync("eth0: 10.0.2.50/24 (setting), router 10.0.2.1");
            _time.Advance(TimeSpan.FromSeconds(11));
            await WaitForLogAsync("Fixed addresses for cards that the machine does not have: 1. The cards of the machine: 52:54:00:12:34:02.");
        }
        lock (_log)
        {
            Assert.IsFalse(_log.Exists(static line => line.Contains("52:54:00:12:34:03")), "The service does not use it.");
            _log.Clear();
        }
        await using TestMachine next = await StartAsync();
        await WaitForLogAsync("eth0: 10.0.2.15/24 (dhcp), router 10.0.2.2");
    }

    [TestMethod]
    public async Task The_log_has_the_address_that_the_kernel_refuses()
    {
        await StartWithDhcpAsync();
        _kernel.Refusal = LinuxError.OperationNotPermitted;
        await using TestMachine machine = await StartAsync(CreateSettings(2, "10.0.2.50/24", "10.0.2.1"));
        await WaitForLogAsync($"The kernel refused to remove the address 10.0.2.15: {LinuxError.OperationNotPermitted}.");
    }

    private Task WaitForLogAsync(string text) => WaitUntilAsync(() =>
    {
        lock (_log) return _log.Exists(line => line.Contains(text, StringComparison.Ordinal));
    });

    /// <summary>Gives the card an address from DHCP, which is saved.</summary>
    private async Task StartWithDhcpAsync()
    {
        _kernel.AddCard(2);
        await using TestMachine machine = await StartAsync();
        await machine.WaitForConditionAsync("network.address");
        Assert.AreEqual("10.0.2.15/24 ends 10.0.2.2", Describe(2));
        Assert.AreEqual(ServersOfDhcp, File.ReadAllText(ResolverPath));
    }

    private async Task AdvanceUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 300 && !condition(); i++)
        {
            _time.Advance(TimeSpan.FromSeconds(0.5));
            await Task.Delay(10, TestContext.CancellationToken);
        }
        Assert.IsTrue(condition());
    }
}
