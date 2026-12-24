// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>A start with settings that are not saved: only one process gets them, and its end is no failure of the service.</summary>
[TestClass]
public sealed class ServiceManagerTrialTests
{
    private const string Saved = """{"a":1}""", New = """{"a":2}""";

    private static ServiceTrial Trial() => new(static (_, _) => Task.FromResult(new Dictionary<string, string> { ["a"] = New }));

    /// <summary>Creates the machine with the service <c>a</c>, which the target requires. It runs with the saved settings.</summary>
    private static async Task<ManagerHarness> StartAsync(params ServiceEntry[] others)
    {
        ServiceEntry a = Service("a", sets: ["online"], start: ServiceStart.Boot);
        a = a with { Manifest = a.Manifest with { Settings = new(StringComparer.Ordinal) { ["a"] = JsonDocument.Parse("{}").RootElement } } };
        ServiceEntry[] all = [a, .. others];
        string[] ids = [.. all.Select(static service => service.Id)];
        var harness = new ManagerHarness(new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget { Services = ids, Required = ids } }, Services = all }, new FixedRandom(0.5));
        await harness.RunAsync(static manager =>
        {
            manager.GetSettings = static (_, _) => Task.FromResult(new Dictionary<string, string> { ["a"] = Saved });
            manager.StartTarget("test");
        });
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        return harness;
    }

    private static async Task<Task> TryAsync(ManagerHarness harness, ServiceTrial trial)
    {
        await (await harness.RunAsync(static manager => manager.StopToChangeAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        return await harness.RunAsync(manager => manager.StartChangedAsync("a", "test", trial));
    }

    /// <summary>Brings the service back, as after each trial that was not saved.</summary>
    private static async Task RestoreAsync(ManagerHarness harness)
    {
        await (await harness.RunAsync(static manager => manager.StopToChangeAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        await (await harness.RunAsync(static manager => manager.StartChangedAsync("a", "test"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual((Saved, false), Describe(harness));
    }

    private static (string, bool) Describe(ManagerHarness harness) => (harness.Launcher.Last("a").StartSettings!["a"], harness.Launcher.Last("a").IsTrial);

    [TestMethod]
    public async Task OnlyOneProcess_GetsTheSettings()
    {
        await using ManagerHarness harness = await StartAsync();
        Assert.AreEqual((Saved, false), Describe(harness));
        ServiceTrial trial = Trial();
        await harness.AdvanceAsync(1);
        TimeSpan now = harness.Time.SinceBoot;
        await (await TryAsync(harness, trial)).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual((New, true), Describe(harness));
        Assert.AreEqual(now, new TimeSpan(trial.ReadyAt!.Value));
        Assert.IsTrue(await harness.RunAsync(manager => manager.IsReady("a", trial)));
        Assert.IsFalse(await harness.RunAsync(static manager => manager.IsReady("a", Trial())), "This is another one.");

        await RestoreAsync(harness);
        Assert.IsFalse(await harness.RunAsync(manager => manager.IsReady("a", trial)));
        Assert.IsNull(await harness.RunAsync(manager => manager.EndTrial("a", trial)));
        Assert.AreEqual("It was stopped.", await trial.Failed.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(3, harness.Launcher.Count("a"));
    }

    [TestMethod]
    public async Task SavedTrial_IsLikeEachOtherProcess()
    {
        await using ManagerHarness harness = await StartAsync();
        ServiceTrial trial = Trial();
        await (await TryAsync(harness, trial)).WaitAsync(ManagerHarness.Timeout);
        Assert.AreSame(harness.Launcher.Last("a"), await harness.RunAsync(manager => manager.EndTrial("a", trial)));
        Assert.IsNull(await harness.RunAsync(manager => manager.EndTrial("a", trial)), "This happens once.");

        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
        await harness.AdvanceAsync(1);
        Assert.AreEqual((Saved, false), Describe(harness));
        Assert.IsFalse(trial.Failed.IsCompleted);
    }

    /// <summary>However the process ends, the service waits for its saved settings, and System does not end because of a service that the target requires.</summary>
    [TestMethod]
    [DataRow("start", false, "broken")]
    [DataRow("launch", false, "no memory")]
    [DataRow("prepare", false, "no files")]
    [DataRow("settings", false, "It has not checked its settings.")]
    [DataRow("exit at the start", false, "The process has ended with the exit code 3.")]
    [DataRow("hang at the start", false, "It was not ready after 30 seconds.")]
    [DataRow("exit", true, "The process has ended with the exit code 3.")]
    [DataRow("end", true, "The process has ended with the exit code 0, and nobody has asked it to.")]
    [DataRow("hang", true, "It has not answered for 15 seconds.")]
    [DataRow("disconnect", true, "It has closed its connection to System, and its process did not end.")]
    public async Task FailedTrial_WaitsForTheSavedSettings(string failure, bool isReady, string reason)
    {
        await using ManagerHarness harness = await StartAsync();
        ServiceTrial trial = failure != "settings" ? Trial() : new ServiceTrial(static (_, _) => throw new TimeoutException("It has not checked its settings."));
        if (failure == "prepare") harness.Launcher.OnPrepare = static async _ => { await Task.Yield(); throw new IOException("no files"); };
        harness.Launcher.Prepare = process => process.OnStart = failure switch
        {
            "start" => static () => FakeProcess.Fail("broken"),
            "launch" => throw new IOException("no memory"),
            "exit at the start" => () => { process.End(exitCode: 3); return FakeProcess.Never(); },
            "hang at the start" => FakeProcess.Never,
            _ => static () => Task.CompletedTask,
        };
        Task started = await TryAsync(harness, trial);
        harness.Launcher.Prepare = null;
        harness.Launcher.OnPrepare = null;
        if (isReady)
        {
            await started.WaitAsync(ManagerHarness.Timeout);
            await harness.ProcessAsync("a", process =>
            {
                if (failure == "hang") process.OnPing = FakeProcess.Never;
                else if (failure == "disconnect") process.Disconnect(null);
                else process.End(exitCode: failure == "exit" ? 3 : 0);
            });
        }
        int launched = harness.Launcher.Count("a");
        for (int i = 0; i < 120; i++)
        {
            Assert.IsNull((await harness.RunAsync(static manager => manager.GetTargetStatus())).FailedService);
            await harness.AdvanceAsync(1);
        }
        Assert.AreEqual(reason, await trial.Failed.WaitAsync(ManagerHarness.Timeout));
        if (!isReady) Assert.AreEqual(reason, await GetFailureAsync(started));
        Assert.AreEqual((launched, ServiceState.Stopped), (harness.Launcher.Count("a"), await harness.GetStateAsync("a")));
        Assert.AreEqual(0, (await harness.GetStatusAsync("a")).Restarts);

        // Whoever asks for it now gets the process with the saved settings.
        Assert.IsNull(await harness.ConnectAsync("a"));
        await harness.AdvanceAsync(100);
        Assert.AreEqual((1, launched), (harness.GetWaiting("a"), harness.Launcher.Count("a")));
        await RestoreAsync(harness);
        Assert.AreEqual(0, harness.GetWaiting("a"));
        Assert.IsTrue((await harness.RunAsync(static manager => manager.GetTargetStatus())).IsReady);
    }

    [TestMethod]
    public async Task ServiceThatWaitsForItsCondition_IsNoReasonToEndSystem()
    {
        await using ManagerHarness harness = await StartAsync(Service("b", waitFor: ["online"], start: ServiceStart.Boot));
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("b"));
        ServiceTrial trial = Trial();
        Task stopped = await harness.RunAsync(static manager => manager.StopToChangeAsync("a"));
        Assert.IsTrue(stopped.IsCompleted);
        Assert.AreEqual(new TargetStatus(false, null, null), await harness.RunAsync(static manager => manager.GetTargetStatus()));
        await await harness.RunAsync(manager => manager.StartChangedAsync("a", "test", trial));
        await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
        Assert.AreEqual(new TargetStatus(false, null, null), await harness.RunAsync(static manager => manager.GetTargetStatus()));
        await RestoreAsync(harness);
        await harness.RunAsync(static manager => manager.SetCondition("online", true, "a"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("b"));
    }

    /// <summary>The service that sets its condition has failed for good, so the old values do not bring it back either.</summary>
    [TestMethod]
    public async Task PendingStartsLearnThatRecoveryCannotStart()
    {
        await using ManagerHarness harness = await StartAsync(Service("b", waitFor: ["online"]));
        await harness.RunAsync(static manager => manager.SetCondition("online", true, "a"));
        await await harness.RunAsync(static manager => manager.StartAsync("b", "test"));
        await await harness.RunAsync(static manager => manager.StopToChangeAsync("b"));
        Assert.IsNull(await harness.ConnectAsync("b"));
        Task pending = await harness.RunAsync(static manager => manager.StartAsync("b", "test"));
        harness.Launcher.Prepare = static _ => throw new IOException("No network.");
        await harness.ProcessAsync("a", static process => process.End(signal: 9));
        await harness.AdvanceAsync(10);
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));
        Task restore = await harness.RunAsync(static manager => manager.StartChangedAsync("b", "test"));
        string failure = await GetFailureAsync(restore);
        Assert.AreEqual(0, harness.GetWaiting("b"));
        Assert.AreEqual(failure, await GetFailureAsync(pending));
    }

    /// <summary>The service that sets the condition can be stopped, and the trial then has no process at all.</summary>
    [TestMethod]
    public async Task TrialThatNeverStarts_CanBeGivenUp()
    {
        await using ManagerHarness harness = await StartAsync();
        var prepared = new TaskCompletionSource();
        harness.Launcher.OnPrepare = _ => prepared.Task;
        ServiceTrial trial = Trial();
        Task started = await TryAsync(harness, trial);
        await harness.AdvanceAsync(10);
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("a"));
        await (await harness.RunAsync(static manager => manager.StopToChangeAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("It was stopped.", await GetFailureAsync(started));
        Task restored = await harness.RunAsync(static manager => manager.StartChangedAsync("a", "test"));
        prepared.SetResult();
        await harness.SettleAsync();
        await restored.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual((Saved, false), Describe(harness));
    }

    [TestMethod]
    public async Task ProcessThatDoesNotDie_GetsNoSecondOne()
    {
        await using ManagerHarness harness = await StartAsync();
        ServiceTrial trial = Trial();
        await (await TryAsync(harness, trial)).WaitAsync(ManagerHarness.Timeout);
        FakeProcess process = harness.Launcher.Last("a");
        process.IsKillIgnored = true;
        process.OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await harness.RunAsync(static manager => manager.StopToChangeAsync("a"));
        await harness.AdvanceAsync(20);
        Assert.AreEqual(ServiceManager.HangsInKernelReason, await GetFailureAsync(stopped, JsonRpcErrorCodes.WrongState));
        Assert.AreEqual(ServiceManager.HangsInKernelReason, await trial.Failed.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(ServiceManager.HangsInKernelReason, await GetFailureAsync(await harness.RunAsync(static manager => manager.StartChangedAsync("a", "test"))));
        Assert.AreEqual(2, harness.Launcher.Count("a"));

        // From here on it is like after each other process that hangs.
        Assert.AreEqual("a", (await harness.RunAsync(static manager => manager.GetTargetStatus())).FailedService);
        process.End(signal: 9);
        await harness.SettleAsync();
        await (await harness.RunAsync(static manager => manager.StartAsync("a", "test"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual((Saved, false), Describe(harness));
    }

    /// <summary>The end of the machine waits for nothing, and nothing can be saved from its beginning on.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task EndOfTheMachine(bool hasProcess)
    {
        await using ManagerHarness harness = await StartAsync();
        ServiceTrial trial = Trial();
        if (hasProcess) await (await TryAsync(harness, trial)).WaitAsync(ManagerHarness.Timeout);
        else await (await harness.RunAsync(static manager => manager.StopToChangeAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        if (hasProcess) harness.Launcher.Last("a").OnStop = static (_, _) => FakeProcess.Never();
        else Assert.IsNull(await harness.ConnectAsync("a"));
        Task stopped = await harness.RunAsync(static manager => manager.StopAllAsync([], keepsLog: false, CancellationToken.None));
        Assert.IsFalse(await harness.RunAsync(manager => manager.IsReady("a", trial)));
        Assert.IsNull(await harness.RunAsync(manager => manager.EndTrial("a", trial)));
        await harness.AdvanceAsync(10);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("The machine stops.", await GetFailureAsync(await harness.RunAsync(static manager => manager.StartChangedAsync("a", "test"))));
        Assert.AreEqual(hasProcess ? 2 : 1, harness.Launcher.Count("a"));
        if (hasProcess) Assert.AreEqual("It was stopped.", await trial.Failed.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(0, harness.GetWaiting("a"));
    }
}
