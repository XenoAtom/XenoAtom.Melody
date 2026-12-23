// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

/// <summary>
/// What PID 1 does with the messages of Stage 2, and without them.
/// </summary>
public sealed partial class BootstrapControllerTests
{
    [TestMethod]
    [DataRow(SystemMessageKind.Reboot, RebootCommand.Restart)]
    [DataRow(SystemMessageKind.PowerOff, RebootCommand.PowerOff)]
    public async Task System_can_ask_for_the_end_of_the_machine(SystemMessageKind asked, RebootCommand expected)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        FakeSystemHandle? system = null;
        boot.Platform.OnLaunchSystem = (id, _) => system = new FakeSystemHandle(99, id, becomesReady: true, asks: new(asked));

        await boot.RunAsync("");

        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(expected, boot.Platform.ExecutedReboot);
        Assert.AreEqual(asked, system!.StopReason);
        Assert.AreEqual(0, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
    }

    [TestMethod]
    public async Task System_can_ask_for_another_generation()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        InstallFakeGeneration(boot.Store, "added");
        FakeSystemHandle? first = null;
        boot.Platform.OnLaunchSystem = (id, _) => first is null
            ? first = new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, "added"))
            : new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        CollectionAssert.AreEqual(new[] { "os-1", "added" }, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(SystemMessageKind.Stop, first!.StopReason, "The boot goes on.");
        Assert.AreEqual("added", boot.Store.LoadBootRecord(out _).ConfirmedGenerationId);
    }

    // It was added while System ran, and is only complete together with its framework.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task System_can_ask_for_a_generation_with_a_new_framework(bool fails)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        int shown = 0;
        boot.Platform.OnShowAddedFrameworks = () =>
        {
            shown++;
            Assert.HasCount(1, boot.Platform.LaunchedGenerations);
            Assert.IsNull(boot.Controller.ActiveGenerationId, "Nothing uses the folder of the frameworks.");
            if (fails) throw new IOException("The kernel has refused it.");
            InstallFakeGeneration(boot.Store, "added");
        };
        boot.Platform.OnLaunchSystem = (id, _) => boot.Platform.LaunchedGenerations.Count == 1
            ? new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, "added"))
            : new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        Assert.AreEqual(1, shown);
        CollectionAssert.AreEqual(new[] { "os-1", fails ? "os-1" : "added" }, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(fails, SystemLog.FormatRecent(100).Contains("Generation 'added' cannot start, so generation 'os-1' starts again", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task System_can_ask_for_its_own_generation_again()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Platform.OnLaunchSystem = (id, _) => boot.Platform.LaunchedGenerations.Count == 1
            ? new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true }.With(new(SystemMessageKind.Restart, id))
            : new FakeSystemHandle(100, id, becomesReady: false);

        // Without the failures before, it gets three more attempts, and then the rescue mode has three.
        await boot.RunAsync("poweroff\n");

        Assert.HasCount(7, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(4, boot.Platform.Targets.Count(static target => target.IsNormal));
    }

    [TestMethod]
    public async Task New_generation_that_always_asks_for_itself_is_left()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        InstallFakeGeneration(boot.Store, "added");
        boot.Platform.OnLaunchSystem = (id, _) =>
            boot.Platform.LaunchedGenerations.Count > 10 || (id == "os-1" && boot.Platform.LaunchedGenerations.Count > 1) ? new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown())
            : id == "os-1" ? new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, "added"))
            : new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true }.With(new(SystemMessageKind.Restart, id));

        await boot.RunAsync("");

        CollectionAssert.AreEqual(new[] { "os-1", "added", "added", "added", "os-1" }, boot.Platform.LaunchedGenerations);
        Assert.AreEqual("os-1", boot.Store.LoadBootRecord(out _).ConfirmedGenerationId);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("incomplete")]
    public async Task System_can_ask_for_a_generation_that_cannot_start(string asked)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,only");
        Directory.CreateDirectory(boot.Store.GetGenerationDirectory("incomplete"));
        int starts = 0;
        boot.Platform.OnLaunchSystem = (id, _) => ++starts <= 4
            ? new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, asked))
            : new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        Assert.IsTrue(boot.Platform.LaunchedGenerations.TrueForAll(static id => id == "os-1"));
        Assert.AreEqual(5, starts, "It was healthy each time.");
        BootRecord record = boot.Store.LoadBootRecord(out _);
        Assert.AreEqual(0, record.ConfirmedFailures);
        Assert.IsNull(record.LastFailureReason);
        Assert.Contains($"Generation '{asked}' cannot start, so generation 'os-1' starts again", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    [DataRow("A", false)]
    [DataRow("A", true)]
    [DataRow("B,only", true)]
    [DataRow("B,trial", false)]
    public async Task A_System_that_says_nothing_any_more_is_aborted(string copy, bool wasReady)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy={copy}");
        boot.Options.AliveTimeout = TimeSpan.FromMilliseconds(100);
        var systems = new List<FakeSystemHandle>();
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            // It works for a moment, and then its loop hangs.
            var system = new FakeSystemHandle(99, id, wasReady) { IsHanging = true };
            systems.Add(system);
            return system;
        };

        string console = await boot.RunAsync("poweroff\n");

        Assert.IsTrue(systems.TrueForAll(static system => system.IsAborted));
        Assert.Contains("Generation 'os-1' has said nothing for 0 s.", SystemLog.FormatRecent(100));
        bool isTrial = copy == "B,trial";
        Assert.HasCount(isTrial ? 1 : 6, systems, "The second three are the rescue mode.");
        Assert.AreEqual(isTrial, !console.Contains("CONSOLE OF PID 1", StringComparison.Ordinal));
        Assert.AreEqual(isTrial ? RebootCommand.Restart : RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
        Assert.AreEqual(isTrial ? SystemMessageKind.Reboot : SystemMessageKind.Stop, systems[0].StopReason);
    }

    [TestMethod]
    public async Task A_System_that_starts_slowly_is_not_aborted()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Options.AliveTimeout = TimeSpan.FromMilliseconds(20);
        FakeSystemHandle? system = null;
        boot.Platform.OnLaunchSystem = (id, _) => system = new FakeSystemHandle(99, id, becomesReady: true, readinessGate: Task.Delay(300), onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.IsFalse(system!.IsAborted);
        Assert.AreEqual("os-1", boot.Store.LoadBootRecord(out _).ConfirmedGenerationId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_System_is_not_aborted_after_a_standstill_of_the_machine(bool wasReady)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        var time = new JumpingTime();
        boot.Options.TimeProvider = time;
        FakeSystemHandle? system = null;
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            system = new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true };
            if (wasReady) system.Say(new(SystemMessageKind.Ready, id));
            return system;
        };

        // PID 1 runs first, and twice, before the timer of System sends the next message.
        int round = 0;
        boot.Platform.OnFeedWatchdog = () =>
        {
            if (system is null) return;
            if (++round == 5) (system.IsSilent, time.Offset) = (true, TimeSpan.FromMinutes(5));
            if (round == 7) system.IsSilent = false;
            if (round == 10) boot.Controller.RequestShutdown();
        };

        await boot.RunAsync("");

        Assert.IsFalse(system!.IsAborted);
        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.DoesNotContain("failed its trial", SystemLog.FormatRecent(100));
        Assert.AreEqual(wasReady ? 1 : 0, boot.Platform.ConfirmedImages);
    }

    // The clock of a machine that stands still for a while.
    private sealed class JumpingTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => System.GetElapsedTime(0).Ticks + Offset.Ticks;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_System_that_only_lives_is_not_ready(bool otherGeneration)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial melody.grace_sec=1");
        FakeSystemHandle? system = null;
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            system = new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true };
            if (otherGeneration) system.Say(new(SystemMessageKind.Ready, "os-2"));
            return system;
        };

        await boot.RunAsync("");

        Assert.Contains("Copy B of the system failed its trial: Generation 'os-1' was not ready within 1 s.", SystemLog.FormatRecent(100));
        Assert.IsFalse(system!.IsAborted, "It works, so it can stop its services.");
        Assert.AreEqual(SystemMessageKind.Reboot, system.StopReason);
        Assert.AreEqual(0, boot.Platform.ConfirmedImages);
    }

    // Somebody presses Ctrl+Alt+Del soon after the start. System says at its end whether everything worked until then.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_short_session_is_no_failure(bool works)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        FakeSystemHandle? system = null;
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            system = new FakeSystemHandle(99, id, becomesReady: false, onStop: () =>
            {
                if (works) system!.Say(new(SystemMessageKind.Ready, id));
                system!.Say(new(SystemMessageKind.Reboot));
            }) { IsAlive = true };
            return system;
        };
        int round = 0;
        boot.Platform.OnFeedWatchdog = () =>
        {
            if (system is not null && ++round == 3) boot.Controller.RequestShutdown(RebootCommand.Restart);
        };

        await boot.RunAsync("");

        Assert.AreEqual(SystemMessageKind.Reboot, system!.StopReason);
        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(works ? 1 : 0, boot.Platform.ConfirmedImages);
        Assert.AreEqual(works ? 0 : 1, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
    }

    [TestMethod]
    public async Task An_end_before_the_confirmation_confirms_nothing()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Platform.OnLaunchSystem = static (id, _) =>
        {
            var system = new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true };
            system.Say(new(SystemMessageKind.PowerOff));
            return system;
        };

        await boot.RunAsync("");

        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
        Assert.AreEqual(0, boot.Platform.ConfirmedImages);
        Assert.AreEqual(1, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
    }
}
