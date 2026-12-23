// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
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
        await machine.Device.StopMachineAsync(startsAgain: false);
        await machine.Device.StopMachineAsync(startsAgain: true);
        Assert.AreSequenceEqual(["start test.good", "start test.bad", "restart test.good", "stop test.good", "power off", "reboot"], _services.Calls);
    }

    [TestMethod]
    public async Task AChange_IsRefused_WhileSomebodyElseWorksWithTheMachine()
    {
        await using PairedMachine machine = await StartAsync();
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 5);
        await using var other = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Owner = "somebody" });
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => other.StopServiceAsync("test.good"));
        Assert.Contains("an agent", error.Message);
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => other.StopMachineAsync(startsAgain: true));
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
        Assert.AreEqual("test.bad", status.Services!.Single().Id);

        // All machines at once: one answers, one does not, and one is a virtual machine that has ended.
        var store = new DeviceStore(machine.Folder);
        store.Save(machine.Known);
        store.Save(machine.Known with { Name = "far", Port = GetClosedPort() });
        store.Save(machine.Known with { Name = "ended", Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = machine.Folder } });
        DeviceStatus[] all = await MelodyDevice.ListAsync(store, machine.Key, TimeSpan.FromSeconds(3));
        Assert.AreSequenceEqual([("ended", "Offline"), ("far", "NotReachable"), ("test-vm", "Online")], all.Select(static status => (status.Name, status.Status)));
        Assert.Contains("far does not answer", all[1].Problem!);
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

    [TestMethod]
    public async Task AService_IsFollowed_WithWhatSystemSaysAboutIt()
    {
        await using PairedMachine machine = await StartAsync();
        Assert.AreEqual(0, await machine.Device.GetLastLogIdAsync());
        _log.Add("test.good", "from before");
        long last = await machine.Device.GetLastLogIdAsync();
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

    private Task<PairedMachine> StartAsync() => PairedMachine.StartAsync(provide: [_services, _log]);

    private static int GetClosedPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
