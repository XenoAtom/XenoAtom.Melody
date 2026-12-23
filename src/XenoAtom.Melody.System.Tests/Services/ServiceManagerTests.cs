// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The life of one service: each arrow of the diagram, each delay, and each way in which a process or a waiting call ends.</summary>
[TestClass]
public sealed class ServiceManagerTests
{
    [TestMethod]
    public async Task Demand_StartsTheService()
    {
        await using var harness = new ManagerHarness(Service("a"));
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.IsNull(await harness.ConnectAsync("a", "b"));

        ServiceStatus status = await harness.GetStatusAsync("a");
        Assert.AreEqual(new ServiceStatus("a", "1.0.0", ServiceState.Ready, harness.Time.GetUtcNow(), 100, 0), status);
        CollectionAssert.AreEqual(new[] { "ready a" }, harness.Events);
        ServiceExplanation explanation = await harness.ExplainAsync("a");
        Assert.AreEqual((StartReason.Demand, "b"), (explanation.Reason, explanation.RequestedBy));
        Assert.IsNull(explanation.LastFailure);
        Assert.AreSame(harness.Launcher.Last("a"), await harness.RunAsync(static manager => manager.GetReadyProcess("a")));
    }

    [TestMethod]
    public async Task FirstReason_IsKept_AlsoAfterARestart()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        await harness.ConnectAsync("a", "first");
        await harness.ConnectAsync("a", "second");
        Assert.AreEqual(2, harness.GetWaiting("a"));
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual(2, harness.Launcher.Count("a"));
        Assert.AreEqual("first", (await harness.ExplainAsync("a")).RequestedBy);
    }

    [TestMethod]
    public async Task Target_StartsWhatStartsAtTheBoot_AndWhatItRequires()
    {
        var plan = new BootPlan
        {
            DefaultTarget = "desktop",
            Targets = new() { ["desktop"] = new PlannedTarget { Services = ["boot", "demand", "required"], Required = ["required"] }, ["empty"] = new PlannedTarget() },
            Services = [Service("boot", start: ServiceStart.Boot), Service("demand"), Service("other", start: ServiceStart.Boot), Service("required")],
        };
        await using var harness = new ManagerHarness(plan, new FixedRandom(0.5));
        Assert.AreEqual(default, await harness.RunAsync(static manager => manager.GetTargetStatus()));
        harness.Launcher.Prepare = static process => process.OnStart = process.Attempt == 1 && process.Id == "required" ? FakeProcess.Never : process.OnStart;
        await harness.RunAsync(static manager => manager.StartTarget("desktop"));

        CollectionAssert.AreEqual(new[] { "launch boot", "launch required" }, harness.Launcher.Journal);
        ServiceExplanation explanation = await harness.ExplainAsync("boot");
        Assert.AreEqual((StartReason.Boot, "desktop"), (explanation.Reason, explanation.RequestedBy));
        Assert.AreEqual(new TargetStatus(false, null, null), await harness.RunAsync(static manager => manager.GetTargetStatus()));

        // It fails once, which is not the end.
        await harness.ProcessAsync("required", static process => process.End(exitCode: 1));
        Assert.AreEqual(new TargetStatus(false, null, null), await harness.RunAsync(static manager => manager.GetTargetStatus()));
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual(new TargetStatus(true, null, null), await harness.RunAsync(static manager => manager.GetTargetStatus()));

        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => harness.RunAsync(static manager => manager.StartTarget("nothing")).GetAwaiter().GetResult()).Message, "desktop, empty");
    }

    [TestMethod]
    public async Task RequiredService_ThatFails_IsNamedWithTheReason()
    {
        var plan = new BootPlan
        {
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = ["a", "b"], Required = ["a", "b"] } },
            Services = [Service("a"), Service("b", waitFor: ["ok"]), Service("c", sets: ["ok"])],
        };
        await using var harness = new ManagerHarness(plan, new FixedRandom(0.5));
        harness.Launcher.Prepare = static process => process.OnStart = process.Id == "c" ? static () => FakeProcess.Fail("no disk") : process.OnStart;
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        for (int i = 0; i < 5; i++)
        {
            await harness.ProcessAsync("c", static process => process.End(exitCode: 1));
            await harness.AdvanceAsync(3);
        }
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("c"));
        TargetStatus status = await harness.RunAsync(static manager => manager.GetTargetStatus());
        Assert.IsFalse(status.IsReady);
        Assert.AreEqual("b", status.FailedService);
        Assert.AreEqual("It waits for the condition 'ok' of the service 'c': It has failed 5 times in 60 seconds, the last time with: no disk", status.Reason);
    }

    [TestMethod]
    public async Task Delay_DoublesUpTo10Seconds()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        double[] delays = [0.1, 0.2, 0.4, 0.8, 1.6, 3.2, 6.4, 10, 10];
        for (int i = 0; i < delays.Length; i++)
        {
            // Not so fast that it is the fifth in 60 seconds, and not so slow that it begins again. It works until then, so nobody gives it up.
            await harness.AdvanceAsync(18);
            await harness.ProcessAsync("a", static process => process.End(signal: 11));
            ServiceExplanation explanation = await harness.ExplainAsync("a");
            Assert.AreEqual(ServiceState.Backoff, explanation.Status.State);
            Assert.IsNull(explanation.Status.ProcessId);
            Assert.AreEqual("The process was ended by the signal 11 (SIGSEGV).", explanation.LastFailure);
            Assert.AreEqual(harness.Time.GetUtcNow() + TimeSpan.FromSeconds(delays[i]), explanation.NextAttempt);

            await harness.AdvanceAsync(TimeSpan.FromSeconds(delays[i]) - TimeSpan.FromTicks(1));
            Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
            await harness.AdvanceAsync(TimeSpan.FromTicks(1));
            Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
            Assert.AreEqual(i + 1, (await harness.GetStatusAsync("a")).Restarts);
            Assert.AreEqual(i + 2, harness.Launcher.Last("a").Attempt);
        }
    }

    [TestMethod]
    [DataRow(59.9, 200)]
    [DataRow(60.0, 100)]
    public async Task Delay_BeginsAgainAfter60SecondsWithoutAFailure(double seconds, double delay)
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await harness.AdvanceAsync(seconds);
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        Assert.AreEqual(harness.Time.GetUtcNow().AddMilliseconds(delay), (await harness.ExplainAsync("a")).NextAttempt);
    }

    [TestMethod]
    [DataRow(0.0, 80)]
    [DataRow(1.0, 120)]
    public async Task Delay_IsUpTo20PercentShorterOrLonger(double random, double delay)
    {
        await using var harness = new ManagerHarness(new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new() }, Services = [Service("a")] }, new FixedRandom(random));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        Assert.AreEqual(harness.Time.GetUtcNow().AddMilliseconds(delay), (await harness.ExplainAsync("a")).NextAttempt);
    }

    [TestMethod]
    public async Task FifthFailure_IsTheLast_UntilSomebodyStartsItByHand()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("no disk");
        await harness.ConnectAsync("a");
        for (int i = 1; i <= 5; i++)
        {
            Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
            Assert.AreEqual(0, harness.GetWaiting("a"));
            Assert.IsNull(await harness.ConnectAsync("a", "a client that comes before the process has ended"));
            await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
            Assert.AreEqual(i, harness.Launcher.Count("a"));
            Assert.AreEqual(i < 5 ? ServiceState.Backoff : ServiceState.Failed, await harness.GetStateAsync("a"));
            Assert.AreEqual(i < 5 ? 1 : 0, harness.GetWaiting("a"));
            if (i < 5) await harness.AdvanceAsync(TimeSpan.FromMilliseconds(100 << (i - 1)));
        }

        const string Reason = "It has failed 5 times in 60 seconds, the last time with: no disk";
        Assert.AreEqual(Reason, await harness.ConnectAsync("a"));
        Assert.AreEqual(Reason, await harness.RunAsync(static manager => manager.Request("a", StartReason.Boot, "test")));
        await harness.AdvanceAsync(1000);
        Assert.AreEqual(Reason, await harness.ConnectAsync("a"));
        Assert.AreEqual(5, harness.Launcher.Count("a"));
        await await harness.RunAsync(static manager => manager.StopAsync("a"));
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));

        // By hand it gets five new ones.
        for (int i = 1; i <= 5; i++)
        {
            if (i == 1) Assert.AreEqual("no disk", await GetFailureAsync(await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))));
            Assert.AreEqual(5 + i, harness.Launcher.Count("a"));
            await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
            Assert.AreEqual(i < 5 ? ServiceState.Backoff : ServiceState.Failed, await harness.GetStateAsync("a"));
            if (i < 5) await harness.AdvanceAsync(TimeSpan.FromMilliseconds(100 << (i - 1)));
        }
        Assert.AreEqual((StartReason.Hand, "developer"), ((await harness.ExplainAsync("a")).Reason, (await harness.ExplainAsync("a")).RequestedBy));

        harness.Launcher.Prepare = null;
        await (await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        Assert.AreEqual("no disk", (await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    [DataRow("start", 40, "It was not ready after 30 seconds.")]
    [DataRow("ping", 30, "It has not answered for 15 seconds.")]
    [DataRow("crash", 20, "The process was ended by the signal 11 (SIGSEGV).")]
    public async Task ServiceThatNeverWorks_IsGivenUp_HoweverSlowlyItFails(string how, int seconds, string failure)
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = process =>
        {
            if (how == "ping") process.OnPing = FakeProcess.Never;
            else process.OnStart = FakeProcess.Never;
            process.IsAbortIgnored = true;
        };
        await harness.ConnectAsync("a");
        for (int i = 1; i <= 10; i++)
        {
            Assert.AreEqual(i, harness.Launcher.Count("a"));
            await harness.AdvanceAsync(seconds);
            if (how == "crash") await harness.ProcessAsync("a", static process => process.End(signal: 11));
            if (i % 5 > 0)
            {
                Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"), $"Failure {i}");
                await harness.AdvanceAsync(TimeSpan.FromMilliseconds(100 << (i % 5 - 1)));
                continue;
            }

            Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"), $"Failure {i}");
            Assert.AreEqual($"It has failed 5 times in a row, the last time with: {failure}", await harness.ConnectAsync("a"));
            await harness.AdvanceAsync(1000);
            Assert.AreEqual(i, harness.Launcher.Count("a"));

            // By hand it gets five new ones.
            if (i == 5) Assert.IsNull(await harness.RunAsync(static manager => manager.Request("a", StartReason.Hand, "developer")));
        }
    }

    [TestMethod]
    [DataRow(4.9, ServiceState.Failed)]
    [DataRow(5.0, ServiceState.Backoff)]
    public async Task FailuresInARow_BeginAgain_WhenTheServiceHasAnswered(double seconds, ServiceState state)
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        await harness.ConnectAsync("a");
        for (int i = 1; i <= 4; i++)
        {
            await harness.AdvanceAsync(30);
            if (i == 4) harness.Launcher.Prepare = null;
            await harness.AdvanceAsync(TimeSpan.FromMilliseconds(100 << (i - 1)));
        }

        // The first question comes 5 seconds after it was ready.
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        await harness.AdvanceAsync(seconds);
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        Assert.AreEqual(state, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reason_OfAService_IsShortAndDoesNotControlATerminal(bool isReady)
    {
        string reason = "No disk.\n\u001b[2J" + new string('x', 50_000);
        await using var harness = new ManagerHarness(Service("a"));
        if (!isReady) harness.Launcher.Prepare = process => process.OnStart = () => FakeProcess.Fail(reason);
        await harness.ConnectAsync("a");
        if (isReady) await harness.ProcessAsync("a", process => process.Disconnect(reason));
        string failure = (await harness.ExplainAsync("a")).LastFailure!;
        Assert.StartsWith("No disk.  [2Jxxx", failure);
        Assert.IsLessThan(1100, failure.Length);
        await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
        Assert.AreEqual(failure, (await harness.ExplainAsync("a")).LastFailure);
        Assert.IsTrue(harness.Events.All(static text => text.Length < 1200 && !text.Any(char.IsControl)));
    }

    [TestMethod]
    public async Task ExitCode0_IsAFailure_WhenNobodyHasAskedForIt()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.EndWithoutDisconnect(exitCode: 0));
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
        Assert.AreEqual("down a: The process has ended with the exit code 0, and nobody has asked it to.", harness.Events[^1]);
        Assert.AreEqual(1, harness.Events.Count(static text => text.StartsWith("down", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "In the order of a machine")]
    [DataRow(false, DisplayName = "The end of the connection is not seen")]
    public async Task App_MayEndByItself(bool isSeen)
    {
        await using var harness = new ManagerHarness(App("app"));
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("app"));
        if (isSeen) await harness.ProcessAsync("app", static process => process.Disconnect(null));
        await harness.ProcessAsync("app", static process => process.EndWithoutDisconnect(exitCode: 0));
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("app"));
        Assert.IsNull((await harness.ExplainAsync("app")).LastFailure);
        Assert.AreEqual("down app: It has ended by itself.", harness.Events[^1]);

        // It stays so, until somebody wants it again. This is no restart after a failure.
        await harness.AdvanceAsync(100);
        Assert.AreEqual(1, harness.Launcher.Count("app"));
        await await harness.RunAsync(static manager => manager.StartAsync("app", "developer"));
        Assert.AreEqual((ServiceState.Ready, 0), ((await harness.GetStatusAsync("app")).State, (await harness.GetStatusAsync("app")).Restarts));
    }

    [TestMethod]
    public async Task App_ThatEndsBeforeItIsReady_EndsTheStart()
    {
        await using var harness = new ManagerHarness(App("app"));
        harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        Task first = await harness.RunAsync(static manager => manager.StartAsync("app", "first"));
        await harness.ProcessAsync("app", static process => process.End(exitCode: 0));
        Assert.AreEqual("It has ended by itself.", await GetFailureAsync(first));
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("app"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AppThatFails_StartsAgainOnlyInItsTarget(bool isInTarget)
    {
        var plan = new BootPlan
        {
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = isInTarget ? ["app"] : [] }, ["other"] = new PlannedTarget { Services = ["app"] } },
            Services = [App("app")],
        };
        await using var harness = new ManagerHarness(plan, new FixedRandom(0.5));
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        await await harness.RunAsync(static manager => manager.StartAsync("app", "developer"));
        await harness.ProcessAsync("app", static process => process.End(signal: 11));
        Assert.AreEqual(isInTarget ? ServiceState.Backoff : ServiceState.Stopped, await harness.GetStateAsync("app"));
        Assert.AreEqual("The process was ended by the signal 11 (SIGSEGV).", (await harness.ExplainAsync("app")).LastFailure);
        await harness.AdvanceAsync(1);
        Assert.AreEqual(isInTarget ? 2 : 1, harness.Launcher.Count("app"));

        // The same for one that cannot even be created.
        harness.Launcher.Prepare = static _ => throw new IOException("no memory");
        await harness.RunAsync(static manager => { _ = manager.StopAsync("app"); });
        Task started = await harness.RunAsync(static manager => manager.StartAsync("app", "developer"));
        Assert.AreEqual("no memory", await GetFailureAsync(started));
        Assert.AreEqual(isInTarget ? ServiceState.Backoff : ServiceState.Stopped, await harness.GetStateAsync("app"));
    }

    [TestMethod]
    public async Task AppThatEnds_WhileSomebodyStartsIt_StartsAgain()
    {
        await using var harness = new ManagerHarness(App("app"));
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        await harness.ProcessAsync("app", static process => process.Disconnect(null));
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("app"));
        Task second = await harness.RunAsync(static manager => manager.StartAsync("app", "developer"));
        await harness.ProcessAsync("app", static process => process.EndWithoutDisconnect(exitCode: 0));
        await second.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(2, harness.Launcher.Count("app"));
    }

    [TestMethod]
    public async Task AppThatDoesNotEnd_AfterItHasClosedItsConnection_IsAFailure()
    {
        await using var harness = new ManagerHarness(App("app"));
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        await harness.ProcessAsync("app", static process => process.Disconnect(null));
        await harness.AdvanceAsync(3);
        CollectionAssert.AreEqual(new[] { "launch app", "kill app" }, harness.Launcher.Journal);
        Assert.AreEqual("It has closed its connection to System, and its process did not end.", (await harness.ExplainAsync("app")).LastFailure);
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("app"));
    }

    [TestMethod]
    public async Task Launch_ThatThrows_IsAFailure()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static _ => throw new IOException("no memory");
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        Assert.AreEqual("no memory", await GetFailureAsync(started));
        CollectionAssert.AreEqual(new[] { "down a: no memory" }, harness.Events);
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));

        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(100);
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        Assert.HasCount(5, harness.Events);
    }

    [TestMethod]
    public async Task Preparation_ThatTakesTime_LetsTheServiceWait()
    {
        await using var harness = new ManagerHarness(Service("a"));
        // Completed on the loop, so that the manager has seen it when the call returns.
        var prepared = new TaskCompletionSource();
        int calls = 0;
        harness.Launcher.OnPrepare = _ => ++calls == 1 ? prepared.Task : Task.CompletedTask;
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));

        // A large tree of data takes as long as it takes: there is no limit as for a start.
        await harness.AdvanceAsync(60);
        Assert.AreEqual(ServiceState.Waiting, await harness.GetStateAsync("a"));
        Assert.AreEqual(0, harness.Launcher.Count("a"));
        Assert.IsFalse(started.IsCompleted);

        await harness.RunAsync(_ => prepared.SetResult());
        await started.WaitAsync(ManagerHarness.Timeout);
        CollectionAssert.AreEqual(new[] { "prepare a", "prepare a", "launch a" }, harness.Launcher.Journal);
        Assert.AreEqual(1, harness.Launcher.Last("a").Attempt);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "At once")]
    [DataRow(true, DisplayName = "Later")]
    public async Task Preparation_ThatFails_IsAFailedStart(bool isLater)
    {
        await using var harness = new ManagerHarness(Service("a"));
        var prepared = new TaskCompletionSource();
        int calls = 0;
        harness.Launcher.OnPrepare = _ => ++calls > 1 ? Task.CompletedTask : isLater ? prepared.Task : throw new IOException("Its data belongs to the user 7.");
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        if (isLater) await harness.RunAsync(_ => prepared.SetException(new IOException("Its data belongs to the user 7.")));

        Assert.AreEqual("Its data belongs to the user 7.", await GetFailureAsync(started));
        CollectionAssert.AreEqual(new[] { "down a: Its data belongs to the user 7." }, harness.Events);
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
        Assert.AreEqual(0, harness.Launcher.Count("a"));

        // It is an attempt as a failed launch is: the next one counts as a restart.
        await harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        Assert.AreEqual((2, 1), (harness.Launcher.Last("a").Attempt, (await harness.GetStatusAsync("a")).Restarts));
    }

    [TestMethod]
    public async Task Stop_DuringThePreparation_LaunchesNothing()
    {
        await using var harness = new ManagerHarness(Service("a"));
        var prepared = new TaskCompletionSource();
        harness.Launcher.OnPrepare = _ => prepared.Task;
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await GetFailureAsync(started);

        await harness.RunAsync(_ => prepared.SetResult());
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        CollectionAssert.AreEqual(new[] { "prepare a" }, harness.Launcher.Journal);
    }

    [TestMethod]
    public async Task Start_ThatTakes30Seconds_IsAHang()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process =>
        {
            process.OnStart = FakeProcess.Never;
            process.IsAbortIgnored = true;
        };
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        await harness.AdvanceAsync(29.9);
        Assert.IsFalse(started.IsCompleted);
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual("It was not ready after 30 seconds.", await GetFailureAsync(started));
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
        CollectionAssert.AreEqual(new[] { "launch a", "abort a" }, harness.Launcher.Journal);

        await harness.AdvanceAsync(9.9);
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
        await harness.AdvanceAsync(0.1);
        CollectionAssert.AreEqual(new[] { "launch a", "abort a", "kill a" }, harness.Launcher.Journal);
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
        Assert.AreEqual("It was not ready after 30 seconds.", (await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    public async Task Start_ThatExceedsTheDeadlineOfTheConnection_IsAHangToo()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("too late", JsonRpcErrorCodes.DeadlineExceeded);
        await harness.ConnectAsync("a");
        CollectionAssert.AreEqual(new[] { "launch a", "abort a" }, harness.Launcher.Journal);
    }

    [TestMethod]
    public async Task Ping_ComesEvery5Seconds_AndOneAtATime()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        FakeProcess process = harness.Launcher.Last("a");
        await harness.AdvanceAsync(10);

        // Two answers take 2 and 7 seconds.
        TaskCompletionSource answer = Delay(process);
        await harness.AdvanceAsync(5 + 2);
        await harness.RunAsync(_ => answer.SetResult());
        answer = Delay(process);
        await harness.AdvanceAsync(3 + 7);
        await harness.RunAsync(_ => answer.SetResult());
        process.OnPing = static () => Task.CompletedTask;
        await harness.AdvanceAsync(5);

        double[] times = [.. process.Pings.Select(static time => time.TotalSeconds - 2)];
        CollectionAssert.AreEqual(new double[] { 5, 10, 15, 20, 27, 32 }, times);

        static TaskCompletionSource Delay(FakeProcess process)
        {
            var answer = new TaskCompletionSource();
            process.OnPing = () => answer.Task;
            return answer;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Hang_IsAborted_Killed_AndReplaced(bool isPingRefused)
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        FakeProcess process = harness.Launcher.Last("a");
        process.OnPing = isPingRefused ? static () => FakeProcess.Fail("broken", JsonRpcErrorCodes.InternalError) : FakeProcess.Never;
        process.IsAbortIgnored = true;

        await harness.AdvanceAsync(5 + 14.9);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual("down a: It has not answered for 15 seconds.", harness.Events[^1]);
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
        Assert.IsNull(await harness.RunAsync(static manager => manager.GetReadyProcess("a")));
        Assert.HasCount(1, process.Pings);

        // A client that comes now waits for the next process.
        Assert.IsNull(await harness.ConnectAsync("a"));
        await harness.AdvanceAsync(9.9);
        CollectionAssert.AreEqual(new[] { "launch a", "abort a" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual(1, harness.GetWaiting("a"));
        await harness.AdvanceAsync(0.1);
        CollectionAssert.AreEqual(new[] { "launch a", "abort a", "kill a", "launch a" }, harness.Launcher.Journal);
        Assert.AreEqual("ready a", harness.Events[^1]);
        Assert.HasCount(3, harness.Events);
        Assert.AreEqual("It has not answered for 15 seconds.", (await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    public async Task Process_ThatDoesNotDie_HasNoSuccessor()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process =>
        {
            process.IsAbortIgnored = process.IsKillIgnored = true;
            process.OnPing = FakeProcess.Never;
        };
        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(5 + 15 + 10);
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
        await harness.ConnectAsync("a");
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        await GetFailureAsync(started);
        Task restarted = await harness.RunAsync(static manager => manager.RestartAsync("a", "developer"));
        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(9.9);
        Assert.AreEqual(1, harness.GetWaiting("a"));
        await harness.AdvanceAsync(0.1);

        const string Reason = "Hangs in the kernel";
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));
        Assert.AreEqual(100, (await harness.GetStatusAsync("a")).ProcessId);
        Assert.AreEqual(0, harness.GetWaiting("a"));
        Assert.AreEqual(Reason, (await harness.ExplainAsync("a")).LastFailure);
        Assert.AreEqual(Reason, await GetFailureAsync(restarted));
        Assert.AreEqual(Reason, await GetFailureAsync(stopped, JsonRpcErrorCodes.WrongState));
        Assert.AreEqual(Reason, await harness.ConnectAsync("a"));
        Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))));
        Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(static manager => manager.RestartAsync("a", "developer"))));
        Assert.AreEqual(Reason, await GetFailureAsync(await harness.RunAsync(static manager => manager.StopAsync("a")), JsonRpcErrorCodes.WrongState));
        await harness.AdvanceAsync(1000);
        Assert.AreEqual(1, harness.Launcher.Count("a"));

        // The driver answers after all. Now the device is free, and a person can start the service.
        await harness.ProcessAsync("a", static process => process.End(signal: 9));
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("a"));
        Assert.IsNull((await harness.GetStatusAsync("a")).ProcessId);
        Assert.AreEqual(Reason, await harness.ConnectAsync("a"));
        harness.Launcher.Prepare = null;
        await (await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(2, harness.Launcher.Count("a"));
    }

    [TestMethod]
    [DataRow(true, "bad packet")]
    [DataRow(true, null)]
    [DataRow(false, "bad packet")]
    [DataRow(false, null)]
    public async Task Connection_ThatEndsBeforeTheProcess_EndsTheProcessToo(bool isReady, string? reason)
    {
        await using var harness = new ManagerHarness(Service("a"));
        if (!isReady) harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        await harness.ConnectAsync("a");
        harness.Events.Clear();
        await harness.ProcessAsync("a", process => process.Disconnect(reason));
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));

        // Nobody can wait for a reason while the service was ready. During a start, a better one can come in a moment.
        Assert.HasCount(isReady || reason is not null ? 1 : 0, harness.Events);
        await harness.AdvanceAsync(2.9);
        CollectionAssert.AreEqual(new[] { "launch a" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(0.1);
        CollectionAssert.AreEqual(new[] { "launch a", "kill a" }, harness.Launcher.Journal);
        Assert.AreEqual(reason ?? "It has closed its connection to System, and its process did not end.", (await harness.ExplainAsync("a")).LastFailure);
        Assert.HasCount(1, harness.Events);
        Assert.AreEqual(0, harness.GetWaiting("a"));
        Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Crash_IsExplainedByTheSignal_AlsoWhenTheConnectionEndsFirst(bool isReady)
    {
        await using var harness = new ManagerHarness(Service("a"));
        if (!isReady) harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.Disconnect(null));
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        Assert.AreEqual("The process was ended by the signal 11 (SIGSEGV).", (await harness.ExplainAsync("a")).LastFailure);
        if (!isReady) CollectionAssert.AreEqual(new[] { "down a: The process was ended by the signal 11 (SIGSEGV)." }, harness.Events);
        await harness.AdvanceAsync(1);
        Assert.AreEqual(2, harness.Launcher.Count("a"));
    }

    [TestMethod]
    public async Task FailedStart_IsExplainedByTheService_InWhateverOrderItsEndIsSeen()
    {
        for (int order = 0; order < 6; order++)
        {
            await using var harness = new ManagerHarness(Service("a"));
            var answer = new TaskCompletionSource();
            harness.Launcher.Prepare = process => process.OnStart = () => answer.Task;
            Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
            FakeProcess process = harness.Launcher.Last("a");
            Action[] steps = [() => harness.Manager.Loop.Post(_ => answer.SetException(new JsonRpcException(1, "no disk")), null), () => process.Disconnect(null), () => process.EndWithoutDisconnect(exitCode: 1)];
            int[] permutation = [order / 2, (order / 2 + 1 + order % 2) % 3, (order / 2 + 2 - order % 2) % 3];
            await harness.RunAsync(_ => Array.ForEach(permutation, step => steps[step]()));
            Assert.AreEqual("no disk", await GetFailureAsync(started), string.Join(", ", permutation));
            CollectionAssert.AreEqual(new[] { "down a: no disk" }, harness.Events);
            Assert.AreEqual(ServiceState.Backoff, await harness.GetStateAsync("a"));
        }
    }

    [TestMethod]
    public async Task LostStart_IsExplainedByALaterAnswer()
    {
        await using var harness = new ManagerHarness(Service("a"));
        var answer = new TaskCompletionSource();
        harness.Launcher.Prepare = process => process.OnStart = () => answer.Task;
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.Disconnect(null));
        Assert.IsEmpty(harness.Events);
        await harness.RunAsync(_ => answer.SetException(new JsonRpcException(1, "no disk")));
        CollectionAssert.AreEqual(new[] { "down a: no disk" }, harness.Events);
    }

    [TestMethod]
    public async Task LostStart_FailsAlsoWhenAnotherOneFollows()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = process.Attempt == 1 ? FakeProcess.Never : static () => Task.CompletedTask;
        Task first = await harness.RunAsync(static manager => manager.StartAsync("a", "first"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.Disconnect(null));
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));

        // Somebody asks again before the process has told how it ends.
        await harness.RunAsync(static manager => { _ = IgnoreAsync(manager.StartAsync("a", "second")); });
        await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
        const string Reason = "The process has ended with the exit code 1.";
        Assert.AreEqual(Reason, await GetFailureAsync(first));
        CollectionAssert.AreEqual(new[] { $"down a: {Reason}", "ready a" }, harness.Events);

        static async Task IgnoreAsync(Task start)
        {
            try
            {
                await start;
            }
            catch (JsonRpcException)
            {
            }
        }
    }

    [TestMethod]
    public async Task FailedStart_IsKilled_WhenTheProcessDoesNotEnd()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("no disk");
        Assert.AreEqual("no disk", await GetFailureAsync(await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))));
        await harness.AdvanceAsync(3);
        CollectionAssert.AreEqual(new[] { "launch a", "kill a" }, harness.Launcher.Journal);
        Assert.AreEqual("no disk", (await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    public async Task Stop_EndsTheProcess_AndADemandStartsItAgain()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await (await harness.RunAsync(static manager => manager.StopAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        CollectionAssert.AreEqual(new[] { "ready a", "down a: It was stopped." }, harness.Events);
        CollectionAssert.AreEqual(new[] { "launch a", "stop a" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(100);
        Assert.AreEqual(1, harness.Launcher.Count("a"));

        // A second stop has nothing to do.
        await (await harness.RunAsync(static manager => manager.StopAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        await harness.ConnectAsync("a");
        ServiceStatus status = await harness.GetStatusAsync("a");
        Assert.AreEqual((ServiceState.Ready, 0), (status.State, status.Restarts));
    }

    [TestMethod]
    public async Task Stop_ThatTakesTooLong_IsCancelledThenKilled()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        CancellationToken token = default;
        harness.Launcher.Last("a").OnStop = (_, cancellationToken) =>
        {
            token = cancellationToken;
            return FakeProcess.Never();
        };
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        await harness.AdvanceAsync(4.4);
        Assert.IsFalse(token.IsCancellationRequested);
        await harness.AdvanceAsync(0.1);
        Assert.IsTrue(token.IsCancellationRequested);
        await harness.AdvanceAsync(0.4);
        Assert.IsFalse(stopped.IsCompleted);
        CollectionAssert.AreEqual(new[] { "launch a", "stop a" }, harness.Launcher.Journal);
        await harness.AdvanceAsync(0.1);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        CollectionAssert.AreEqual(new[] { "launch a", "stop a", "kill a" }, harness.Launcher.Journal);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.IsNull((await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    public async Task Stop_ThatFails_StillStops()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        harness.Launcher.Last("a").OnStop = static (process, _) =>
        {
            process.End(exitCode: 1);
            throw new InvalidOperationException("not even a task");
        };
        await (await harness.RunAsync(static manager => manager.StopAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task Request_DuringAStop_StartsItAgainAfterwards()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        FakeProcess process = harness.Launcher.Last("a");
        process.OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        Assert.IsNull(await harness.ConnectAsync("a", "b"));
        await harness.AdvanceAsync(1);
        Assert.AreEqual(1, harness.Launcher.Count("a"));
        Assert.AreEqual(1, harness.GetWaiting("a"));

        process.End(exitCode: 0);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await harness.SettleAsync();
        CollectionAssert.AreEqual(new[] { "ready a", "down a: It was stopped.", "ready a" }, harness.Events);
        Assert.AreEqual("b", (await harness.ExplainAsync("a")).RequestedBy);

        // A second stop takes the start back, and tells it to those who wait.
        harness.Launcher.Last("a").OnStop = static (_, _) => FakeProcess.Never();
        await harness.RunAsync(static manager => manager.StopAsync("a"));
        await harness.ConnectAsync("a");
        stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        await harness.AdvanceAsync(5);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stop_DuringAStart_Works_AndTheLateAnswerChangesNothing(bool isFailure)
    {
        await using var harness = new ManagerHarness(Service("a"));
        var answer = new TaskCompletionSource();
        harness.Launcher.Prepare = process =>
        {
            process.OnStart = () => answer.Task;
            process.OnStop = static (_, _) => Task.CompletedTask;
        };
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        await harness.ConnectAsync("a");
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        Assert.AreEqual("It was stopped.", await GetFailureAsync(started));
        Assert.AreEqual(0, harness.GetWaiting("a"));

        await harness.RunAsync(_ =>
        {
            if (isFailure) answer.SetException(new JsonRpcException(1, "stopped"));
            else answer.SetResult();
        });
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"));
        await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.IsNull((await harness.ExplainAsync("a")).LastFailure);
        CollectionAssert.AreEqual(new[] { "down a: It was stopped." }, harness.Events);
    }

    [TestMethod]
    public async Task Stop_DuringTheDelay_Works()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await harness.ConnectAsync("a");
        await (await harness.RunAsync(static manager => manager.StopAsync("a"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        await harness.AdvanceAsync(100);
        Assert.AreEqual(1, harness.Launcher.Count("a"));
    }

    [TestMethod]
    public async Task Stop_AfterAFailure_KeepsItStopped()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.Disconnect("bad packet"));
        await harness.ConnectAsync("a");
        Task stopped = await harness.RunAsync(static manager => manager.StopAsync("a"));
        Assert.AreEqual(0, harness.GetWaiting("a"));
        await harness.AdvanceAsync(3);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
        Assert.AreEqual("bad packet", (await harness.ExplainAsync("a")).LastFailure);
    }

    [TestMethod]
    public async Task Start_ByHand_DoesNotWaitForTheDelay()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await harness.AdvanceAsync(0.05);
        await (await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(2, harness.Launcher.Count("a"));
        await harness.AdvanceAsync(1);
        Assert.AreEqual(2, harness.Launcher.Count("a"));

        // The same while the failed process still ends.
        await harness.ProcessAsync("a", static process => process.Disconnect("bad packet"));
        Task started = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        await harness.ProcessAsync("a", static process => process.End(exitCode: 1));
        await started.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(3, harness.Launcher.Count("a"));
    }

    [TestMethod]
    public async Task Start_OfAServiceThatRuns_DoesNothing()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a", "b");
        await (await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(1, harness.Launcher.Count("a"));
        Assert.AreEqual("b", (await harness.ExplainAsync("a")).RequestedBy);
    }

    [TestMethod]
    [DataRow(ServiceState.Stopped)]
    [DataRow(ServiceState.Starting)]
    [DataRow(ServiceState.Ready)]
    [DataRow(ServiceState.Stopping)]
    [DataRow(ServiceState.Backoff)]
    public async Task Restart_Works_InEachState(ServiceState state)
    {
        await using var harness = new ManagerHarness(Service("a"));
        if (state == ServiceState.Starting) harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        if (state != ServiceState.Stopped) await harness.ConnectAsync("a");
        if (state == ServiceState.Backoff) await harness.ProcessAsync("a", static process => process.End(signal: 11));
        if (state == ServiceState.Stopping) await harness.ProcessAsync("a", static process => process.Disconnect(null));
        Assert.AreEqual(state, await harness.GetStateAsync("a"));
        harness.Launcher.Prepare = null;

        // During the start, those who wait go on waiting, because the start comes only a little later.
        harness.Events.Clear();
        Task restarted = await harness.RunAsync(static manager => manager.RestartAsync("a", "developer"));
        if (state == ServiceState.Stopping) await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await restarted.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(state == ServiceState.Stopped ? 1 : 2, harness.Launcher.Count("a"));
        CollectionAssert.AreEqual(state == ServiceState.Ready ? new[] { "down a: It is started again by hand.", "ready a" } : ["ready a"], harness.Events);
        Assert.AreEqual(StartReason.Hand, (await harness.ExplainAsync("a")).Reason);
    }

    [TestMethod]
    public async Task CancelledWait_ChangesNothingForTheService()
    {
        await using var harness = new ManagerHarness(Service("a"));
        var answer = new TaskCompletionSource();
        harness.Launcher.Prepare = process =>
        {
            process.OnStart = () => answer.Task;
            process.OnStop = static (_, _) => FakeProcess.Never();
        };
        using var cancellation = new CancellationTokenSource();
        Task first = await harness.RunAsync(manager => manager.StartAsync("a", "developer", cancellation.Token));
        Task second = await harness.RunAsync(static manager => manager.StartAsync("a", "developer"));
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.WaitAsync(ManagerHarness.Timeout));
        await harness.RunAsync(_ => answer.SetResult());
        await second.WaitAsync(ManagerHarness.Timeout);

        using var stopCancellation = new CancellationTokenSource();
        first = await harness.RunAsync(manager => manager.StopAsync("a", stopCancellation.Token));
        await stopCancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.WaitAsync(ManagerHarness.Timeout));
        await harness.AdvanceAsync(5);
        Assert.AreEqual(ServiceState.Stopped, await harness.GetStateAsync("a"));
    }

    [TestMethod]
    public async Task LatePing_OfAnOldProcess_ChangesNothing()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.ConnectAsync("a");
        var late = new TaskCompletionSource();
        harness.Launcher.Last("a").OnPing = () => late.Task;
        await harness.AdvanceAsync(6);
        await harness.ProcessAsync("a", static process => process.End(signal: 11));
        await harness.AdvanceAsync(0.1);
        FakeProcess second = harness.Launcher.Last("a");
        second.OnPing = FakeProcess.Never;
        second.IsAbortIgnored = true;
        await harness.AdvanceAsync(10);
        await harness.RunAsync(_ => late.SetException(new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, "late")));
        await harness.AdvanceAsync(9.9);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        await harness.AdvanceAsync(0.1);
        Assert.AreEqual(ServiceState.Stopping, await harness.GetStateAsync("a"), "The second process hangs, and the first one has not answered for it.");
        second.End(signal: 6);
    }

    [TestMethod]
    public async Task Exceptions_OfHandlersAndProcesses_DoNotEndTheLoop()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"));
        int calls = 0;
        harness.Manager.Ready += (_, _) => Throw();
        harness.Manager.Down += (_, _) => Throw();
        harness.Manager.Changed += Throw;
        harness.Manager.Changed += () => calls++;
        harness.Launcher.Prepare = static process =>
        {
            process.OnPing = static () => throw new InvalidOperationException("ping");
            if (process is { Id: "b", Attempt: 1 }) process.OnStart = static () => throw new InvalidOperationException("not even a task");
        };
        await harness.ConnectAsync("a");
        await harness.ConnectAsync("b");
        Assert.AreEqual("not even a task", (await harness.ExplainAsync("b")).LastFailure);
        await harness.AdvanceAsync(4);
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("a"));
        Assert.AreEqual(ServiceState.Ready, await harness.GetStateAsync("b"));
        Assert.IsGreaterThan(3, calls);
        Assert.IsFalse(harness.Manager.Loop.Ended.IsCompleted);

        static void Throw() => throw new InvalidOperationException("handler");
    }

    [TestMethod]
    public async Task Handler_CanUseTheManager_AndAllHandlersSeeTheSameOrder()
    {
        await using var harness = new ManagerHarness(Service("a"), Service("b"));
        harness.Manager.Ready += (service, _) =>
        {
            if (service == "a" && harness.Launcher.Count("a") == 1) harness.Manager.RestartAsync("a", "handler");
        };
        var order = new List<string>();
        harness.Manager.Ready += (service, process) => order.Add($"ready {service} {((FakeProcess)process).Attempt} {((FakeProcess)process).DisposeCount}");
        harness.Manager.Down += (service, _) => order.Add($"down {service}");
        await harness.ConnectAsync("a");
        CollectionAssert.AreEqual(new[] { "ready a 1 0", "down a", "ready a 2 0" }, order);
    }

    [TestMethod]
    public async Task BootTrace_HasTheFirstStartOfEachService()
    {
        var plan = new BootPlan
        {
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = ["a", "b"] } },
            Services = [Service("a", waitFor: ["ok"], start: ServiceStart.Boot), Service("b", sets: ["ok"], start: ServiceStart.Boot), Service("c"), Service("d")],
        };
        await using var harness = new ManagerHarness(plan, new FixedRandom(0.5));
        Assert.AreEqual(string.Empty, (await harness.RunAsync(static manager => manager.GetBootTrace())).Target);
        await harness.RunAsync(static manager => manager.StartTarget("test"));
        await harness.AdvanceAsync(1);
        await harness.RunAsync(static manager => manager.SetCondition("ok", true, "b"));
        await harness.AdvanceAsync(1);
        harness.Launcher.Prepare = static _ => throw new IOException("no memory");
        await harness.ConnectAsync("c", "a");
        await harness.ProcessAsync("b", static process => process.End(signal: 11));

        BootTrace trace = await harness.RunAsync(static manager => manager.GetBootTrace());
        Assert.AreEqual("test", trace.Target);
        CollectionAssert.AreEqual(new ServiceTrace[]
        {
            new("a", "boot", "test", 2_000_000, 3_000_000, 3_000_000),
            new("b", "boot", "test", 2_000_000, 2_000_000, 2_000_000),
            new("c", "demand", "a", 4_000_000, null, null),
        }, trace.Services);
    }

    [TestMethod]
    public async Task Times_FollowTheClock_WhenItIsCorrected()
    {
        await using var harness = new ManagerHarness(Service("a"));
        harness.Time.ClockError = TimeSpan.FromDays(-20_000);
        await harness.ConnectAsync("a");
        await harness.AdvanceAsync(4);
        harness.Time.ClockError = TimeSpan.Zero;
        Assert.AreEqual(harness.Time.GetUtcNow().AddSeconds(-4), (await harness.GetStatusAsync("a")).Since);
    }

    [TestMethod]
    public async Task Changed_ComesForEachNewState()
    {
        await using var harness = new ManagerHarness(Service("a"));
        await harness.RunAsync(static manager => manager.List());
        Assert.AreEqual(0, harness.ChangeCount);
        await harness.ConnectAsync("a");
        Assert.AreEqual(2, harness.ChangeCount, "Waiting, then ready: the start itself answered at once.");
        await harness.AdvanceAsync(100);
        Assert.AreEqual(2, harness.ChangeCount, "A ping is no change.");
    }

    [TestMethod]
    public async Task WrongUse_IsRefused()
    {
        await using var harness = new ManagerHarness(Service("a", sets: ["ok"]), Service("b"));
        ServiceManager manager = harness.Manager;
        Assert.ThrowsExactly<InvalidOperationException>(() => manager.List());
        Assert.ThrowsExactly<InvalidOperationException>(() => { manager.Request("a", StartReason.Demand, "b"); });
        await harness.RunAsync(static manager =>
        {
            foreach (Action action in new Action[]
            {
                () => manager.Request("x", StartReason.Demand, "b"), () => _ = manager.StartAsync("x", "b"), () => _ = manager.StopAsync("x"), () => _ = manager.RestartAsync("x", "b"),
                () => manager.Explain("x", 0), () => manager.GetReadyProcess("x"), () => manager.SetCondition("ok", true, "x"),
            })
            {
                Assert.AreEqual(JsonRpcErrorCodes.NotFound, Assert.ThrowsExactly<JsonRpcException>(action).Code);
            }
            Assert.AreEqual(JsonRpcErrorCodes.Denied, Assert.ThrowsExactly<JsonRpcException>(() => manager.SetCondition("ok", true, "b")).Code);
            Assert.AreEqual(JsonRpcErrorCodes.Denied, Assert.ThrowsExactly<JsonRpcException>(() => manager.SetCondition("other", true, "a")).Code);
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => manager.Loop.InvokeAsync(() => manager.DisposeAsync().AsTask()).WaitAsync(ManagerHarness.Timeout));
    }

    [TestMethod]
    public async Task Dispose_EndsWaitingCalls_AndKillsWhatRuns()
    {
        var harness = new ManagerHarness(Service("a"), Service("b"));
        harness.Launcher.Prepare = static process => process.OnStart = process.Id == "b" ? FakeProcess.Never : process.OnStart;
        await harness.ConnectAsync("a");
        Task started = await harness.RunAsync(static manager => manager.StartAsync("b", "developer"));
        await harness.Manager.DisposeAsync().AsTask().WaitAsync(ManagerHarness.Timeout);
        await harness.Manager.DisposeAsync().AsTask().WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("The machine stops.", await GetFailureAsync(started));
        Assert.IsTrue(harness.Launcher.Processes.All(static process => process.HasEnded));
    }

    [TestMethod]
    public async Task RealClock_Works()
    {
        var plan = new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new() }, Services = [Service("a")] };
        ServiceManager manager = null!;
        var launcher = new FakeLauncher(() => manager.Loop, new ManualTime()) { Prepare = static process => process.OnStart = process.Attempt == 1 ? static () => FakeProcess.Fail("once") : process.OnStart };
        await using (manager = new ServiceManager(plan, new ServicePolicy { Rules = [] }, launcher, TimeProvider.System, new Random(1)))
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Ready += (_, _) => ready.SetResult();
            manager.Down += (_, _) => launcher.Last("a").End(exitCode: 1);
            await manager.Loop.InvokeAsync(() =>
            {
                manager.Request("a", StartReason.Demand, "client");
                return Task.CompletedTask;
            });
            await ready.Task.WaitAsync(ManagerHarness.Timeout);
        }
    }

    [TestMethod]
    [DataRow(3, null, false, "has ended with the exit code 3")]
    [DataRow(null, 9, false, "was ended by the signal 9 (SIGKILL)")]
    [DataRow(null, 64, false, "was ended by the signal 64")]
    [DataRow(null, 9, true, "was killed by the kernel, because the service has reached its memory limit")]
    [DataRow(null, null, false, "has ended")]
    public void Exit_IsPartOfASentence(int? exitCode, int? signal, bool hasUsedAllMemory, string text)
        => Assert.AreEqual(text, new ServiceExit(exitCode, signal, hasUsedAllMemory).ToString());
}
