// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Another plan while the services run, and what happens to those who ask for a service at this moment.</summary>
[TestClass]
public sealed class ServiceManagerChangingTests
{
    [TestMethod]
    public async Task ClientsThatComeMeanwhile_WaitForTheNewVersion()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"));
        await harness.ConnectAsync("a");
        await harness.ConnectAsync("b");
        await StopToChangeAsync(harness, "a");
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.IsNull(await harness.ConnectAsync("a"));
        Task byHand = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        await harness.AdvanceAsync(100);
        Assert.AreEqual(1, harness.Launcher.Count("a"), "It waits for the change.");
        Assert.IsFalse(byHand.IsCompleted);

        await ChangeAsync(harness, Service("a") with { Path = "/new/a" });
        await byHand.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual((2, 0, "/new/a"), (harness.Launcher.Count("a"), harness.GetWaiting("a"), harness.Manager.Plan.Find("a")!.Path));
        Assert.AreEqual(1, harness.Launcher.Count("b"), "The others go on.");
        Assert.AreEqual(2, (await harness.RunAsync(static manager => manager.GetBootTrace())).Services.Length);
    }

    [TestMethod]
    public async Task ClientThatAsksWhileItStops_WaitsForTheNewVersion()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStop = static (_, _) => Task.CompletedTask;
        await harness.ConnectAsync("a");
        Task stopped = await harness.RunAsync(static manager => manager.StopToChangeAsync("a"));
        Assert.IsNull(await harness.ConnectAsync("a"));
        await harness.ProcessAsync("a", static process => process.End(exitCode: 0));
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(1, harness.Launcher.Count("a"));

        await ChangeAsync(harness, Service("a"));
        Assert.AreEqual((2, 0), (harness.Launcher.Count("a"), harness.GetWaiting("a")));
    }

    [TestMethod]
    public async Task ServiceThatNobodyAskedFor_StaysStopped()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await StopToChangeAsync(harness, "a");
        await ChangeAsync(harness, Service("a"));
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.IsNull(await harness.ConnectAsync("a"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task ChangedService_HasNoFailuresYet()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("broken");
        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(30);
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));

        await StopToChangeAsync(harness, "a");
        await ChangeAsync(harness, Service("a"));
        harness.Launcher.Prepare = null;
        Assert.IsNull(await harness.ConnectAsync("a"));
        ServiceExplanation why = await harness.ExplainAsync("a");
        Assert.AreEqual((ServiceState.Ready, null, 0), (why.Status.State, why.LastFailure, why.Status.Restarts));
    }

    [TestMethod]
    public async Task ChangedService_IsNotGivenUp_BecauseTheOldVersionHung()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => (process.OnStart, process.IsAbortIgnored) = (FakeProcess.Never, true);
        await harness.ConnectAsync("a");
        for (int i = 0; i < 4; i++) await harness.AdvanceAsync(41);
        Assert.AreEqual((ServiceState.Starting, 4), ((await harness.GetStatusAsync("a")).State, (await harness.GetStatusAsync("a")).Restarts));

        await StopToChangeAsync(harness, "a");
        await ChangeAsync(harness, Service("a"));
        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(40);
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"), "It is its first failure.");
    }

    [TestMethod]
    public async Task ServiceThatWaitsForItsCondition_GetsItFromTheNewVersion()
    {
        await using var harness = new ManagerHarness(Service("network", sets: ["online"]), Service("time", waitFor: ["online"]));
        await harness.ConnectAsync("network");
        await StopToChangeAsync(harness, "network");
        Assert.IsNull(await harness.ConnectAsync("time"), "The setter comes back, so there is no reason to refuse it.");
        await ChangeAsync(harness, Service("network", sets: ["online"]));
        await harness.RunAsync(static manager => manager.SetCondition("online", true, "network"));
        Assert.AreEqual((ServiceState.Ready, 0), (await harness.GetStateAsync("time"), harness.GetWaiting("time")));
    }

    /// <summary>System ends when a required service cannot start. A deployment replaces the service that this one waits for, and starts it a moment later.</summary>
    [TestMethod]
    public async Task RequiredServiceThatWaitsForTheChangedOne_HasNotFailed()
    {
        await using var harness = new ManagerHarness(new BootPlan
        {
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = ["network", "time"], Required = ["time"] } },
            Services = [Service("network", sets: ["online"]), Service("time", waitFor: ["online"])],
        }, new FixedRandom(0.5));
        string? failure = null;
        await harness.RunAsync(manager =>
        {
            manager.StartTarget("test");
            manager.Changed += () => failure ??= manager.GetTargetStatus().Reason;
        });
        Assert.AreEqual((ServiceState.Ready, ServiceState.Waiting), (await harness.GetStateAsync("network"), await harness.GetStateAsync("time")));

        await StopToChangeAsync(harness, "network");
        await ChangeAsync(harness, Service("network", sets: ["online"]));
        Assert.IsNull(failure);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("network"), "Somebody still waits for it.");
        await harness.RunAsync(static manager => manager.SetCondition("online", true, "network"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("time"));
        Assert.IsNull(failure);
    }

    [TestMethod]
    public async Task ServicesComeAndGo()
    {
        ServiceEntry a = Service("a");
        await using var harness = new ManagerHarness(a);
        await ChangeToAsync(harness, a, Service("b", sets: ["online"]));
        Assert.IsNull(await harness.ConnectAsync("b"));
        await harness.RunAsync(static manager => manager.SetCondition("online", true, "b"));

        await StopToChangeAsync(harness, "b");
        Task byHand = await harness.RunAsync(static manager => manager.StartAsync("b", "developer"));
        await ChangeToAsync(harness, a);
        Assert.AreEqual("It was removed.", await GetFailureAsync(byHand));
        Assert.HasCount(1, await harness.RunAsync(static manager => manager.List()));
        await harness.RunAsync(static manager =>
        {
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, Assert.ThrowsExactly<JsonRpcException>(() => manager.Request("b", StartReason.Demand, "client")).Code);
            Assert.IsFalse(manager.IsHanging("b"));
        });
    }

    [TestMethod]
    public async Task ServiceThatRuns_CannotBeReplaced()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        ServiceEntry before = harness.Manager.Plan.Find("a")!;
        await harness.RunAsync(manager => Assert.ThrowsExactly<InvalidOperationException>(() => manager.ChangePlan(manager.Plan with { Services = [Service("a")] }, manager.Policy)));
        Assert.AreSame(before, harness.Manager.Plan.Find("a"));
    }

    [TestMethod]
    public async Task ProcessThatDoesNotDie_KeepsItsVersion()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => (process.OnStop, process.IsKillIgnored) = (static (_, _) => FakeProcess.Never(), true);
        await harness.ConnectAsync("a");
        Task stopped = await harness.RunAsync(static manager => manager.StopToChangeAsync("a"));
        await harness.AdvanceAsync(30);
        Assert.AreEqual(ServiceManager.HangsInKernelReason, await GetFailureAsync(stopped, JsonRpcErrorCodes.WrongState));
        await harness.RunAsync(static manager => manager.ChangePlan(manager.Plan, manager.Policy));
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task EndOfTheMachine_EndsThoseWhoWaitForTheChange()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await StopToChangeAsync(harness, "a");
        await harness.ConnectAsync("a");
        await (await harness.RunAsync(static manager => manager.StopAllAsync([], keepsLog: false, CancellationToken.None))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(0, harness.GetWaiting("a"));
        await ChangeAsync(harness, Service("a"));
        Assert.AreEqual(1, harness.Launcher.Count("a"));
    }

    private static async Task StopToChangeAsync(ManagerHarness harness, string service) => await (await harness.RunAsync(manager => manager.StopToChangeAsync(service))).WaitAsync(ManagerHarness.Timeout);

    private static Task ChangeAsync(ManagerHarness harness, ServiceEntry changed) => ChangeToAsync(harness, [.. harness.Manager.Plan.Services.Where(service => service.Id != changed.Id), changed]);

    private static Task ChangeToAsync(ManagerHarness harness, params ServiceEntry[] services) => harness.RunAsync(manager => manager.ChangePlan(manager.Plan with { Services = services }, manager.Policy));
}
