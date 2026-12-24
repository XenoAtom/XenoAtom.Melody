// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.System.Tests.Services;

[TestClass]
public sealed class LandlockDenialWatchTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Denial_WakesTheLoop_AndNothingElseDoes()
    {
        LandlockedThread.RequireTracefs().Dispose();
        using var logs = new TestLog();
        ServiceLoop loop = ServiceLoop.Start("denials");
        LandlockDenialWatch? watch = null;
        await loop.InvokeAsync(() =>
        {
            watch = LandlockDenialWatch.Start(loop);
            return Task.CompletedTask;
        });

        // The trace starts in the background.
        await WaitAsync(() =>
        {
            LandlockedThread.Run(static () => LandlockedThread.AssertRefused("/proc/version", OpenFlags.ReadOnly));
            return HasDenial("/proc/version");
        });

        long wakes = -1;
        await WaitAsync(() =>
        {
            long before = wakes;
            wakes = loop.WakeCount;
            return wakes == before;
        }, TimeSpan.FromSeconds(1));

        LandlockedThread.Run(static () => LandlockedThread.AssertRefused("/proc/uptime", OpenFlags.ReadOnly));
        await WaitAsync(() => HasDenial("/proc/uptime"));

        // The descriptor of the trace does not count. The end of the pause after the message does, so it can come a little later.
        await WaitAsync(() => loop.WakeCount > wakes);

        await loop.InvokeAsync(() =>
        {
            watch!.Dispose();
            return Task.CompletedTask;
        });
        loop.Stop();
        await loop.Ended.WaitAsync(Limit);

        bool HasDenial(string path) => logs.Entries.Any(entry => entry.Category == "landlock" && entry.Message.EndsWith($"path={path}", StringComparison.Ordinal));
    }

    private static async Task WaitAsync(Func<bool> condition, TimeSpan? interval = null)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(interval ?? TimeSpan.FromMilliseconds(100), timeout.Token);
    }
}
