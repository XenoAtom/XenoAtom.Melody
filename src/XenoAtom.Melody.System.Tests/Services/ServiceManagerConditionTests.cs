// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Services that wait for a condition of the machine, and what happens to those who wait for them.</summary>
[TestClass]
public sealed class ServiceManagerConditionTests
{
    private const string Failed = "It has failed 5 times in 60 seconds, the last time with: no cable";

    [TestMethod]
    public async Task Waiting_StartsTheServiceThatSetsTheCondition()
    {
        await using ManagerHarness harness = Create();
        Assert.IsNull(await harness.ConnectAsync("time"));
        CollectionAssert.AreEqual(new[] { "launch network" }, harness.Launcher.Journal);
        ServiceExplanation time = await harness.ExplainAsync("time"), network = await harness.ExplainAsync("network");
        Assert.AreEqual((ServiceState.Waiting, 1), (time.Status.State, time.WaitingConnections));
        CollectionAssert.AreEqual(new[] { "online" }, time.WaitsFor);
        Assert.AreEqual((StartReason.Demand, "time"), (network.Reason, network.RequestedBy));

        await harness.AdvanceAsync(1000);
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
        Assert.IsEmpty((await harness.ExplainAsync("time")).WaitsFor);
        Assert.AreEqual(0, harness.GetWaiting("time"));
    }

