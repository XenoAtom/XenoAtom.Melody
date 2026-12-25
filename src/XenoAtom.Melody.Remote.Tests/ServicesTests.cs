// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The actions of the command and of the MCP server that need no deployment.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class ServicesTests
{
    private readonly FakeLog _log = new();
    private readonly FakeServices _services;

    public ServicesTests() => _services = new FakeServices(_log);

    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task AChange_ComesWithTheMessagesThatItCaused()
    {
        await using PairedMachine machine = await StartAsync();
        _log.Add("test.good", "from before");
        ServiceChange change = await machine.Device.StartServiceAsync("test.good");
        Assert.AreEqual(ServiceState.Ready, change.Status.State);
        Assert.IsNull(change.Error);
        Assert.AreSequenceEqual(["test.good starts", "The service test.good was started."], change.Messages.Select(static entry => entry.Text));

        change = await machine.Device.StartServiceAsync("test.bad");
        Assert.AreEqual(ServiceState.Failed, change.Status.State);
        Assert.AreEqual("The service test.bad has ended before it was ready.", change.Error);
        Assert.HasCount(2, change.Messages);

        await machine.Device.RestartServiceAsync("test.good");
        await machine.Device.StopServiceAsync("test.good");
        await machine.Device.PowerOffAsync();
        MachineStart start = await machine.Device.RebootAsync(TestContext.CancellationToken);
        Assert.IsTrue(start.Status.IsOnline);
        Assert.IsEmpty(start.Messages); // Those from before are not of this start.
        Assert.AreSequenceEqual(["start test.good", "start test.bad", "restart test.good", "stop test.good", "power off", "reboot"], _services.Calls);
    }

    /// <summary>The service that answers ends too, so its answer can be lost. The machine does what it was asked for.</summary>
    [TestMethod]
    public async Task ALostAnswer_OfAMachineThatStops_IsNotAFailure()
    {
        await using PairedMachine machine = await StartAsync();
        _services.LosesAnswer = machine.RestartAsync;
        MachineStart start = await machine.Device.RebootAsync(TestContext.CancellationToken);
        Assert.IsTrue(start.Status.IsOnline);
        _services.LosesAnswer = () => machine.Server.StopAsync(new CancellationToken(canceled: true));
        await machine.Device.PowerOffAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(["reboot", "power off"], _services.Calls);
    }

    /// <summary>A service between the PC and System, such as <c>melody.devlink</c>, takes the connection with it.</summary>
    [TestMethod]
    public async Task ALostAnswer_OfAServiceThatStartsAgain_IsNotAFailure()
    {
        await using PairedMachine machine = await StartAsync();
        _services.LosesAnswer = machine.RestartAsync;
        ServiceChange change = await machine.Device.RestartServiceAsync("test.good", TestContext.CancellationToken);
        Assert.AreEqual((ServiceState.Ready, null), (change.Status.State, change.Error));
        Assert.AreSequenceEqual(["restart test.good"], _services.Calls);
    }

    /// <summary>Nobody knows whether a machine stops that has the call and says nothing.</summary>
    [TestMethod]
    public async Task ASystemThatDoesNotAnswer_IsAFailure()
    {
        await using PairedMachine machine = await StartAsync();
        _services.LosesAnswer = static () => Task.CompletedTask;
        await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(1) });
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.PowerOffAsync(TestContext.CancellationToken));
        Assert.AreEqual(JsonRpcErrorCodes.DeadlineExceeded, exception.Code);
    }

    /// <summary>A machine that loses its power ends no connection, so the first call on each old one fails. Nobody sends a change twice, so it needs a connection that works.</summary>
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true, DisplayName = "The claim has a new connection already")]
    [DataRow(false, false, DisplayName = "The claim has had no connection")]
    public async Task AChange_AfterALossOfPower_IsMadeOnce(bool hasClaimed, bool hasRead)
    {
        await using PairedMachine machine = await StartAsync();
        await using var cable = new Cable(machine.Known.Port);
        await using var device = new MelodyDevice(machine.Known with { Port = cable.Port }, machine.Key);
        if (hasClaimed) await device.ClaimAsync(TestContext.CancellationToken);
        await device.Open<IServices>().ListContractsAsync(TestContext.CancellationToken);

        cable.ResetMachine();
        if (hasRead) await device.Open<IDevlink>().GetDeviceAsync(TestContext.CancellationToken);
        await device.PowerOffAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(["power off"], _services.Calls);

        cable.ResetMachine();
        await device.ReleaseAsync(TestContext.CancellationToken);
    }

    /// <summary>The claim before a change opens a connection of its own, which must not end a call that nobody can repeat.</summary>
    [TestMethod]
    public async Task AnOpenCall_GoesOn_AfterTheFirstChange()
    {
        await using PairedMachine machine = await StartAsync();
        await using var device = new MelodyDevice(machine.Known, machine.Key);
        _log.Add("test.good", "before");
        await using IAsyncEnumerator<LogEntry> log = device.Open<ILog>().FollowAsync(new LogQuery(), TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await log.MoveNextAsync());
        await device.PowerOffAsync(TestContext.CancellationToken);
        _log.Add("test.good", "after");
        Assert.IsTrue(await log.MoveNextAsync());
        Assert.AreEqual("after", log.Current.Text);
    }

    [TestMethod]
    public async Task AChange_IsRefused_WhileSomebodyElseWorksWithTheMachine()
    {
        await using PairedMachine machine = await StartAsync();
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 5);
        await using var other = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Owner = "somebody" });
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => other.StopServiceAsync("test.good"));
        Assert.Contains("an agent", error.Message);
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => other.RebootAsync());
        Assert.IsEmpty(_services.Calls);
        Assert.AreEqual("an agent", (await other.GetStatusAsync()).ClaimedBy);
    }

    [TestMethod]
    public async Task AStatus_HasTheServicesThatDoNotWork()
    {
        await using PairedMachine machine = await StartAsync();
        DeviceStatus status = await machine.Device.GetStatusAsync();
        Assert.AreEqual(("test-vm", "Machine", "Online"), (status.Name, status.Type, status.Status));
        Assert.IsTrue(status.IsOnline);
        Assert.IsNull(status.Problem);
        Assert.AreEqual("test.bad", status.ServicesNotWorking!.Single().Id);

        // All machines at once: one answers, one does not, and one is a virtual machine that has ended.
        var store = new DeviceStore(machine.Folder);
        store.Save(machine.Known);
        store.Save(machine.Known with { Name = "far", Port = GetClosedPort() });
        store.Save(machine.Known with { Name = "ended", Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = machine.Folder } });
        DeviceStatus[] all = await MelodyDevice.ListAsync(store, machine.Key, TimeSpan.FromSeconds(3));
        Assert.AreSequenceEqual([("ended", "Offline"), ("far", "NotReachable"), ("test-vm", "Online")], all.Select(static status => (status.Name, status.Status)));
        Assert.Contains("far does not answer", all[1].Problem!);
    }

    /// <summary>A service that fails again and again says the same each time, and hides what else it has said.</summary>
    [TestMethod]
    public async Task AReport_HasEachMessageOnce_WhereItCameLast()
    {
        await using PairedMachine machine = await StartAsync();
        _log.Add("test.bad", "The first one.");
        for (int i = 0; i < 30; i++)
        {
            _log.Add("test.bad", "It breaks.", LogLevel.Error);
            _log.Add("test.bad", $"Start {i}.");
        }
        LogEntry[] messages = (await machine.Device.ExplainServiceAsync("test.bad", TestContext.CancellationToken)).Messages;
        Assert.AreSequenceEqual([.. Enumerable.Range(11, 18).Select(static i => $"Start {i}."), "It breaks.", "Start 29."], messages.Select(static entry => entry.Text));
    }

    /// <summary>The reason of System is what helps, not that there is no connection.</summary>
    [TestMethod]
    public async Task ACallOfAServiceThatDoesNotRun_TellsWhy()
    {
        (IJsonRpcTransport here, IJsonRpcTransport there) = JsonRpcMemoryTransport.CreatePair();
        await using var system = new JsonRpcConnection(there);
        system.Start();
        ValueTask refused = system.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "It has failed 5 times in 60 seconds, the last time with: It breaks."));
        await using var connection = new JsonRpcConnection(here);
        connection.Start();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => connection.GetClient<IServices>().ListAsync(TestContext.CancellationToken));
        await refused; // It waits until the other side has read the reason.

        await using PairedMachine machine = await StartAsync();
        MelodyDeviceException explained = machine.Device.Explain(exception);
        Assert.AreEqual("There is no connection for the call of melody.services/list. It has failed 5 times in 60 seconds, the last time with: It breaks.", explained.Message);
        Assert.AreEqual("'melody services why <service>' tells why a service does not run, and 'melody services --device test-vm' shows the state of all.", explained.NextStep);
    }

    [TestMethod]
    public async Task ALog_IsFollowed_AcrossABrokenConnection()
    {
        await using PairedMachine machine = await StartAsync();
        for (int i = 1; i <= 5; i++) _log.Add("test.good", $"message {i}");
        _log.BreaksAfter = 3;
        var texts = new List<string>();
        await foreach (LogEntry entry in machine.Device.FollowLogAsync(new LogQuery(Count: 4), TestContext.CancellationToken))
        {
            texts.Add(entry.Text);
            if (texts.Count == 4) _log.Add("test.good", "message 6");
            if (texts.Count == 5) break;
        }
        Assert.AreSequenceEqual(["message 2", "message 3", "message 4", "message 5", "message 6"], texts);

        LogEntry[] warnings = await machine.Device.ReadLogAsync(new LogQuery(Level: LogLevel.Warn));
        Assert.IsEmpty(warnings);
    }

    /// <summary>The log stores what one process has written after the other, so the ids of the first messages are not in the order of their time.</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async Task ALog_IsFollowed_WithMessagesThatWereStoredInAnotherOrder(int breaksAfter)
    {
        await using PairedMachine machine = await StartAsync();
        _log.Add("test.good", "at 1", second: 1);
        _log.Add("test.good", "at 3", second: 3);
        _log.Add("melody.system", "at 0", second: 0);
        _log.Add("melody.system", "at 2", second: 2);
        _log.BreaksAfter = breaksAfter;
        List<string> texts = await ReadAsync(machine.Device.FollowLogAsync(new LogQuery(Count: 3), TestContext.CancellationToken), 4, count =>
        {
            if (count == 3) _log.Add("test.late", "stored late", second: 0);
        });
        // "at 0" is not one of the latest three. "stored late" is new, although it is older.
        Assert.AreSequenceEqual(["at 1", "at 2", "at 3", "stored late"], texts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ALog_IsFollowed_AcrossARestartOfTheMachine(bool keepsMessages)
    {
        await using PairedMachine machine = await StartAsync();
        for (int i = 1; i <= 3; i++) _log.Add("test.good", $"first {i}");
        _log.BreaksAfter = 2; // The third message is not given before the machine starts again.
        List<string> texts = await ReadAsync(machine.Device.FollowLogAsync(new LogQuery(), TestContext.CancellationToken), keepsMessages ? 5 : 4, count =>
        {
            if (count != 2) return;
            _log.Restart(keepsMessages);
            for (int i = 1; i <= 2; i++) _log.Add("test.good", $"second {i}");
        });
        Assert.AreSequenceEqual(keepsMessages ? ["first 1", "first 2", "first 3", "second 1", "second 2"] : ["first 1", "first 2", "second 1", "second 2"], texts);
    }

    [TestMethod]
    public async Task AChangeThatRestartsTheMachine_ComesWithTheMessagesOfTheNewBoot()
    {
        for (int i = 0; i < 5; i++) _log.Add("test.good", "from before");
        var services = new FakeServices(_log) { OnStart = () => _log.Restart(keepsMessages: false) };
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [services, _log]);
        ServiceChange change = await machine.Device.StartServiceAsync("test.good");
        Assert.AreSequenceEqual(["test.good starts", "The service test.good was started."], change.Messages.Select(static entry => entry.Text));
    }

    [TestMethod]
    public async Task AService_IsFollowed_WithWhatSystemSaysAboutIt()
    {
        await using PairedMachine machine = await StartAsync();
        Assert.AreEqual(0, (await machine.Device.GetLogPositionAsync()).Id);
        _log.Add("test.good", "from before", second: 100);
        _log.Add("test.good", "from before too", second: 1);
        LogPosition last = await machine.Device.GetLogPositionAsync();
        Assert.AreEqual(2, last.Id);
        await machine.Device.StartServiceAsync("test.good");
        var texts = new List<string>();
        await foreach (LogEntry entry in machine.Device.FollowServiceAsync("test.good", last, TestContext.CancellationToken))
        {
            texts.Add(entry.Text);
            if (texts.Count == 2) break;
        }
        Assert.AreSequenceEqual(["test.good starts", "The service test.good was started."], texts);
    }

    [TestMethod]
    public async Task ALog_IsFollowed_AcrossARestartOfDevlink()
    {
        await using PairedMachine machine = await StartAsync();
        _log.Add("test.good", "before");
        await using IAsyncEnumerator<LogEntry> entries = machine.Device.FollowLogAsync(new LogQuery(), TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await entries.MoveNextAsync());
        await machine.RestartAsync();
        _log.Add("test.good", "after");
        Assert.IsTrue(await entries.MoveNextAsync());
        Assert.AreEqual("after", entries.Current.Text);
    }

    [TestMethod]
    public async Task AContract_IsDescribed_AndCalled_WithoutItsInterface()
    {
        await using PairedMachine machine = await StartAsync();
        ContractDescription contract = await machine.Device.DescribeAsync("melody.services");
        Assert.AreEqual("melody.services", contract.Name);
        ContractMethod stop = contract.Methods.Single(static method => method.Name == "melody.services/stop");
        Assert.AreEqual((ContractMethodKind.Call, false, 30.0), (stop.Kind, stop.IsIdempotent, stop.DeadlineSeconds));
        Assert.AreEqual("melody.services/control", stop.Permission);
        Assert.IsNull(stop.Result);
        ContractParameter parameter = stop.Parameters.Single();
        Assert.AreEqual(("service", true, "The id of the service."), (parameter.Name, parameter.IsRequired, parameter.Description));
        Assert.AreEqual("string", parameter.Schema.GetProperty("type").GetString());
        ContractMethod watch = contract.Methods.Single(static method => method.Name == "melody.services/watch");
        Assert.AreEqual((ContractMethodKind.Stream, true), (watch.Kind, watch.IsIdempotent));
        Assert.IsNotNull(watch.Result);
        Assert.IsTrue(contract.Schemas!.Value.TryGetProperty("ServiceStatus", out _));

        ContractAnswer answer = await CallAsync("melody.services/explain", """{ "service": "test.good" }""");
        Assert.IsFalse(answer.HasMore);
        Assert.AreEqual("demand", answer.Values.Single().GetProperty("reason").GetString());

        answer = await CallAsync("melody.services/watch", null);
        Assert.HasCount(3, answer.Values);
        Assert.IsTrue(answer.HasMore);

        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => CallAsync("melody.services/lst", null));
        Assert.Contains("no method 'lst'", error.Message);
        Assert.Contains("list", error.Message);
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => CallAsync("melody.services", null));

        Task<ContractAnswer> CallAsync(string method, string? parameters) =>
            machine.Device.CallAsync(method, parameters is null ? null : JsonElement.Parse(parameters), maxValues: 3, TimeSpan.FromSeconds(10), TestContext.CancellationToken);
    }

    [TestMethod]
    [DataRow("melody.time/set", "melody.time", 1)]
    [DataRow("sample.clock.v2/setTime", "sample.clock", 2)]
    [DataRow("sample.vault/get", "sample.vault", 1)]
    [DataRow("sample.v1/get", "sample.v1", 1)]
    public void AMethod_HasTheVersionOfItsContract(string method, string contract, int version) => Assert.AreEqual((contract, version), MelodyDevice.ParseMethodName(method));

    /// <summary>Only <c>melody setup</c> erases a disk, after a person has typed its name.</summary>
    [TestMethod]
    [DataRow("melody.storage/prepareDisk", true)]
    [DataRow("melody.storage.v1/prepareDisk", true)]
    [DataRow("melody.storage.v2/prepareDisk", true)]
    [DataRow("MELODY.Storage/PrepareDisk", true)]
    [DataRow(" melody.storage / prepare_disk ", true)]
    [DataRow("melody.storage//prepareDiskAsync", true)]
    [DataRow("melody.update/installToDisk", true)]
    [DataRow("melody.update.v3/INSTALLTODISK", true)]
    [DataRow("melody.packages/installToDisk", true)]
    [DataRow("melody.storage/listDisks", false)]
    [DataRow("melody.update/installPackage", false)]
    [DataRow("sample.storage/prepareDisk", false)]
    public void AMethodThatErasesADisk_IsForPersons(string method, bool expected) => Assert.AreEqual(expected, MelodyDevice.IsForPersons(method));

    /// <summary>What reads settings is known, so a method that a later machine adds is refused too.</summary>
    [TestMethod]
    [DataRow("melody.settings/change", true)]
    [DataRow("melody.settings/setPasswords", true)]
    [DataRow("melody.settings/apply", true)]
    [DataRow("melody.settings/proposeApply", true)]
    [DataRow("melody.settings/undo", true)]
    [DataRow("melody.settings/propose", true)]
    [DataRow("melody.settings/proposeUndo", true)]
    [DataRow("melody.settings/allow", true)]
    [DataRow("melody.settings/refuse", true)]
    [DataRow("melody.settings/confirm", true)]
    [DataRow("melody.settings/later", true)]
    [DataRow("melody.settings/watch2", true)]
    [DataRow("melody.settings/get_History", true)]
    [DataRow("melody.settings/check!", true)]
    [DataRow("melody.settings.v2/change", true)]
    [DataRow(" Melody_Settings // CHANGE ", true)]
    [DataRow("melody.services/changeSetting", true)]
    [DataRow("melody.services.v2/ChangeSettingAsync", true)]
    [DataRow("melody.settings/list", false)]
    [DataRow("melody.settings/describe", false)]
    [DataRow("melody.settings/search", false)]
    [DataRow("melody.settings/watch", false)]
    [DataRow("melody.settings/getHistory", false)]
    [DataRow("melody.settings/preview", false)]
    [DataRow("melody.settings/check", false)]
    [DataRow("melody.settings/watchProposals", false)]
    [DataRow("melody.settings/getProposal", false)]
    [DataRow("melody.settings/watchChange", false)]
    [DataRow("melody.services/restart", false)]
    [DataRow("sample.settings/change", false)]
    [DataRow("melody.settings", false)]
    public void AMethodThatChangesSettings_IsNotCalledByItsName(string method, bool expected) => Assert.AreEqual(expected, MelodyDevice.ChangesSettings(method));

    /// <summary>A new method of the contract has to be sorted here: does it only read, or not?</summary>
    [TestMethod]
    public void EachMethodOfTheSettings_IsKnown()
    {
        string[] refused = [.. JsonRpcContract<ISettings>.Info.Methods.Select(static method => method.Name).Where(MelodyDevice.ChangesSettings).Select(static name => name[(name.IndexOf('/') + 1)..]).Order(StringComparer.Ordinal)];
        Assert.AreSequenceEqual(["allow", "apply", "change", "confirm", "propose", "proposeApply", "proposeUndo", "refuse", "setPasswords", "undo"], refused);
    }

    [TestMethod]
    [DataRow("melody.storage/prepareDisk")]
    [DataRow("Melody.Storage.v2/PREPAREDISK")]
    [DataRow("melody.update/installToDisk")]
    public async Task ACallThatErasesADisk_IsNotSent(string method)
    {
        var storage = new FakeStorage { Disks = [new DiskInfo("/dev/sda", "Disk", 1 << 30, false, false, DiskContent.Other) { Id = "1" }] };
        var update = new FakeUpdate();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [_services, _log, storage, update]);
        JsonElement parameters = JsonElement.Parse("""{ "disk": "/dev/sda", "options": { "eraseExisting": true, "withSystem": true, "id": "1" } }""");
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.CallAsync(method, parameters, 10, TimeSpan.FromSeconds(10), TestContext.CancellationToken));
        Assert.Contains("Only a person can erase a disk", error.Message);
        Assert.Contains("'melody setup --device test-vm'", error.NextStep);
        Assert.IsEmpty(storage.Prepared);
        Assert.IsEmpty(update.Calls);
        Assert.IsNull((await machine.Device.Open<IDevlink>().GetDeviceAsync()).Claim, "The call has not even begun.");
    }

    private Task<PairedMachine> StartAsync() => PairedMachine.StartAsync(provide: [_services, _log]);

    /// <summary>Reads some messages, and fails when they do not come.</summary>
    private static async Task<List<string>> ReadAsync(IAsyncEnumerable<LogEntry> entries, int count, Action<int> onMessage)
    {
        var texts = new List<string>();
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await foreach (LogEntry entry in entries.WithCancellation(time.Token))
            {
                texts.Add(entry.Text);
                if (texts.Count == count) break;
                onMessage(texts.Count);
            }
        }
        catch (Exception) when (time.IsCancellationRequested)
        {
            // The texts tell which ones are missing.
        }
        return texts;
    }

    private static int GetClosedPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
