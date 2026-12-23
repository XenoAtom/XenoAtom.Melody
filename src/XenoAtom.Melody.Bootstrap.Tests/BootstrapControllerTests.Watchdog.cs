// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;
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
            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-1" };
            var waits = new List<string>();
            platform.OnComputeSourceIdentity = () => WaitForFeedsAsync("sources").Wait();
            platform.CustomBuildHandler = async (id, _) =>
            {
                await WaitForFeedsAsync("build");
                if (platform.LaunchedGenerations.Count > 0) return new BuildWorkerResult(false, id, "", 20, "build failed");
                InstallFakeGeneration(store, id);
                store.RecordPendingGeneration(id);
                return new BuildWorkerResult(true, id, store.GetGenerationDirectory(id), 20, "build ok");
            };
            platform.OnInstall = () =>
            {
                WaitForFeedsAsync("installation").Wait();
                InstallFakeGeneration(store, "installed");
                store.ConfirmActiveGeneration("installed");
            };
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (id, _) => platform.LaunchedGenerations.Count == 1
                ? new FakeSystemHandle(100, id, becomesReady: false, readinessGate: WaitForFeedsAsync("readiness"))
                : new FakeSystemHandle(101, id, becomesReady: true, onAfterReady: ShutDownAfterFeeds, onStop: () => WaitForFeedsAsync("stop").Wait());
            string[] commands = ["rebuild", "install /dev/vdz", "YES"];
            int command = 0;
            controller = new BootstrapController(BootConfig.Parse("melody.mode=selfhost"), store, platform, new CallbackReader(() =>
            {
                WaitForFeedsAsync("command").Wait();
                return command < commands.Length ? commands[command++] : null;
            }), new StringWriter(), new BootstrapControllerOptions { KernelLogCopyInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.AreEqual("sources, build, readiness, command, sources, build, command, command, installation, supervision, stop", string.Join(", ", waits));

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
    public async Task An_installation_that_hangs_is_not_fed_for_ever()
    {
        var installation = new TaskCompletionSource();
        var progress = new WorkProgress();
        int feeds = 0;
        Task wait = Task.Run(() => progress.Wait(installation.Task, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(5), () => Interlocked.Increment(ref feeds)));

        // It takes longer than the limit, and goes on.
        for (long end = Environment.TickCount64 + 1000; Environment.TickCount64 < end; await Task.Delay(20)) progress.Report();
        for (int working = Volatile.Read(ref feeds); Volatile.Read(ref feeds) == working && !wait.IsCompleted; await Task.Delay(5)) progress.Report();

        // It hangs.
        int last;
        do
        {
            last = Volatile.Read(ref feeds);
            await Task.Delay(1000);
        }
        while (Volatile.Read(ref feeds) != last);
        Assert.IsFalse(wait.IsCompleted);

        installation.SetResult();
        await wait.WaitAsync(TimeSpan.FromSeconds(30));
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
            var platform = new FakeBootstrapPlatform(store);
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
