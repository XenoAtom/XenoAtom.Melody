// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class ServiceLoopTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private ServiceLoop _loop = null!;

    public required TestContext TestContext { get; init; }

    [TestInitialize]
    public void Start() => _loop = ServiceLoop.Start("test loop");

    [TestCleanup]
    public async Task StopAsync()
    {
        _loop.Stop();
        await _loop.Ended.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task Post_RunsInOrderOnTheThreadOfTheLoop()
    {
        var order = new List<int>();
        string? thread = null;
        for (int i = 0; i < 1000; i++) _loop.Post(state => order.Add((int)state!), i);
        await RunAsync(() => thread = Thread.CurrentThread.Name);

        CollectionAssert.AreEqual(Enumerable.Range(0, 1000).ToArray(), order);
        Assert.AreEqual("test loop", thread);
    }

    [TestMethod]
    public async Task Post_FromFourThreads_LosesNothingAndKeepsTheOrderOfEach()
    {
        const int Count = 25_000;
        var received = new List<int>[4];
        for (int i = 0; i < 4; i++) received[i] = new List<int>(Count);

        Thread[] threads = [.. Enumerable.Range(0, 4).Select(index => new Thread(() =>
        {
            for (int i = 0; i < Count; i++) _loop.Post(state => received[index].Add((int)state!), i);
        }))];
        foreach (Thread thread in threads) thread.Start();
        foreach (Thread thread in threads) thread.Join();
        await RunAsync(() => { });

        foreach (List<int> values in received) CollectionAssert.AreEqual(Enumerable.Range(0, Count).ToArray(), values);
    }

    [TestMethod]
    public async Task Await_ContinuesOnTheLoop()
    {
        await _loop.InvokeAsync(async () =>
        {
            Assert.AreSame(_loop, SynchronizationContext.Current);
            await Task.Run(() => Assert.IsFalse(_loop.IsCurrent));
            Assert.IsTrue(_loop.IsCurrent);
            await Task.Yield();
            Assert.IsTrue(_loop.IsCurrent);
        }).WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task Wake_HappensOnlyWhenTheLoopSleeps()
    {
        await WaitUntilAsleepAsync();
        long before = _loop.WakeCount;

        // Posted by the loop itself: it is awake.
        await RunAsync(() =>
        {
            for (int i = 0; i < 100; i++) _loop.Post(_ => { }, null);
        });
        Assert.AreEqual(before + 1, _loop.WakeCount);

        // Posted while the loop is busy: it looks again before it sleeps.
        await WaitUntilAsleepAsync();
        using var isBusy = new ManualResetEventSlim();
        using var canGoOn = new ManualResetEventSlim();
        _loop.Post(_ =>
        {
            isBusy.Set();
            canGoOn.Wait();
        }, null);
        isBusy.Wait();
        before = _loop.WakeCount;
        for (int i = 0; i < 100; i++) _loop.Post(_ => { }, null);
        using ITimer timer = _loop.Time.CreateTimer(_ => { }, null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        Assert.AreEqual(before, _loop.WakeCount);
        canGoOn.Set();
        await RunAsync(() => { });
    }

    [TestMethod]
    public async Task Timer_FiresWhileTheLoopSleeps()
    {
        await WaitUntilAsleepAsync();
        var fired = new TaskCompletionSource<(bool IsOnLoop, TimeSpan Elapsed)>();
        long start = Stopwatch.GetTimestamp();
        using ITimer timer = _loop.Time.CreateTimer(_ => fired.SetResult((_loop.IsCurrent, Stopwatch.GetElapsedTime(start))), null, TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);

        (bool isOnLoop, TimeSpan elapsed) = await fired.Task.WaitAsync(s_timeout);
        Assert.IsTrue(isOnLoop);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50), elapsed);
    }

    [TestMethod]
    public async Task Timers_FireInTheOrderOfTheirTimes()
    {
        var random = new Random(1);
        int[] delays = [.. Enumerable.Range(1, 200)];
        random.Shuffle(delays);

        // A timer is due at its creation plus its delay. The creation of all takes longer than a millisecond on a busy machine, so the order of the delays is not always the right one.
        var earliest = new TimeSpan[delays.Length];
        var latest = new TimeSpan[delays.Length];
        TaskCompletionSource[] fired = [.. delays.Select(static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        var order = new List<int>();
        var timers = new ITimer[delays.Length];
        long start = Stopwatch.GetTimestamp();
        await RunAsync(() =>
        {
            for (int i = 0; i < delays.Length; i++)
            {
                int index = i;
                TimeSpan delay = TimeSpan.FromMilliseconds(delays[i]);
                earliest[i] = Stopwatch.GetElapsedTime(start) + delay;
                timers[i] = _loop.Time.CreateTimer(_ =>
                {
                    order.Add(index);
                    fired[index].SetResult();
                }, null, delay, Timeout.InfiniteTimeSpan);
                latest[i] = Stopwatch.GetElapsedTime(start) + delay + TimeSpan.FromTicks(1); // It was cut to 100 ns.
            }
        });

        // Every third one is disposed, from the middle of the heap. The first ones can have fired before.
        for (int i = 0; i < timers.Length; i += 3) timers[i].Dispose();
        await Task.WhenAll(fired.Where(static (_, i) => i % 3 != 0).Select(static source => source.Task)).WaitAsync(s_timeout);

        // On the loop, because one that was disposed too late can still fire.
        int[] all = [];
        await RunAsync(() => all = [.. order]);
        TimeSpan before = TimeSpan.Zero;
        foreach (int i in all)
        {
            Assert.IsLessThanOrEqualTo(latest[i], before, $"The timer of {delays[i]} ms is late.");
            if (earliest[i] > before) before = earliest[i];
        }
    }

    [TestMethod]
    public async Task Timer_WithAPeriod_FiresUntilItIsDisposed()
    {
        int count = 0;
        var third = new TaskCompletionSource();
        ITimer timer = _loop.Time.CreateTimer(_ =>
        {
            if (++count == 3) third.SetResult();
        }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        await third.Task.WaitAsync(s_timeout);

        await timer.DisposeAsync();
        int after = Volatile.Read(ref count);
        await Task.Delay(30, TestContext.CancellationToken);
        Assert.AreEqual(after, Volatile.Read(ref count));
        Assert.IsFalse(timer.Change(TimeSpan.Zero, TimeSpan.Zero));
    }

    [TestMethod]
    public async Task Send_RunsNowAndGivesTheExceptionToTheCaller()
    {
        bool isOnLoop = false;
        _loop.Send(_ => isOnLoop = _loop.IsCurrent, null);
        Assert.IsTrue(isOnLoop);
        Assert.AreEqual("known", Assert.ThrowsExactly<FormatException>(() => _loop.Send(_ => throw new FormatException("known"), null)).Message);

        // On the loop, waiting for it would never end.
        await RunAsync(() =>
        {
            bool hasRun = false;
            _loop.Send(_ => hasRun = true, null);
            Assert.IsTrue(hasRun);
        });
    }

    [TestMethod]
    public async Task Stop_RunsWhatWasPostedBefore()
    {
        ServiceLoop loop = ServiceLoop.Start("short");
        int count = 0;
        for (int i = 0; i < 1000; i++) loop.Post(_ => count++, null);
        loop.Stop();
        await loop.Ended.WaitAsync(s_timeout);
        Assert.AreEqual(1000, count);

        // Nothing runs anymore, and nothing hangs.
        loop.Post(_ => count++, null);
        loop.Stop();
        Assert.ThrowsExactly<InvalidOperationException>(() => loop.Send(_ => count++, null));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => loop.InvokeAsync(() => Task.CompletedTask));
        using ITimer timer = loop.Time.CreateTimer(_ => count++, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        await timer.DisposeAsync();
        Assert.AreEqual(1000, count);
    }

    [TestMethod]
    public async Task InvokeAsync_FailsWhenTheLoopEndsFirst()
    {
        Task late = Task.CompletedTask;
        bool hasRun = false;
        await RunAsync(() =>
        {
            _loop.Stop();
            late = _loop.InvokeAsync(() =>
            {
                hasRun = true;
                return Task.CompletedTask;
            });
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => late.WaitAsync(s_timeout));
        Assert.IsFalse(hasRun);
    }

    [TestMethod]
    public async Task Exception_IsToldAndTheLoopGoesOn()
    {
        var failure = new TaskCompletionSource<Exception>();
        _loop.OnFailure = failure.SetResult;
        _loop.Post(_ => throw new FormatException("known"), null);
        Assert.AreEqual("known", (await failure.Task.WaitAsync(s_timeout)).Message);
        await RunAsync(() => { });
    }

    [TestMethod]
    public async Task GroupThatIsLeftOpen_IsToldOnce()
    {
        var failures = new List<Exception>();
        _loop.OnFailure = failures.Add;
        await RunAsync(() => { using JsonRpcGroup group = JsonRpcGroup.Begin(); });
        await RunAsync(() => Assert.IsEmpty(failures));
        await RunAsync(() => JsonRpcGroup.Begin());
        await RunAsync(() => { });
        await RunAsync(() => StringAssert.Contains(Assert.ContainsSingle(failures).Message, "A group of calls was left open"));
    }

    [TestMethod]
    public async Task Callback_LeavesNothingBehindForTheNextOne()
    {
        var local = new AsyncLocal<string?>();
        _loop.Post(_ =>
        {
            local.Value = "left behind";
            SynchronizationContext.SetSynchronizationContext(null);
        }, null);
        await RunAsync(() =>
        {
            Assert.IsNull(local.Value);
            Assert.AreSame(_loop, SynchronizationContext.Current);
        });
    }

    [TestMethod]
    public async Task BlockedLoop_IsToldOnceWithItsTime()
    {
        var blocked = new List<TimeSpan>();
        _loop.OnBlocked = (time, method) =>
        {
            blocked.Add(time);
            Assert.IsNull(method);
        };
        await RunAsync(() => Thread.Sleep(150));
        await RunAsync(() => { });
        Assert.HasCount(1, blocked);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100), blocked[0]);
    }

    private Task RunAsync(Action action) => _loop.InvokeAsync(() =>
    {
        action();
        return Task.CompletedTask;
    }).WaitAsync(s_timeout);

    /// <summary>Waits until the loop has nothing more to do. It cannot tell that itself, so a wake-up is tried.</summary>
    private async Task WaitUntilAsleepAsync()
    {
        while (true)
        {
            await RunAsync(() => { });
            await Task.Delay(20, TestContext.CancellationToken);
            long before = _loop.WakeCount;
            _loop.Post(_ => { }, null);
            if (_loop.WakeCount == before) continue;
            await Task.Delay(20, TestContext.CancellationToken);
            return;
        }
    }
}
