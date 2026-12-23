// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

/// <summary>
/// A generation is given up after some failures in a row. What ends such a row, and what does not.
/// </summary>
public sealed partial class BootstrapControllerTests
{
    [TestMethod]
    public async Task A_System_that_runs_for_long_enough_may_fail_again()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Options.HealthyAfter = TimeSpan.Zero;
        boot.Platform.OnLaunchSystem = (id, _) => boot.Platform.LaunchedGenerations.Count < 8
            ? new FakeSystemHandle(99, id, becomesReady: true, exitAfterReadyCode: 1)
            : new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        string console = await boot.RunAsync("");

        Assert.HasCount(8, boot.Platform.LaunchedGenerations);
        Assert.DoesNotContain("RECOVERY CONSOLE", console);
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 2)]
    public async Task A_System_that_is_ready_at_the_shutdown_did_not_fail(bool ready, int failures)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        for (int i = 0; i < 2; i++) boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            if (!ready) boot.Controller.RequestShutdown();
            return new FakeSystemHandle(99, id, ready, onAfterReady: () => boot.Controller.RequestShutdown());
        };

        await boot.RunAsync("");

        Assert.AreEqual(failures, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
    }

    [TestMethod]
    public async Task System_can_ask_for_a_restart_of_the_machine()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Store.RecordLaunchFailure("os-1", "ended");
        boot.Platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: true, exitAfterReadyCode: BootstrapController.MachineRestartRequestedExitCode);

        await boot.RunAsync("");

        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(RebootCommand.Restart, boot.Platform.ExecutedReboot);
        Assert.AreEqual(0, boot.Store.LoadBootRecord(out _).ConfirmedFailures);
    }

    [TestMethod]
    public async Task Retry_gives_a_generation_its_attempts_again()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: true, exitAfterReadyCode: 1);

        string console = await boot.RunAsync("retry\npoweroff\n");

        Assert.HasCount(6, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(3, console.Split("RECOVERY CONSOLE").Length);
        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
    }
}
