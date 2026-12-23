// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

/// <summary>
/// Which mode PID 1 starts: the normal system, the setup of the disk, the rescue mode, or its own console. It always ends in one that helps, and never goes round in circles.
/// </summary>
public sealed partial class BootstrapControllerTests
{
    [TestMethod]
    public async Task A_disk_that_is_not_prepared_is_prepared_first()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        var steps = new List<string>();
        boot.Platform.OnMountPersistentStorage = () =>
        {
            steps.Add("disk");
            return boot.Platform.Targets.Count == 0 ? StorageResult.NotPrepared("/dev/vda") : StorageResult.Mounted;
        };
        boot.Platform.OnMountTemporaryStorage = () => steps.Add("memory");
        boot.Platform.OnDetachStorage = () => steps.Add("detach");
        boot.Platform.OnLaunchImage = (id, target) =>
        {
            steps.Add($"{target.Name} {target.Disk} {id}");
            return new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart));
        };
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            steps.Add("normal " + id);
            Assert.AreEqual(0, boot.Platform.ConfirmedImages, "The setup mode says nothing about the normal system.");
            return new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());
        };

        await boot.RunAsync("");

        Assert.AreEqual("disk, memory, setup /dev/vda os-1, detach, disk, normal os-1", string.Join(", ", steps));
        Assert.AreEqual(1, boot.Platform.ConfirmedImages);
    }

    [TestMethod]
    public async Task A_disk_that_stays_as_it_is_ends_in_the_rescue_mode()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Platform.OnMountPersistentStorage = static () => StorageResult.NotPrepared("/dev/vda");
        boot.Platform.OnLaunchImage = static (id, target) => new FakeSystemHandle(99, id, becomesReady: true, asks: new(target.Disk is null ? SystemMessageKind.PowerOff : SystemMessageKind.Restart));

        await boot.RunAsync("");

        Assert.AreEqual("setup, rescue", string.Join(", ", boot.Platform.Targets.Select(static target => target.Name)));
        Assert.AreEqual("The disk '/dev/vda' was prepared, but it still has no file system of Melody.", boot.Platform.Targets[1].Reason);
        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
    }

    [TestMethod]
    [DataRow(0, "", "normal", null)]
    [DataRow(2, "", "normal", null)]
    [DataRow(3, "", "rescue", "The last 3 boots ended with a kernel panic.")]
    [DataRow(0, "melody.recovery=1", "rescue", "Asked on the kernel command line.")]
    [DataRow(3, "melody.recovery=1", "rescue", "Asked on the kernel command line.")]
    [DataRow(4, "", "console", "The last 4 boots ended with a kernel panic.")]
    [DataRow(4, "melody.recovery=1", "console", "The last 4 boots ended with a kernel panic.")]
    [DataRow(5, "", "console", "The last 5 boots ended with a kernel panic.")]
    [DataRow(0, "melody.recovery=console", "console", "Asked on the kernel command line.")]
    [DataRow(3, "melody.recovery=console", "console", "Asked on the kernel command line.")]
    public async Task The_start_of_the_machine_chooses_a_mode(int panics, string commandLine, string expected, string? reason)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy=A {commandLine}");
        bool hasDevices = false, hasConsoleDrivers = false;
        boot.Platform.PreviousPanics = panics;
        boot.Platform.OnColdplug = () => hasDevices = true;
        boot.Platform.OnLoadConsoleDrivers = () => hasConsoleDrivers = true;
        boot.Platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        string console = await boot.RunAsync("poweroff\n");

        Assert.AreEqual(expected, boot.Platform.Targets is [var target] ? target.Name ?? "normal" : "console");
        if (expected == "rescue") Assert.AreEqual(reason, boot.Platform.Targets[0].Reason);
        if (expected == "console") Assert.Contains($"Reason: {reason}", console);
        Assert.AreEqual(panics < 4, hasDevices, "A driver may be what brings the kernel down.");
        Assert.AreEqual(expected == "console" && panics < 5, hasConsoleDrivers, "One for the console too, when that one has ended with a panic.");
    }

    // A kernel or a PID 1 that hangs leaves no trace, like a panic that the firmware cannot store.
    [TestMethod]
    [DataRow(2, 0, "", "normal", null, false)]
    [DataRow(3, 0, "", "rescue", "The last 3 boots ended before the system worked: the kernel or PID 1 did not go on, or the power was cut.", false)]
    [DataRow(3, 3, "", "rescue", "The last 3 boots ended with a kernel panic.", false)]
    [DataRow(1, 3, "", "rescue", "The last 3 boots ended with a kernel panic.", false)]
    [DataRow(4, 1, "", "console", "The last 4 boots ended before the system worked", true)]
    [DataRow(4, 0, "melody.recovery=1", "console", "The last 4 boots ended before the system worked", true)]
    [DataRow(5, 0, "", "console", "The last 5 boots ended before the system worked", false)]
    public async Task Boots_that_ended_without_a_trace_count(int unfinished, int panics, string commandLine, string expected, string? reason, bool hasConsoleDrivers)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy=A {commandLine}");
        bool hasLoaded = false;
        int during = -1;
        for (int i = 0; i < unfinished; i++) boot.Store.BeginBoot();
        boot.Platform.PreviousPanics = panics;
        boot.Platform.OnLoadConsoleDrivers = () =>
        {
            hasLoaded = true;
            during = GetUnfinishedBoots(boot);
        };
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            during = GetUnfinishedBoots(boot);
            return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());
        };
        int inConsole = -1;
        boot.Platform.OnCopyKernelLog = () => { if (boot.Platform.Targets.Count == 0) inConsole = GetUnfinishedBoots(boot); };

        string console = await boot.RunAsync("poweroff\n");

        Assert.AreEqual(expected, boot.Platform.Targets is [var target] ? target.Name ?? "normal" : "console");
        if (expected == "rescue") Assert.AreEqual(reason, boot.Platform.Targets[0].Reason);
        if (expected == "console") Assert.Contains($"Reason: {reason}", console);
        Assert.AreEqual(hasConsoleDrivers, hasLoaded);
        if (expected != "console" || hasConsoleDrivers) Assert.AreEqual(unfinished + 1, during, "What can hang counts this boot.");
        if (expected == "console") Assert.AreEqual(unfinished, inConsole, "Somebody may switch the machine off here.");
        Assert.AreEqual(0, GetUnfinishedBoots(boot), "Somebody has seen it, or the system works.");
    }

    [TestMethod]
    [DataRow("works", 1, new[] { 2, 0 }, 0)]
    [DataRow("ends first", 1, new[] { 2, 2, 0 }, 0)] // One boot counts once.
    [DataRow("is not ready", 1, new[] { 2 }, 1)]
    [DataRow("is the rescue mode", 3, new[] { 4, 3 }, 0)] // Somebody ends it.
    public async Task Boot_counts_until_the_machine_can_be_used(string system, int before, int[] expected, int after)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        for (int i = 0; i < before; i++) boot.Store.BeginBoot();
        var counts = new List<int>();
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            counts.Add(GetUnfinishedBoots(boot));
            if (system == "ends first" && counts.Count == 1) return new FakeSystemHandle(99, id, becomesReady: false);
            if (system == "is not ready")
            {
                boot.Controller.RequestShutdown();
                return new FakeSystemHandle(99, id, becomesReady: true, readinessGate: Task.Delay(Timeout.Infinite));
            }
            return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () =>
            {
                counts.Add(GetUnfinishedBoots(boot));
                boot.Controller.RequestShutdown();
            });
        };

        await boot.RunAsync("");

        CollectionAssert.AreEqual(expected, counts);
        Assert.AreEqual(after, GetUnfinishedBoots(boot));
    }

    private static int GetUnfinishedBoots(CopyBoot boot) => boot.Store.LoadBootRecord(out _).UnfinishedBoots;

    [TestMethod]
    [DataRow("hangs", "The operation has timed out.")]
    [DataRow("fails", "The reason.")]
    public async Task A_driver_that_does_not_work_does_not_keep_the_console_closed(string problem, string reason)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A melody.recovery=console");
        using var end = new ManualResetEventSlim();
        boot.Options.ConsoleDriverTimeout = TimeSpan.FromMilliseconds(100);
        boot.Platform.OnLoadConsoleDrivers = () =>
        {
            if (problem == "fails") throw new IOException("The reason.");
            end.Wait(TimeSpan.FromSeconds(30));
        };

        string console = await boot.RunAsync("poweroff\n");
        end.Set();

        Assert.Contains("CONSOLE OF PID 1", console);
        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
        Assert.ContainsSingle(entry => entry.Message == $"The drivers for the console are not loaded: {reason}", logs.Entries);
    }

    [TestMethod]
    [DataRow("a disk that does not work")]
    [DataRow("a disk that throws")]
    [DataRow("a System that ends")]
    [DataRow("a System that ends after it was ready")]
    [DataRow("a boot record that cannot be written")]
    public async Task What_does_not_work_ends_in_the_rescue_mode(string problem)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        int inMemory = 0;
        boot.Platform.OnMountTemporaryStorage = () => inMemory++;
        boot.Platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: problem.Contains("ready", StringComparison.Ordinal), exitAfterReadyCode: 7);
        boot.Platform.OnLaunchImage = static (id, _) => new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Reboot));
        if (problem == "a disk that does not work") boot.Platform.OnMountPersistentStorage = static () => StorageResult.Failed("The reason.");
        if (problem == "a disk that throws") boot.Platform.OnMountPersistentStorage = static () => throw new IOException("The reason.");
        if (problem == "a boot record that cannot be written") Directory.CreateDirectory(boot.Store.BootRecordPath);

        await boot.RunAsync("");

        BootTarget last = boot.Platform.Targets[^1];
        Assert.AreEqual("rescue", last.Name);
        Assert.AreEqual(RebootCommand.Restart, boot.Platform.ExecutedReboot);
        (int normal, bool usesMemory, string reason) = problem switch
        {
            "a disk that does not work" => (0, true, "The reason."),
            "a disk that throws" => (0, true, "The reason."),
            "a System that ends" => (3, false, "exited before readiness"),
            "a System that ends after it was ready" => (3, false, "exited unexpectedly"),
            _ => (boot.Platform.Targets.Count - 1, true, "The disk does not work: "),
        };
        Assert.IsLessThanOrEqualTo(3, normal);
        Assert.HasCount(normal + 1, boot.Platform.Targets);
        Assert.AreEqual(usesMemory ? 1 : 0, inMemory);
        Assert.Contains(reason, last.Reason!);
    }

    // Whoever ends the rescue mode has seen what is wrong. The next start is the normal system again.
    [TestMethod]
    [DataRow("reboot")]
    [DataRow("poweroff")]
    [DataRow("signal")]
    [DataRow("restart")]
    [DataRow("nobody")]
    public async Task The_end_of_the_rescue_mode_forgets_the_failures(string end)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        for (int i = 0; i < 3; i++) boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Platform.OnLaunchImage = (id, _) => end switch
        {
            "signal" => new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown(RebootCommand.Restart)),
            "nobody" => new FakeSystemHandle(99, id, becomesReady: false),
            _ => new FakeSystemHandle(99, id, becomesReady: true, asks: new(end switch { "reboot" => SystemMessageKind.Reboot, "poweroff" => SystemMessageKind.PowerOff, _ => SystemMessageKind.Restart })),
        };
        boot.Platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = true }.With(new(SystemMessageKind.PowerOff));

        // Without somebody at the console, it is the same as a power cut.
        await boot.RunAsync("");

        Assert.AreEqual(end == "nobody" ? 3 : 0, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
        Assert.AreEqual(end == "restart" ? "rescue normal" : end == "nobody" ? "rescue rescue rescue" : "rescue", string.Join(' ', boot.Platform.Targets.Select(static target => target.Name ?? "normal")));
    }

    // While the disk cannot be mounted, /melody is in the memory, with a boot record of its own.
    [TestMethod]
    [DataRow("rescue", null, "added")]
    [DataRow("rescue", "os-1", "os-1")]
    [DataRow("console", null, "added")]
    public async Task A_disk_that_works_again_gets_what_was_asked_for(string mode, string? asked, string expected)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy=A{(mode == "console" ? " melody.recovery=console" : "")}");
        InstallFakeGeneration(boot.Store, "added");
        boot.Store.ConfirmActiveGeneration("added");
        // With them, PID 1 would choose the generation of the image also without being asked.
        for (int i = 0; asked is null && i < 3; i++) boot.Store.RecordLaunchFailure("added", "ended");
        byte[] record = File.ReadAllBytes(boot.Store.BootRecordPath);
        bool isBroken = true;
        boot.Platform.OnMountPersistentStorage = () =>
        {
            if (isBroken) return StorageResult.Failed("The reason.");
            File.WriteAllBytes(boot.Store.BootRecordPath, record);
            return StorageResult.Mounted;
        };
        // Its boot record is empty, and nothing of it stays.
        boot.Platform.OnMountTemporaryStorage = () => File.Delete(boot.Store.BootRecordPath);
        boot.Platform.OnLaunchImage = (id, _) =>
        {
            isBroken = false;
            return new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, asked));
        };
        boot.Platform.OnLoadConsoleDrivers = () =>
        {
            isBroken = false;
            File.Delete(boot.Store.BootRecordPath);
        };
        string? started = null;
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            started = id;
            return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());
        };

        await boot.RunAsync("retry\n");

        Assert.AreEqual(expected, started);
        CollectionAssert.AreEqual(mode == "console" ? new string?[] { null } : ["rescue", null], boot.Platform.Targets.Select(static target => target.Name).ToArray());
    }

    [TestMethod]
    [DataRow("added", "rescue:os-1, normal:added")]
    [DataRow("missing", "rescue:os-1, rescue:os-1")]
    public async Task The_rescue_mode_can_start_another_generation(string asked, string expected)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A melody.recovery=1");
        InstallFakeGeneration(boot.Store, "added");
        var starts = new List<string>();
        boot.Platform.OnLaunchImage = (id, target) =>
        {
            starts.Add($"{target.Name}:{id}");
            return starts.Count == 1 ? new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart, asked)) : new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.PowerOff));
        };
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            starts.Add($"normal:{id}");
            return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());
        };

        await boot.RunAsync("");

        Assert.AreEqual(expected, string.Join(", ", starts));
    }

    [TestMethod]
    [DataRow("no System")]
    [DataRow("no memory")]
    [DataRow("a System that ends")]
    [DataRow("a System that never gets ready")]
    [DataRow("a System that hangs")]
    public async Task A_rescue_mode_that_does_not_work_ends_in_the_console(string problem)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A melody.grace_sec=1");
        boot.Options.AliveTimeout = TimeSpan.FromMilliseconds(100);
        boot.Platform.MountSucceeded = false;
        if (problem == "no System") File.Delete(Path.Combine(boot.Store.GetGenerationDirectory("os-1"), "XenoAtom.Melody.System.dll"));
        if (problem == "no memory") boot.Platform.OnMountTemporaryStorage = static () => throw new IOException("No memory is left.");
        boot.Platform.OnLaunchImage = (id, _) => new FakeSystemHandle(99, id, becomesReady: false) { IsAlive = problem == "a System that never gets ready", IsHanging = problem == "a System that hangs" };

        string console = await boot.RunAsync("status\npoweroff\n");

        Assert.HasCount(problem.StartsWith("no ", StringComparison.Ordinal) ? 0 : 3, boot.Platform.Targets);
        Assert.Contains("CONSOLE OF PID 1", console);
        Assert.Contains("Before that: There is no disk.", console, "Also why the rescue mode was needed.");
        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
    }

    [TestMethod]
    public async Task A_rescue_mode_that_worked_for_long_may_fail_again()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A melody.recovery=1");
        boot.Options.HealthyAfter = TimeSpan.Zero;
        boot.Platform.OnLaunchImage = (id, _) => boot.Platform.Targets.Count < 8
            ? new FakeSystemHandle(99, id, becomesReady: true, exitAfterReadyCode: 1)
            : new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.PowerOff));

        string console = await boot.RunAsync("");

        Assert.HasCount(8, boot.Platform.Targets);
        Assert.DoesNotContain("CONSOLE OF PID 1", console);
    }

    // Everything that can go wrong at once, in any order: without somebody who asks for more, the number of attempts has a limit.
    [TestMethod]
    public async Task No_row_of_problems_goes_on_for_ever()
    {
        using var logs = new TestLog();
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            await using var boot = new CopyBoot(random.Next(4) == 0 ? "melody.copy=B,only" : "melody.copy=A");
            boot.Platform.PreviousPanics = random.Next(6);
            if (random.Next(2) == 0) InstallFakeGeneration(boot.Store, "dev-1");
            if (random.Next(2) == 0 && Directory.Exists(boot.Store.GetGenerationDirectory("dev-1"))) boot.Store.TryStartNext("dev-1");
            boot.Platform.OnMountPersistentStorage = () => random.Next(4) switch
            {
                0 => NoDisk,
                1 => StorageResult.NotPrepared("/dev/vda"),
                2 => throw new IOException("The disk does not answer."),
                _ => StorageResult.Mounted,
            };
            boot.Platform.OnMountTemporaryStorage = () => { if (random.Next(10) == 0) throw new IOException("No memory is left."); };
            boot.Platform.OnLaunchSystem = (id, _) => random.Next(5) == 0 ? throw new IOException("It does not start.") : new FakeSystemHandle(99, id, becomesReady: random.Next(2) == 0, exitAfterReadyCode: 1);

            // Only the setup mode asks for the normal system by itself.
            boot.Platform.OnLaunchImage = (id, target) => target.Disk is not null && random.Next(2) == 0
                ? new FakeSystemHandle(99, id, becomesReady: true, asks: new(SystemMessageKind.Restart))
                : new FakeSystemHandle(99, id, becomesReady: random.Next(2) == 0, exitAfterReadyCode: 1);

            string console = await boot.RunAsync("poweroff\n");

            Assert.Contains("CONSOLE OF PID 1", console, $"seed {seed}");
            Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot, $"seed {seed}");

            // The most of the normal system: a new generation that is confirmed at its third attempt and then fails three times, and three failures of the one before.
            Assert.MatchesRegex("^(setup ){0,3}(normal ){0,8}(rescue ){0,3}$", string.Concat(boot.Platform.Targets.Select(static target => $"{target.Name ?? "normal"} ")), $"seed {seed}");
        }
    }
}