    [TestMethod]
    public async Task FalseAgain_LeavesARunningServiceAlone_ButStopsTheNextStart()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");
        await SetAsync(harness, true);
        await SetAsync(harness, false);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));

        await harness.ProcessAsync("time", static process => process.End(signal: 11));
        await harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        Assert.AreEqual(1, harness.Launcher.Count("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
        Assert.AreEqual(1, (await harness.GetStatusAsync("time")).Restarts);
    }

    [TestMethod]
    public async Task Value_ComesWithTheReasonWhyItWillNotChange()
    {
        await using ManagerHarness harness = Create();
        Assert.AreEqual((false, "It waits for the condition 'other', which no service sets."), await GetAsync("other"));
        Assert.StartsWith("It waits for the condition 'online' of the service 'network': ", (await GetAsync("online")).Obstacle!, "Nobody has asked for it.");

        await harness.ConnectAsync("network");
        Assert.AreEqual((false, null), await GetAsync("online"));
        await SetAsync(harness, true);
        Assert.AreEqual((true, null), await GetAsync("online"));

        Task<(bool IsTrue, string? Obstacle)> GetAsync(string name) => harness.RunAsync(manager => manager.GetCondition(name));
    }

    [TestMethod]
    public async Task ConditionThatNeverRests_FillsNoMemory()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");

        // The service can send this as fast as it likes. What the loop still has to do must not grow with it.
        long kept = await harness.RunAsync(static manager =>
        {
            long before = GC.GetTotalMemory(forceFullCollection: true);
            for (int i = 0; i < 10_000; i++)
            {
                manager.SetCondition("online", true, "network");
                manager.SetCondition("online", false, "network");
            }
            return GC.GetTotalMemory(forceFullCollection: true) - before;
        });
        Assert.IsLessThan(100_000, kept);
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task FalseBeforeTheStart_IsSeen()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");
        await harness.RunAsync(static manager =>
        {
            manager.SetCondition("online", true, "network");
            manager.SetCondition("online", false, "network");
        });
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        Assert.AreEqual(0, harness.Launcher.Count("time"));
    }

    [TestMethod]
    public async Task EndOfTheProcess_MakesItsConditionsFalse()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("network");
        await SetAsync(harness, true);
        await harness.ProcessAsync("network", static process => process.End(signal: 11));

        // Nobody listens to a process that is gone.
        await SetAsync(harness, true);
        await harness.ConnectAsync("time");
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        await harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("network"));
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task FailureOfTheSetter_EndsTheWaitingCalls()
    {
        await using ManagerHarness harness = Create();
        harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("no cable");
        Task started = await harness.RunAsync(static manager => manager.StartAsync("time", "developer"));
        Assert.AreEqual("It waits for the condition 'online' of the service 'network': no cable", await GetFailureAsync(started));
        for (int i = 0; i < 5; i++)
        {
            await harness.ConnectAsync("time");
            await harness.ProcessAsync("network", static process => process.End(exitCode: 1));
            await harness.AdvanceAsync(2);
        }
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("network"));
        Assert.AreEqual(0, harness.GetWaiting("time"));
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));

        const string Reason = "It waits for the condition 'online' of the service 'network': " + Failed;
        Assert.AreEqual(Reason, await harness.ConnectAsync("time"));
        Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(static manager => manager.StartAsync("time", "developer"))));

        // By hand, and then the one that waits goes on by itself.
        harness.Launcher.Prepare = null;
        await (await harness.RunAsync(static manager => manager.StartAsync("network", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.IsNull(await harness.ConnectAsync("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task FailedSetter_IsSeenAfterADelay()
    {
        // The service waits for its next start while the setter fails for good.
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");
        await SetAsync(harness, true);
        FakeProcess network = harness.Launcher.Last("network");
        network.IsKillIgnored = network.IsAbortIgnored = true;
        network.OnPing = FakeProcess.Never;
        await harness.AdvanceAsync(39.99);
        await harness.ProcessAsync("time", static process => process.End(signal: 11));
        await harness.ConnectAsync("time");
        await harness.AdvanceAsync(0.02);
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("network"));
        Assert.AreEqual((ServiceState.Backoff, 1), (await harness.GetStateAsync("time"), harness.GetWaiting("time")));
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual(0, harness.GetWaiting("time"));
        Assert.AreEqual("down time: It waits for the condition 'online' of the service 'network': Hangs in the kernel", harness.Events[^1]);
        network.End(signal: 9);
        await harness.SettleAsync();
    }

    [TestMethod]
    public async Task StoppedSetter_StaysStopped_UntilTheNextCall()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");
        await (await harness.RunAsync(static manager => manager.StopAsync("network"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(0, harness.GetWaiting("time"));
        await harness.AdvanceAsync(100);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("network"));
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("time"));

        Assert.IsNull(await harness.ConnectAsync("time"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("network"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task ConditionOfASetterThatStops_DoesNotCount()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("network");
        await SetAsync(harness, true);
        harness.Launcher.Last("network").OnStop = static (_, _) => FakeProcess.Never();
        await harness.RunAsync(static manager => manager.StopAsync("network"));
        await harness.ConnectAsync("time");
        Assert.AreEqual(0, harness.Launcher.Count("time"), "Its condition ends in a moment.");
        await harness.AdvanceAsync(5);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("network"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task RestartOfTheSetter_LeavesTheOthersWaiting()
    {
        await using ManagerHarness harness = Create();
        await harness.ConnectAsync("time");
        await (await harness.RunAsync(static manager => manager.RestartAsync("network", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(1, harness.GetWaiting("time"));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task StopWhileItWaits_Works()
    {
        await using ManagerHarness harness = Create();
        Task started = await harness.RunAsync(static manager => manager.StartAsync("time", "developer"));
        await (await harness.RunAsync(static manager => manager.StopAsync("time"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("It was stopped.", await GetFailureAsync(started));
        await SetAsync(harness, true);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("time"));
    }

    [TestMethod]
    public async Task Chain_IsStartedAndEndsAsAWhole()
    {
        await using var harness = new ManagerHarness(Service("a", waitFor: ["b-ok"]), Service("b", waitFor: ["c-ok"], sets: ["b-ok"]), Service("c", sets: ["c-ok"]));
        await harness.ConnectAsync("a");
        CollectionAssert.AreEqual(new[] { "launch c" }, harness.Launcher.Journal);
        await harness.ProcessAsync("c", static process => process.End(signal: 11));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        StringAssert.EndsWith(harness.Events[^1], "of the service 'b': It waits for the condition 'c-ok' of the service 'c': The process was ended by the signal 11 (SIGSEGV).");

        // The next call reaches a service at the end that somebody has stopped meanwhile.
        await harness.RunAsync(static manager => manager.StopAsync("c"));
        await harness.ConnectAsync("a");
        await harness.RunAsync(static manager => manager.SetCondition("c-ok", true, "c"));
        await harness.RunAsync(static manager => manager.SetCondition("b-ok", true, "b"));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task PlanWithAMistake_LetsNobodyWait()
    {
        await using var harness = new ManagerHarness(Service("a", waitFor: ["b-ok"], sets: ["a-ok"]), Service("b", waitFor: ["a-ok"], sets: ["b-ok"]), Service("c", waitFor: ["nothing"]));
        StringAssert.EndsWith(await harness.ConnectAsync("a"), "Services wait for each other.");
        Assert.AreEqual("It waits for the condition 'nothing', which no service sets.", await harness.ConnectAsync("c"));
        Assert.IsEmpty(harness.Launcher.Journal);
    }

    private static ManagerHarness Create() => new(Service("network", sets: ["online"]), Service("time", waitFor: ["online"]));

    private static Task SetAsync(ManagerHarness harness, bool value) => harness.RunAsync(manager => manager.SetCondition("online", value, "network"));
}
