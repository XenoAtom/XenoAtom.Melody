// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Client;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A change of settings works and is confirmed, or the machine has its old settings again, without help.
/// </summary>
[TestClass]
public sealed class SettingsTests : VmTest
{
    private const string Network = "melody.network", Time = "melody.time", Machine = "melody.machine";

    // What the DHCP server of QEMU gives, and what a change sets in its place.
    private const string Address = "10.0.2.15", Router = "10.0.2.2", NameServer = "10.0.2.3", NewAddress = "10.0.2.50", NewNameServer = "10.0.2.4";
    private const string Card = "cards/52:54:00:12:34:56";

    private static readonly SettingEdit[] s_newNetwork =
    [
        new($"{Card}/address", SettingEditKind.Set, $"\"{NewAddress}/24\""),
        new($"{Card}/gateway", SettingEditKind.Set, $"\"{Router}\""),
        new("nameServers", SettingEditKind.Set, $"[\"{NewNameServer}\"]"),
    ];

    [TestMethod]
    public async Task A_new_address_is_confirmed_and_stays()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk);
        await WaitForNetworkAsync(vm.Device, Address, NameServer);

        // The address, its router and the name server in one change. The PC confirms it at the new address.
        SettingsState before = await vm.Device.GetSettingsAsync(Network);
        Assert.AreEqual(0, before.Revision);
        var clock = Stopwatch.StartNew();
        var steps = new List<string>();
        SettingsOutcome outcome = await vm.Device.ChangeSettingsAsync(Network, before.View, s_newNetwork, new SettingsChangeOptions { Reason = "A test", OnStep = state => steps.Add($"{state.Step} {clock.Elapsed.TotalSeconds:0.0} s") });
        TestContext.WriteLine($"{string.Join(", ", steps)}: {outcome.Change?.Error}{outcome.NotReached}");
        Assert.AreEqual((SettingsResult.Saved, 1), (outcome.Change?.Result, outcome.State?.Revision));
        Assert.AreEqual(vm.NewDevice.Device.Port, vm.Device.Device.Port, "The tools go on with the old address.");
        await AssertNewNetworkAsync();

        // It is on the disk.
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        await AssertNewNetworkAsync();

        async Task AssertNewNetworkAsync()
        {
            await WaitForNetworkAsync(vm.NewDevice, NewAddress, NewNameServer);
            SettingsState state = await vm.NewDevice.GetSettingsAsync(Network);
            CollectionAssert.AreEquivalent(new[] { $"{Card}/address=\"{NewAddress}/24\" machine", $"{Card}/gateway=\"{Router}\" machine", $"nameServers=[\"{NewNameServer}\"] machine" }, state.Values.Select(static value => $"{value.Path}={value.Value} {value.Source}").ToArray());
        }
    }

    [TestMethod]
    public async Task A_change_without_a_cable_goes_back()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk);
        await WaitForNetworkAsync(vm.Device, Address, NameServer);
        string id = await ChangeAsync(vm);

        // The machine uses the new values, and waits for the PC. Then somebody pulls the cable.
        SettingsChange waiting = await WaitForConfirmationAsync(vm, id);
        await WaitForNetworkAsync(vm.NewDevice, NewAddress, NewNameServer);
        Assert.AreEqual($"\"{NewAddress}/24\"", (await vm.NewDevice.GetSettingsAsync(Network)).Values.Single(static value => value.Path == $"{Card}/address").Value);
        var clock = Stopwatch.StartNew();
        await vm.SetCableAsync(false);
        await vm.Console.WaitForAsync($"The change of {Network} is undone.", TimeSpan.FromSeconds(90));
        TestContext.WriteLine($"The change was undone {clock.Elapsed.TotalSeconds:0.0} s after the cable, with {waiting.SecondsLeft} s left before.");
        await vm.SetCableAsync(true);

        // The machine is back where the PC knows it.
        await WaitForNetworkAsync(vm.Device, Address, NameServer);
        SettingsChange last = await RetryAsync("the end of the change", async cancellationToken =>
        {
            SettingsChange? last = null;
            await foreach (SettingsChange state in vm.Open<ISettings>().WatchChangeAsync(id, cancellationToken)) last = state;
            return (last is { Result: not SettingsResult.Running }, last!);
        });
        Assert.AreEqual(SettingsResult.Undone, last.Result);
        Assert.AreEqual("Nobody has confirmed the new settings within 60 seconds.", last.Error);
        SettingsState after = await vm.Device.GetSettingsAsync(Network);
        Assert.AreEqual((0, "{}", null), (after.Revision, after.Overrides, after.Trial));
        JsonRpcException late = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Open<ISettings>().ConfirmAsync(id));
        Assert.AreEqual(SettingsErrorCodes.Undone, late.Code);
    }

    [TestMethod]
    public async Task A_trial_does_not_survive_System()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk, "melody.test_crash=service-signals");
        await WaitForNetworkAsync(vm.Device, Address, NameServer);

        // The kernel still has the new address when the next System starts, and nobody has confirmed it.
        string id = await ChangeAsync(vm);
        await WaitForConfirmationAsync(vm, id);
        try
        {
            await vm.NewDevice.Open<IGrantedProbe>().TryAsync("create", "{state}/melody.system.kill");
        }
        catch (JsonRpcException exception) when (exception.MayHaveRun)
        {
            // The probe ends with System, also when it has not answered yet.
        }
        await AssertOldNetworkAsync();
        Assert.Contains("Sending the signal 9 to melody.system", await vm.LogsAsync());
        JsonRpcException forgotten = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Open<ISettings>().ConfirmAsync(id));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, forgotten.Code);

        // The power goes while the machine waits again.
        await WaitForConfirmationAsync(vm, await ChangeAsync(vm));
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        await AssertOldNetworkAsync();

        async Task AssertOldNetworkAsync()
        {
            await WaitForNetworkAsync(vm.Device, Address, NameServer);
            Assert.AreEqual("dhcp", (await vm.Open<INetwork>().GetStateAsync()).Cards.Single().Source);
            SettingsState state = await vm.Device.GetSettingsAsync(Network);
            Assert.AreEqual((0, "{}", null), (state.Revision, state.Overrides, state.Trial));
        }
    }

    [TestMethod]
    public async Task A_service_that_fails_gets_its_old_values()
    {
        const string Group = "test.probe";
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        IProbe probe = vm.Open<IProbe>();
        int processId = (await probe.GetProcessAsync()).ProcessId;
        Assert.IsNull((await probe.GetVersionAsync()).Label);

        // These work, so they are saved.
        SettingsOutcome outcome = await ChangeAsync(new SettingEdit("label", SettingEditKind.Set, "\"kept\""));
        Assert.AreEqual((SettingsResult.Saved, 1), (outcome.Change?.Result, outcome.State?.Revision), outcome.Change?.Error);
        await AssertOldValuesAsync();

        foreach ((string end, string reason) in ((string, string)[])[("AtStart", "The probe never starts with these settings."), ("WhenReady", "The probe ends with these settings.")])
        {
            outcome = await ChangeAsync(new SettingEdit("label", SettingEditKind.Set, "\"tried\""), new SettingEdit("end", SettingEditKind.Set, $"\"{end}\""));
            Assert.AreEqual((SettingsResult.Undone, 1), (outcome.Change?.Result, outcome.State?.Revision), end);
            Assert.Contains(reason, outcome.Change!.Error!, end);
            CollectionAssert.AreEquivalent(new[] { "label=\"kept\" machine", "end=\"Never\" default" }, outcome.State!.Values.Select(static value => $"{value.Path}={value.Value} {value.Source}").ToArray(), end);
            await AssertOldValuesAsync();
        }

        async Task<SettingsOutcome> ChangeAsync(params SettingEdit[] edits)
        {
            SettingsState before = await vm.Device.GetSettingsAsync(Group);
            SettingsOutcome result = await vm.Device.ChangeSettingsAsync(Group, before.View, edits);
            TestContext.WriteLine($"{result.Change?.Result}: {result.Change?.Error}");
            return result;
        }

        // The change has ended, so the process with the saved values answers already.
        async Task AssertOldValuesAsync()
        {
            Assert.AreEqual("kept", (await probe.GetVersionAsync()).Label);
            int next = (await probe.GetProcessAsync()).ProcessId;
            Assert.AreNotEqual(processId, next);
            processId = next;
        }
    }

    [TestMethod]
    public async Task Rescue_ignores_machine_settings()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await StartAsync(disk))
        {
            // For a PC that looks for the machine at the address of DHCP, the new one is a mistake.
            await WaitForNetworkAsync(vm.Device, Address, NameServer);
            SettingsOutcome wrong = await vm.Device.ChangeSettingsAsync(Network, (await vm.Device.GetSettingsAsync(Network)).View, s_newNetwork);
            Assert.AreEqual((SettingsResult.Saved, 1), (wrong.Change?.Result, wrong.State?.Revision), wrong.Change?.Error);
        }

        await using (var vm = await StartAsync(disk, "melody.test_crash=system-start-normal"))
        {
            await vm.Console.WaitForAsync("MELODY OS - RESCUE MODE");
            await WaitForAddressAsync(vm);
            SettingsState state = await vm.Device.GetSettingsAsync(Network);
            Assert.AreEqual(1, state.Revision);
            Assert.Contains(NewAddress, state.Overrides);
            Assert.DoesNotContain(static value => value.Source == "machine", state.Values);
            Assert.Contains("rescue mode", state.Notice!);

            // Nothing can be tried here, so nothing but a reset is possible.
            JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.ChangeSettingsAsync(Network, state.View, s_newNetwork));
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, refusal.Code, refusal.Message);
            SettingsOutcome reset = await vm.Device.ChangeSettingsAsync(Network, state.View, [new(Card, SettingEditKind.Reset), new("nameServers", SettingEditKind.Reset)]);
            Assert.IsEmpty(reset.Problems, string.Join(", ", (object[])reset.Problems));
            Assert.AreEqual((SettingsResult.Saved, 2, "{}"), (reset.Change?.Result, reset.State?.Revision, reset.State?.Overrides), reset.Change?.Error);
            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
        }

        // The normal system is where the PC looks for it.
        await using var normal = await StartAsync(disk);
        await normal.Console.WaitForAsync("Confirmed active generation");
        await WaitForNetworkAsync(normal.Device, Address, NameServer);
        Assert.AreEqual((2, "{}"), (await normal.Device.GetSettingsAsync(Network)) is { } last ? (last.Revision, last.Overrides) : default);

        Task WaitForAddressAsync(MelodyVm vm) => RetryAsync("the address of DHCP", async cancellationToken =>
        {
            NetworkState state = await vm.Open<INetwork>().GetStateAsync(cancellationToken);
            return (state.Cards is [{ Source: "dhcp" } card] && card.Addresses.Contains($"{Address}/24"), state);
        });
    }

    [TestMethod]
    public async Task A_proposal_needs_an_answer()
    {
        var edit = new SettingEdit("servers", SettingEditKind.Set, """["10.0.2.2:1123"]""");
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        IServices services = vm.Open<IServices>();
        SettingsState before = await vm.Device.GetSettingsAsync(Time);
        int? processId = await RetryAsync("the time service", async cancellationToken => await GetStatusAsync(services, Time, cancellationToken) is { State: ServiceState.Ready } status ? (true, status.ProcessId) : (false, null));

        // Nothing happens before somebody answers, and nothing after a refusal.
        await using (IAsyncEnumerator<SettingsChange> asked = vm.Open<IProbe>().AskAsync(Time, edit, TestContext.CancellationToken).GetAsyncEnumerator())
        {
            SettingsQuestion question = await GetQuestionAsync(asked);
            await AssertUnchangedAsync();
            await vm.Device.RefuseSettingsAsync(question);
            Assert.AreEqual(SettingsResult.Refused, (await ReadToEndAsync(asked)).Result);
        }
        Assert.IsEmpty(await vm.Device.ListSettingsProposalsAsync());
        await AssertUnchangedAsync();

        await using (IAsyncEnumerator<SettingsChange> asked = vm.Open<IProbe>().AskAsync(Time, edit, TestContext.CancellationToken).GetAsyncEnumerator())
        {
            SettingsQuestion question = await GetQuestionAsync(asked);
            await AssertUnchangedAsync();
            SettingsOutcome outcome = await vm.Device.AllowSettingsAsync(question);
            Assert.AreEqual((SettingsResult.Saved, 1), (outcome.Change?.Result, outcome.State?.Revision), outcome.Change?.Error);
            Assert.AreEqual(SettingsResult.Saved, (await ReadToEndAsync(asked)).Result);

            // The question is closed, so a second answer changes nothing.
            JsonRpcException late = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.AllowSettingsAsync(question));
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, late.Code, late.Message);
        }
        Assert.AreNotEqual(processId, (await GetStatusAsync(services, Time)).ProcessId);
        List<SettingsRevision> history = await ReadHistoryAsync(vm.Device, Time);
        Assert.AreEqual((1, "test.probe", null, Environment.MachineName, "The probe asks."), (history[0].Revision, history[0].By, history[0].For, history[0].AllowedBy, history[0].Reason));
        Assert.AreSequenceEqual([1, 0], history.Select(static version => version.Revision));

        async Task<SettingsQuestion> GetQuestionAsync(IAsyncEnumerator<SettingsChange> asked)
        {
            Assert.IsTrue(await asked.MoveNextAsync());
            Assert.AreEqual(SettingsResult.Running, asked.Current.Result, asked.Current.Error);
            SettingsProposal proposal = (await vm.Device.ListSettingsProposalsAsync()).Single();
            Assert.AreEqual((asked.Current.Proposal, "test.probe", null, Time), ((int?)proposal.Number, proposal.By, proposal.For, proposal.Group));
            SettingsQuestion question = await vm.Device.GetSettingsProposalAsync(proposal.Number);
            Assert.AreEqual(("The probe asks.", "servers", "[]", edit.Value), (question.Reason, question.Changes.Single().Path, question.Changes.Single().Before?.Value, question.Changes.Single().After?.Value));
            return question;
        }

        async Task AssertUnchangedAsync()
        {
            Assert.AreEqual(processId, (await GetStatusAsync(services, Time)).ProcessId);
            Assert.AreEqual((before.Revision, before.View), (await vm.Device.GetSettingsAsync(Time)) is { } state ? (state.Revision, state.View) : default);
        }
    }

    [TestMethod]
    public async Task Tools_and_permissions()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk });
        await vm.Device.WaitForStartAsync(cancellationToken: TestContext.CancellationToken);

        // The tools of an agent change a setting and undo it. A single call can do neither.
        await using (McpClient agent = await StartAgentAsync())
        {
            string view = await GetViewAsync(agent);
            JsonElement result = await CallToolAsync(agent, "settings_change", new() { ["group"] = Time, ["view"] = view, ["edits"] = new object[] { new { path = "servers", value = new[] { "10.0.2.2:1123" } } } });
            Assert.AreEqual((SettingsResult.Saved, "machine"), (result.GetProperty("change").GetProperty("result").GetString(), GetSource(result)));
            view = await GetViewAsync(agent);
            result = await CallToolAsync(agent, "settings_undo", new() { ["group"] = Time, ["view"] = view });
            Assert.AreEqual((SettingsResult.Saved, "default"), (result.GetProperty("change").GetProperty("result").GetString(), GetSource(result)));

            view = await GetViewAsync(agent);
            string id = new('a', 32);
            await CallToolAsync(agent, "contract_call", new() { ["method"] = "melody.settings/change", ["parameters"] = new { request = new { id, group = Time, view, edits = new[] { new { path = "servers", kind = "Set", value = "[]" } } } } }, isError: true);
            await CallToolAsync(agent, "contract_call", new() { ["method"] = "melody.settings/undo", ["parameters"] = new { request = new { id, group = Time, view, earlier = 1 } } }, isError: true);
            Assert.AreEqual((2, view), (await vm.Device.GetSettingsAsync(Time)) is { } state ? (state.Revision, state.View) : default);
            await CallToolAsync(agent, "device_release", []);
        }

        using PcKey laptop = PcKey.LoadOrCreate(Path.Combine(VmTestFolder.Current.Path, "laptop"));
        var options = new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor };
        await using var second = new MelodyDevice(vm.Device.Device, laptop, options);
        await vm.Device.AddPcAsync("laptop", laptop.Hash, TestContext.CancellationToken);
        await vm.Device.ReleaseAsync(TestContext.CancellationToken);

        // The PC asks, and cannot answer itself, not even with another connection. The other one can.
        SettingsOutcome asked = await vm.Device.ProposeSettingsAsync(Time, (await vm.Device.GetSettingsAsync(Time)).View, [new("servers", SettingEditKind.Set, """["10.0.2.2:1124"]""")], "A test");
        Assert.IsEmpty(asked.Problems);
        int number = asked.Change!.Proposal!.Value;
        await using (var again = new MelodyDevice(vm.Device.Device, VmTestFolder.Current.Key, options))
        {
            SettingsQuestion own = await again.GetSettingsProposalAsync(number);
            Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => again.AllowSettingsAsync(own))).Code);
            Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => again.RefuseSettingsAsync(own))).Code);
            await again.ReleaseAsync(TestContext.CancellationToken);
        }
        Task<SettingsOutcome> following = vm.Device.FollowSettingsAsync(Time, asked.Id, cancellationToken: TestContext.CancellationToken);
        SettingsOutcome allowed = await second.AllowSettingsAsync(await second.GetSettingsProposalAsync(number));
        Assert.AreEqual((SettingsResult.Saved, 3), (allowed.Change?.Result, allowed.State?.Revision), allowed.Change?.Error);
        Assert.AreEqual(SettingsResult.Saved, (await following).Change?.Result);
        SettingsRevision last = (await ReadHistoryAsync(vm.Device, Time))[0];
        Assert.AreEqual((3, "melody.devlink", Environment.MachineName, "laptop", "A test"), (last.Revision, last.By, last.For, last.AllowedBy, last.Reason));

        async Task<string> GetViewAsync(McpClient agent) => (await CallToolAsync(agent, "settings_get", new() { ["group"] = Time })).GetProperty("state").GetProperty("view").GetString()!;

        static string? GetSource(JsonElement result) => result.GetProperty("state").GetProperty("values").EnumerateArray().Single().GetProperty("source").GetString();
    }

    /// <summary>System uses both at once, and each process gets them at its start.</summary>
    [TestMethod]
    public async Task A_new_name_and_time_zone_count_at_once()
    {
        const string Old = "allowed: test-vm, UTC, 12:00 +00:00", New = "allowed: lab-7, Europe/Paris, 14:00 +02:00";
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        IProbe probe = vm.Open<IProbe>();
        Assert.AreEqual(Old, await probe.TryAsync("machine"));

        // The image has the files of the zones, and System looks for this one there.
        SettingsState before = await vm.Device.GetSettingsAsync(Machine);
        SettingsOutcome unknown = await vm.Device.ChangeSettingsAsync(Machine, before.View, [new("name", SettingEditKind.Set, "\"lab-7\""), new("timeZone", SettingEditKind.Set, "\"Europe/Nowhere\"")]);
        Assert.AreEqual("timeZone", unknown.Problems.Single().Path, unknown.Problems.Single().Text);
        Assert.AreEqual((0, before.View), (await vm.Device.GetSettingsAsync(Machine)) is { } state ? (state.Revision, state.View) : default);

        await ChangeSettingsAsync(vm, Machine, new("name", SettingEditKind.Set, "\"lab-7\""), new("timeZone", SettingEditKind.Set, "\"Europe/Paris\""));
        await AssertMachineAsync(vm, "lab-7", "Europe/Paris");
        Assert.AreEqual(Old, await probe.TryAsync("machine"), "A process keeps what it got at its start.");
        await vm.Open<IServices>().RestartAsync("test.probe", TestContext.CancellationToken);
        Assert.AreEqual(New, await probe.TryAsync("machine"));

        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        await AssertMachineAsync(vm, "lab-7", "Europe/Paris");
        Assert.AreEqual(New, await RetryAsync("the probe", async cancellationToken => (true, await probe.TryAsync("machine", cancellationToken: cancellationToken))));
    }

    [TestMethod]
    public async Task A_name_on_the_kernel_command_line_wins()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk }))
        {
            await ChangeSettingsAsync(vm, Machine, new SettingEdit("name", SettingEditKind.Set, "\"lab-7\""));
            await AssertMachineAsync(vm, "lab-7", "UTC");
        }

        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.name=kernel-name"] }))
        {
            await AssertMachineAsync(vm, "kernel-name", "UTC");
            SettingsState state = await vm.Device.GetSettingsAsync(Machine);
            Assert.AreEqual((1, """{"name":"lab-7"}"""), (state.Revision, state.Overrides));
            SettingValue name = state.Values.Single(static value => value.Path == "name");
            Assert.AreEqual(("\"kernel-name\"", "command-line"), (name.Value, name.Source));
        }

        await using var last = await MelodyVm.StartAsync(new() { Disk = disk });
        await AssertMachineAsync(last, "lab-7", "UTC");
    }

    /// <summary>The image has no probe, so its settings belong to the source of the package.</summary>
    [TestMethod]
    public async Task A_package_returns()
    {
        const string Group = "test.probe";
        string probe = BuiltService.GetOutput("XenoAtom.Melody.ProbeService");
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.BuildAsync("update"), Disk = disk, IsLongTest = true });
        await vm.Console.WaitForAsync("Confirmed active generation");
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);
        string first = TestPackages.Create(probe, "1.1.0", framework), next = TestPackages.Create(probe, "1.2.0", framework);

        await InstallAsync(vm, first);
        await AssertLabelAsync(0, null);
        SettingsOutcome outcome = await vm.Device.ChangeSettingsAsync(Group, (await vm.Device.GetSettingsAsync(Group)).View, [new("label", SettingEditKind.Set, "\"kept\"")]);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result, outcome.Change?.Error);
        await AssertLabelAsync(1, "kept");

        // An update, its undo, and a new installation after the end of the package find the settings.
        await InstallAsync(vm, next);
        await AssertLabelAsync(1, "kept");
        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndoPackagesAsync()).Result);
        await AssertLabelAsync(1, "kept");
        await RemoveAsync(deleteState: false);
        await InstallAsync(vm, next);
        await AssertLabelAsync(1, "kept");

        // Only the person who deletes the data of the package deletes them.
        await RemoveAsync(deleteState: true);
        await InstallAsync(vm, first);
        await AssertLabelAsync(0, null);

        async Task RemoveAsync(bool deleteState)
        {
            Assert.AreEqual(DeploymentResult.Done, (await vm.Device.RemovePackageAsync(Group, deleteState)).Result);
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.GetSettingsAsync(Group))).Code);
        }

        async Task AssertLabelAsync(int revision, string? label)
        {
            Assert.AreEqual(revision, (await vm.Device.GetSettingsAsync(Group)).Revision);
            Assert.AreEqual(label, await RetryAsync("the probe", async cancellationToken => (true, (await vm.Open<IProbe>().GetVersionAsync(cancellationToken)).Label)));
        }
    }

    /// <summary>An update gives settings another name and another type. Nobody types a value again, neither after it nor after going back, and only a change writes the file.</summary>
    [TestMethod]
    public async Task Replaced_settings_survive_an_update_and_the_way_back()
    {
        const string Group = "test.times";
        const string Old = """{"servers":["a.example","b.example"],"label":"Hall"}""";
        const string Both = """{"servers":["a.example","b.example"],"label":"Hall","sources":{"a.example":{"order":1},"b.example":{"order":7}}}""";
        const string Later = """{"servers":["c.example"],"label":"Hall","sources":{"a.example":{"order":1},"b.example":{"order":7}}}""";
        string earlier = BuiltService.GetOutput("XenoAtom.Melody.EarlierTimesService"), later = BuiltService.GetOutput("XenoAtom.Melody.LaterTimesService");
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.BuildAsync("update"), Disk = disk, IsLongTest = true });
        await vm.Console.WaitForAsync("Confirmed active generation");
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);

        await InstallAsync(vm, TestPackages.Create(earlier, "1.1.0", framework));
        await ChangeAsync(new SettingEdit("servers", SettingEditKind.Set, """["a.example","b.example"]"""), new SettingEdit("label", SettingEditKind.Set, "\"Hall\""));
        await AssertAsync("the first version", 1, Old, """{"servers":["a.example","b.example"],"label":"Hall"}""");

        // The process has other values, and the file has the same.
        await InstallAsync(vm, TestPackages.Create(later, "1.2.0", framework));
        const string Converted = """{"servers":[],"label":"","sources":{"a.example":{"order":1},"b.example":{"order":2}},"title":"Hall"}""";
        SettingsState state = await AssertAsync("the update", 1, Old, Converted);
        Assert.AreEqual("machine", state.Values.Single(static value => value.Path == "sources/b.example/order").Source);
        Assert.Contains("'sources' replaces 'servers', which this machine sets, and has the converted value.", state.Notice!);
        Assert.IsEmpty(state.Problems);

        // Without the memory of System, only the disk has them.
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("Confirmed active generation");
        await AssertAsync("a loss of power", 1, Old, Converted);
        // A connection from before the reset looks alive until its first call. A change cannot be sent twice, so each contract gets a call that can.
        await vm.Open<IDevlink>().GetDeviceAsync(TestContext.CancellationToken);
        Assert.AreEqual((Group, "1.2.0"), (await vm.Device.ListPackagesAsync(TestContext.CancellationToken)).Single() is { } package ? (package.Id, package.Version) : default);

        await ChangeAsync(new SettingEdit("sources/b.example/order", SettingEditKind.Set, "7"));
        const string Changed = """{"servers":[],"label":"","sources":{"a.example":{"order":1},"b.example":{"order":7}},"title":"Hall"}""";
        await AssertAsync("a change of one entry", 2, Both, Changed);

        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndoPackagesAsync()).Result);
        await AssertAsync("the way back", 2, Both, """{"servers":["a.example","b.example"],"label":"Hall"}""");
        await ChangeAsync(new SettingEdit("servers", SettingEditKind.Set, """["c.example"]"""));
        await AssertAsync("a change of the old setting", 3, Later, """{"servers":["c.example"],"label":"Hall"}""");

        // The newer setting counts again, whatever the earlier version has done.
        await InstallAsync(vm, TestPackages.Create(later, "1.3.0", framework));
        state = await AssertAsync("the second update", 3, Later, Changed);
        Assert.Contains("'servers', which this machine sets, has no effect, because 'sources' is set there too.", state.Notice!);

        await ChangeAsync(new SettingEdit("sources", SettingEditKind.Reset));
        await AssertAsync("a reset", 4, """{"label":"Hall"}""", """{"servers":[],"label":"","sources":{},"title":"Hall"}""");
        SettingsOutcome undone = await vm.Device.UndoSettingsAsync(Group, (await vm.Device.GetSettingsAsync(Group)).View, 1);
        Assert.AreEqual(SettingsResult.Saved, undone.Change?.Result, undone.Change?.Error);
        await AssertAsync("an undo", 5, Old, Converted);
        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndoPackagesAsync()).Result);
        await AssertAsync("the last way back", 5, Old, """{"servers":["a.example","b.example"],"label":"Hall"}""");

        async Task ChangeAsync(params SettingEdit[] edits)
        {
            SettingsOutcome outcome = await vm.Device.ChangeSettingsAsync(Group, (await vm.Device.GetSettingsAsync(Group)).View, edits);
            Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result, $"{outcome.Change?.Error}{string.Join(' ', outcome.Problems.AsEnumerable())}");
        }

        // System reads the file again for each version of the service.
        async Task<SettingsState> AssertAsync(string after, int revision, string stored, string values)
        {
            string process = await RetryAsync("the settings of the process", async cancellationToken => (true, await vm.Open<ITimesProbe>().GetSettingsAsync(cancellationToken)));
            Assert.AreEqual(values, process, $"The process after {after}");
            SettingsState state = await vm.Device.GetSettingsAsync(Group);
            Assert.AreEqual((revision, stored), (state.Revision, state.Overrides), $"The file after {after}");
            return state;
        }
    }

    /// <summary>Checks what System and <c>melody.devlink</c> tell about the machine.</summary>
    private async Task AssertMachineAsync(MelodyVm vm, string name, string timeZone)
    {
        MachineState state = await RetryAsync("the state of the machine", async cancellationToken => (true, await vm.Open<IMachine>().WatchStateAsync(cancellationToken).FirstAsync(cancellationToken)));
        Assert.AreEqual(new MachineState(name, timeZone), state);
        await RetryAsync($"the name {name}", async cancellationToken =>
        {
            string told = (await vm.Open<IDevlink>().GetDeviceAsync(cancellationToken)).Name;
            return (told == name, told);
        });
    }

    private static async Task InstallAsync(MelodyVm vm, string path)
    {
        PackageCandidate candidate = await vm.Device.CheckPackageAsync(path);
        Assert.IsEmpty(candidate.Check.Errors, string.Join(' ', candidate.Check.Errors));
        UpdateState state = await vm.Device.InstallPackageAsync(candidate.Sha256, [.. candidate.Check.Rights.Where(static right => right.NeedsAcceptance).Select(static right => right.Name)]);
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
    }

    private static async Task<SettingsChange> ReadToEndAsync(IAsyncEnumerator<SettingsChange> changes)
    {
        while (await changes.MoveNextAsync())
        {
        }
        return changes.Current;
    }

    private static async Task<List<SettingsRevision>> ReadHistoryAsync(MelodyDevice device, string group)
    {
        var history = new List<SettingsRevision>();
        await foreach (SettingsRevision version in device.Open<ISettings>().GetHistoryAsync(group)) history.Add(version);
        return history;
    }

    /// <summary>Starts a machine whose DHCP server names a router and a name server.</summary>
    private static async Task<MelodyVm> StartAsync(VmDisk disk, params string[] kernelArguments) =>
        await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, Network = VmNetwork.Full, NewAddress = NewAddress, IsLongTest = true, KernelArguments = kernelArguments });

    /// <summary>Asks for the new network, as a client that does not confirm it.</summary>
    /// <returns>The id of the change.</returns>
    private static async Task<string> ChangeAsync(MelodyVm vm)
    {
        SettingsState before = await vm.Device.GetSettingsAsync(Network);
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        SettingProblem[] problems = await vm.Open<ISettings>().ChangeAsync(new SettingsRequest(id, Network, before.View, s_newNetwork));
        Assert.IsEmpty(problems, string.Join(", ", (object[])problems));
        return id;
    }

    private Task<SettingsChange> WaitForConfirmationAsync(MelodyVm vm, string id) => RetryAsync("the trial", async cancellationToken =>
    {
        await foreach (SettingsChange state in vm.NewDevice.Open<ISettings>().WatchChangeAsync(id, cancellationToken))
        {
            Assert.AreEqual(SettingsResult.Running, state.Result, state.Error);
            if (state.NeedsConfirmation) return (true, state);
        }
        return (false, null!);
    });

    /// <summary>Waits until the machine has an address, its router and its name server, in the service, in the kernel and for the C library.</summary>
    private async Task WaitForNetworkAsync(MelodyDevice device, string address, string nameServer)
    {
        await RetryAsync($"the address {address}", async cancellationToken =>
        {
            NetworkState state = await device.Open<INetwork>().GetStateAsync(cancellationToken);
            return (state.Cards is [{ Gateway: Router } card] && card.Addresses.Contains($"{address}/24") && state.DnsServers.SequenceEqual([nameServer]), state);
        });
        string routes = await ReadFileAsync("/proc/self/net/route"), addresses = await ReadFileAsync("/proc/self/net/fib_trie"), resolver = await ReadFileAsync("/run/melody/network/resolv.conf");
        string route = routes.Split('\n').Single(static line => line.Split('\t') is [_, "00000000", ..]);
        Assert.AreEqual(Router, new IPAddress(uint.Parse(route.Split('\t')[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
        foreach (string known in (string[])[Address, NewAddress]) Assert.AreEqual(known == address, addresses.Contains($"-- {known}\n", StringComparison.Ordinal), known);
        Assert.Contains($"nameserver {nameServer}\n", resolver);
        Assert.HasCount(1, resolver.Split("nameserver ").Skip(1), resolver);

        // The connection of an earlier call can be one from before a reset.
        Task<string> ReadFileAsync(string path) => RetryAsync(path, async cancellationToken => (true, await device.Open<IGrantedProbe>().TryAsync("text", path, cancellationToken)));
    }
}
