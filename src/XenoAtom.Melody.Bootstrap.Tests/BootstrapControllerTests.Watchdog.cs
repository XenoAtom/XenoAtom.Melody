// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

/// <summary>
/// The hardware watchdog resets the machine when PID 1 hangs, and only then.
/// </summary>
public sealed partial class BootstrapControllerTests
{
    [TestMethod]
    public async Task Every_wait_of_PID_1_feeds_the_watchdog()
    {
        string root = Directory.CreateTempSubdirectory("melody-watchdog-").FullName;
        try
        {
            var store = new GenerationStore(root, maxAttempts: 1);
            InstallFakeGeneration(store, "gen-1");
            Assert.IsTrue(store.TryStartNext("gen-1"));
            var platform = new FakeBootstrapPlatform();
            var waits = new List<string>();
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (id, _) => platform.LaunchedGenerations.Count == 1
                ? new FakeSystemHandle(100, id, becomesReady: false, readinessGate: WaitForFeedsAsync("readiness"))
                : new FakeSystemHandle(101, id, becomesReady: true, onAfterReady: ShutDownAfterFeeds, onStop: () => WaitForFeedsAsync("stop").Wait());
            controller = new BootstrapController(new BootConfig(), store, platform, new CallbackReader(() =>
            {
                WaitForFeedsAsync("command").Wait();
                Assert.IsTrue(store.TryStartNext("gen-1"));
                return "retry";
            }), new StringWriter(), new BootstrapControllerOptions { KernelLogCopyInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.AreEqual("readiness, command, supervision, stop", string.Join(", ", waits));

            async void ShutDownAfterFeeds()
            {
                await WaitForFeedsAsync("supervision");
                controller!.RequestShutdown();
            }

            // More than the single feeds before and after a wait.
            async Task WaitForFeedsAsync(string what)
            {
                waits.Add(what);
                int start = platform.WatchdogFeeds;
                while (platform.WatchdogFeeds < start + 3) await Task.Delay(1);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task PID_1_ends_when_it_cannot_continue()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        int copies = 0, keptAlive = 0;
        boot.Platform.OnCopyKernelLog = () => copies++;
        boot.Platform.OnFeedWatchdog = static () => throw new InvalidOperationException("The reason.");
        var controller = new BootstrapController(BootConfig.Parse(""), boot.Store, boot.Platform, new StringReader(""), TextWriter.Null, boot.Options);

        int result = await Program.RunAsync(controller, boot.Platform, KeepAliveAsync, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        // The kernel then restarts the machine. A PID 1 that stays would feed the watchdog, and nothing would run.
        Assert.AreEqual(1, result);
        Assert.AreEqual(0, keptAlive);
        Assert.AreEqual(1, copies, "A firmware that keeps no log.");
        Assert.IsNull(boot.Platform.ExecutedReboot);
        Assert.ContainsSingle(static entry => entry.Message.Contains("PID 1 cannot continue", StringComparison.Ordinal), logs.Entries);

        Task KeepAliveAsync()
        {
            keptAlive++;
            return Task.CompletedTask;
        }
    }

    // A restart would end in the same console again.
    [TestMethod]
    [DataRow("nobody types")]
    [DataRow("nothing can be written")]
    public async Task PID_1_stays_when_nobody_can_use_its_console(string problem)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        TextWriter output = problem == "nobody types" ? TextWriter.Null : new BrokenWriter();
        var controller = new BootstrapController(BootConfig.Parse("melody.recovery=console"), boot.Store, boot.Platform, new StringReader(""), output, boot.Options);
        int keptAlive = 0;

        int result = await Program.RunAsync(controller, boot.Platform, () => Task.FromResult(keptAlive++), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(0, result);
        Assert.AreEqual(1, keptAlive);
    }

    [TestMethod]
    public async Task A_new_device_that_hangs_does_not_hold_up_the_console()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        using var polled = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        boot.Options.KernelLogCopyInterval = TimeSpan.FromMilliseconds(1);
        boot.Options.ConsoleDriverTimeout = TimeSpan.FromMilliseconds(100);
        boot.Platform.OnPollHotplugEvents = () =>
        {
            polled.Set();
            end.Wait(TimeSpan.FromSeconds(30));
        };
        var controller = new BootstrapController(BootConfig.Parse("melody.recovery=console"), boot.Store, boot.Platform, new CallbackReader(() =>
        {
            polled.Wait(TimeSpan.FromSeconds(5));
            int start = boot.Platform.WatchdogFeeds;
            SpinWait.SpinUntil(() => boot.Platform.WatchdogFeeds > start + 3, TimeSpan.FromSeconds(5));
            return "poweroff";
        }), TextWriter.Null, boot.Options);
        try
        {
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { end.Set(); }

        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
        Assert.AreEqual(1, boot.Platform.HotplugPollCalls, "One after the other.");
    }

    [TestMethod]
    public void Long_work_feeds_the_watchdog_until_its_limit()
    {
        TimeSpan interval = TimeSpan.FromMilliseconds(1);
        int feeds = 0;
        using var fed = new ManualResetEventSlim();
        Assert.AreEqual(7, MachineWatchdog.Wait(() => fed.Wait(TimeSpan.FromSeconds(10)) ? 7 : 0, TimeSpan.FromMinutes(1), interval, () =>
        {
            if (++feeds == 3) fed.Set();
        }));

        // It hangs. The watchdog has to notice that.
        Assert.AreEqual(8, MachineWatchdog.Wait(static () => { Thread.Sleep(50); return 8; }, TimeSpan.Zero, interval, static () => Assert.Fail("The limit is over.")));
        Assert.ThrowsExactly<IOException>(() => MachineWatchdog.Wait<int>(static () => throw new IOException(), TimeSpan.Zero, interval, static () => { }));
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override Task WriteLineAsync(string? value) => throw new IOException("Input/output error");
    }

    [TestMethod]
    public async Task A_loop_that_hangs_does_not_feed_the_watchdog()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        int fed = -1;
        boot.Platform.OnLaunchSystem = (id, _) =>
        {
            int start = boot.Platform.WatchdogFeeds;
            Thread.Sleep(200);
            fed = boot.Platform.WatchdogFeeds - start;
            return new FakeSystemHandle(99, id, becomesReady: false);
        };

        await boot.RunAsync("");

        Assert.AreEqual(0, fed);
        Assert.Contains("failed its trial", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    public async Task A_stop_that_never_ends_is_not_fed_for_ever()
    {
        string root = Directory.CreateTempSubdirectory("melody-watchdog-").FullName;
        using var end = new ManualResetEventSlim();
        try
        {
            using var logs = new TestLog();
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "gen-1");
            store.ConfirmActiveGeneration("gen-1");
            var platform = new FakeBootstrapPlatform();
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(100, id, becomesReady: true, onAfterReady: () => controller!.RequestShutdown(), onStop: end.Wait);
            var gaveUp = new TaskCompletionSource<int>();
            platform.OnCopyKernelLog = () =>
            {
                if (SystemLog.FormatRecent(100).Contains("Stage 2 does not end", StringComparison.Ordinal)) gaveUp.TrySetResult(platform.WatchdogFeeds);
            };
            controller = new BootstrapController(BootConfig.Parse(""), store, platform, new StringReader(""), TextWriter.Null,
                new BootstrapControllerOptions { KernelLogCopyInterval = TimeSpan.FromMilliseconds(5), StopTimeout = TimeSpan.FromMilliseconds(100) });

            Task<int> run = controller.RunAsync();
            int feeds = await gaveUp.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(200);

            Assert.AreEqual(feeds, platform.WatchdogFeeds);
            Assert.IsFalse(run.IsCompleted);
            end.Set();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);
        }
        finally
        {
            end.Set();
            Directory.Delete(root, true);
        }
    }
}
