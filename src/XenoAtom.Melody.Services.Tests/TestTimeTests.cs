// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class TestTimeTests
{
    [TestMethod]
    public async Task DisposeAsync_WaitsForTheCallbackOnTheServiceLoop()
    {
        ServiceLoop loop = ServiceLoop.Start("test timer");
        var time = new FakeTimeProvider();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using ITimer timer = new TestTime(loop, time).CreateTimer(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            ValueTask disposed = timer.DisposeAsync();
            bool endedBeforeCallback = disposed.IsCompleted;
            release.Set();
            await disposed.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(endedBeforeCallback, "Disposing a timer must wait for its callback, also with a clock supplied by the test.");
        }
        finally
        {
            release.Set();
            loop.Stop();
            await loop.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    public async Task DisposeAsync_OnTheServiceLoop_DoesNotWaitForItself()
    {
        ServiceLoop loop = ServiceLoop.Start("test timer");
        var time = new FakeTimeProvider();
        try
        {
            await loop.InvokeAsync(async () =>
            {
                ITimer timer = new TestTime(loop, time).CreateTimer(_ => Assert.Fail("Disposed timer fired."), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                await timer.DisposeAsync();
                time.Advance(TimeSpan.FromSeconds(1));
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            loop.Stop();
            await loop.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
