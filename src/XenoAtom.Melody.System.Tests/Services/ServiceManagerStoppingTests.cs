// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The end of all services, before the machine is switched off.</summary>
[TestClass]
public sealed class ServiceManagerStoppingTests
{
    private const string Reason = "The machine stops.";

    [TestMethod]
    public async Task ThreeInARow_StopInTheRightOrder_WhileOneHangs()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"), Service("c"), Service("melody.log"), Service("other"));
        await StartAllAsync(harness);
        harness.Launcher.Last("b").OnStop = static (_, _) => FakeProcess.Never();

        // The names say nothing about the order: c uses b, and b uses a.
        Task stopped = await StopAllAsync(harness, ("c", "b"), ("b", "a"), ("client", "a"), ("a", "melody.system"));
        CollectionAssert.AreEqual(new[] { "stop c", "stop other", "stop b" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(4.9);
        Assert.HasCount(3, harness.Launcher.Journal);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        Assert.IsFalse(stopped.IsCompleted);
        await harness.AdvanceAsync(0.1);
        CollectionAssert.AreEqual(new[] { "stop c", "stop other", "stop b", "kill b", "stop a", "stop melody.log" }, harness.Launcher.Journal);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.IsTrue((await harness.RunAsync(static manager => manager.List())).All(static status => status is { State: ServiceState.Stopped, ProcessId: null }));
    }

    [TestMethod]
    public async Task ServicesThatDoNotUseEachOther_StopAtTheSameTime()
    {
        await using var harness = new ManagerHarness(Service("a", uses: ["d"]), Service("b", uses: ["d"]), Service("c", uses: ["d"]), Service("d"), Service("melody.log"));
        await StartAllAsync(harness);
        foreach (string id in new[] { "a", "b", "c" }) harness.Launcher.Last(id).OnStop = static (_, _) => FakeProcess.Never();
        await StopAllAsync(harness);
        CollectionAssert.AreEqual(new[] { "stop a", "stop b", "stop c" }, harness.Launcher.Journal);

        // The provider waits for the last one of them.
        await harness.ProcessAsync("a", static process => process.End(exitCode: 0));
        await harness.ProcessAsync("c", static process => process.End(exitCode: 0));
        Assert.HasCount(3, harness.Launcher.Journal);
        await harness.ProcessAsync("b", static process => process.End(exitCode: 0));
        CollectionAssert.AreEqual(new[] { "stop a", "stop b", "stop c", "stop d", "stop melody.log" }, harness.Launcher.Journal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LogService_StaysWhenTheBootGoesOn(bool hangs)
    {
        await using var harness = new ManagerHarness(Service("a"), Service("melody.log"));
        await StartAllAsync(harness);
        if (hangs) harness.Launcher.Last("a").OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await harness.RunAsync(static manager => manager.StopAllAsync([("a", "melody.log")], keepsLog: true, CancellationToken.None));
        await harness.AdvanceAsync(5);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        CollectionAssert.AreEqual(hangs ? new[] { "stop a", "kill a" } : ["stop a"], harness.Launcher.Journal);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("melody.log"));

        // Nobody starts another one.
        await harness.ProcessAsync("melody.log", static process => process.End(exitCode: 0));
        await harness.AdvanceAsync(20);
        Assert.AreEqual(1, harness.Launcher.Count("melody.log"));
    }

    [TestMethod]
    public async Task Circle_Ends()
    {
        await using var harness = new ManagerHarness(Service("a", uses: ["b"]), Service("b", uses: ["c"]), Service("c", uses: ["a", "d"]), Service("d"));
        await StartAllAsync(harness);
        await (await StopAllAsync(harness, ("b", "a"), ("a", "b"))).WaitAsync(ManagerHarness.Timeout);

        // Nobody has a connection to c, so the circle is opened there. Then d has no user, and a and b are left.
        CollectionAssert.AreEqual(new[] { "stop c", "stop a", "stop d", "stop b" }, harness.Launcher.Journal);
    }

    [TestMethod]
    public async Task AllTogether_Have10Seconds_AndTheLogServiceTheLastTwo()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"), Service("c"), Service("melody.log"));
        await StartAllAsync(harness);
        foreach (FakeProcess process in harness.Launcher.Processes) process.OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await StopAllAsync(harness, ("a", "b"), ("b", "c"));
        await harness.AdvanceAsync(7.9);
        CollectionAssert.AreEqual(new[] { "stop a", "kill a", "stop b" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(0.1);
        CollectionAssert.AreEqual(new[] { "stop a", "kill a", "stop b", "kill b", "kill c", "stop melody.log" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(1.9);
        Assert.IsFalse(stopped.IsCompleted);
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual("kill melody.log", harness.Launcher.Journal[^1]);
        await stopped.WaitAsync(ManagerHarness.Timeout);
    }

    [TestMethod]
    public async Task ProcessThatDoesNotDie_DoesNotHoldTheOthers()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"), Service("melody.log"));
        await StartAllAsync(harness);
        FakeProcess process = harness.Launcher.Last("a");
        process.OnStop = static (_, _) => FakeProcess.Never();
        process.IsKillIgnored = true;
        Task byHand = await harness.RunAsync(static manager => manager.StopAsync("a"));
        Task stopped = await StopAllAsync(harness, ("a", "b"));
        await harness.AdvanceAsync(5);
        CollectionAssert.AreEqual(new[] { "stop a", "kill a", "stop b", "stop melody.log" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(4.9);
        Assert.IsFalse(stopped.IsCompleted);
        Assert.IsFalse(byHand.IsCompleted);
        await harness.AdvanceAsync(0.1);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await GetFailureAsync(byHand, JsonRpcErrorCodes.WrongState);

        // The manager still sees its end.
        await harness.ProcessAsync("a", static process => process.End(signal: 9));
        Assert.AreEqual(1, process.DisposeCount);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task WaitingCalls_End_AndNothingStartsAnymore()
    {
        await using var harness = new ManagerHarness(Service("backoff"), Service("network", sets: ["online"]), Service("starting"), Service("stopped"), Service("stopping"), Service("time", waitFor: ["online"]));
        harness.Launcher.Prepare = static process =>
        {
            if (process.Id == "starting") process.OnStart = FakeProcess.Never;
            if (process.Id == "stopping") process.OnStop = static (_, _) => FakeProcess.Never();
        };
        await harness.ConnectAsync("backoff");
        await harness.ProcessAsync("backoff", static process => process.End(signal: 11));
        await harness.ConnectAsync("stopping");
        Task stopping = await harness.RunAsync(static manager => manager.StopAsync("stopping"));
        string[] waiting = ["backoff", "starting", "stopping", "time"];
        var calls = new List<Task>();
        foreach (string service in waiting)
        {
            Assert.IsNull(await harness.ConnectAsync(service));
            if (service != "backoff") calls.Add(await harness.RunAsync(manager => manager.StartAsync(service, "developer")));
        }

        Task stopped = await StopAllAsync(harness);
        foreach (Task call in calls) Assert.AreEqual(Reason, await GetFailureAsync(call));
        foreach (string service in waiting) Assert.AreEqual(0, harness.GetWaiting(service), service);
        int launched = harness.Launcher.Processes.Count;
        foreach (string service in new[] { "backoff", "network", "starting", "stopped", "stopping", "time" })
        {
            Assert.AreEqual(Reason, await harness.RunAsync(manager => manager.Request(service, StartReason.Demand, "client")));
            Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(manager => manager.StartAsync(service, "developer"))));
            Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(manager => manager.RestartAsync(service, "developer"))));
        }
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        await harness.AdvanceAsync(100);
        await stopping.WaitAsync(ManagerHarness.Timeout);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(launched, harness.Launcher.Processes.Count);
    }

    [TestMethod]
    public async Task Crash_DuringTheEnd_IsNotStartedAgain()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"));
        await StartAllAsync(harness);
        harness.Launcher.Last("a").OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await StopAllAsync(harness, ("a", "b"));
        await harness.ProcessAsync("b", static process => process.End(signal: 11));
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("b"));
        Assert.AreEqual("down b: The process was ended by the signal 11 (SIGSEGV).", harness.Events[^1]);
        await harness.ProcessAsync("a", static process => process.End(exitCode: 0));
        await stopped.WaitAsync(ManagerHarness.Timeout);
    }

    [TestMethod]
    public async Task LogServiceThatStarts_StillGetsTheLastMessages()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("melody.log"));
        harness.Launcher.Prepare = static process =>
        {
            if (process.Id == "melody.log") process.OnStart = FakeProcess.Never;
            else process.OnStop = static (_, _) => FakeProcess.Never();
        };
        await StartAllAsync(harness);
        Assert.AreEqual(1, harness.GetWaiting("melody.log"));
        await StopAllAsync(harness);
        Assert.AreEqual(0, harness.GetWaiting("melody.log"));
        CollectionAssert.AreEqual(new[] { "stop a" }, harness.Launcher.Journal);
        await harness.ProcessAsync("a", static process => process.End(exitCode: 0));
        CollectionAssert.AreEqual(new[] { "stop a", "stop melody.log" }, harness.Launcher.Journal);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cancelled_KillsEverythingAtOnce(bool isBefore)
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"));
        await StartAllAsync(harness);
        harness.Launcher.Last("a").OnStop = static (_, _) => FakeProcess.Never();
        using var cancellation = new CancellationTokenSource();
        if (isBefore) await cancellation.CancelAsync();
        Task stopped = await harness.RunAsync(manager => manager.StopAllAsync([("a", "b")], keepsLog: false, cancellation.Token));
        if (!isBefore) await cancellation.CancelAsync();
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await harness.SettleAsync();
        CollectionAssert.AreEqual(new[] { "stop a", "kill a", "kill b" }, harness.Launcher.Journal);
    }

    [TestMethod]
    public async Task NothingRuns_EndsAtOnce_AndASecondCallIsTheSame()
    {
        await using var harness = new ManagerHarness(Service("a"));
        Task first = await StopAllAsync(harness);
        await first.WaitAsync(ManagerHarness.Timeout);
        Assert.AreSame(first, await StopAllAsync(harness));
    }

    private static async Task StartAllAsync(ManagerHarness harness)
    {
        foreach (ServiceStatus status in await harness.RunAsync(static manager => manager.List())) await harness.ConnectAsync(status.Id);
        harness.Launcher.Journal.Clear();
        harness.Events.Clear();
    }

    private static Task<Task> StopAllAsync(ManagerHarness harness, params (string Client, string Provider)[] connections) =>
        harness.RunAsync(manager => manager.StopAllAsync(connections, keepsLog: false, CancellationToken.None));
}
