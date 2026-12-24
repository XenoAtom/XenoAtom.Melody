// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.System.Tests;

/// <summary>A clock that only the test moves, from one timer to the next. So each timer sees exactly its own time, also one that was created by the timer before.</summary>
internal sealed class ManualTime : TimeProvider
{
    private static readonly DateTimeOffset s_start = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    private readonly Lock _gate = new();
    private readonly List<Timer> _timers = [];

    // As a machine that was switched on 2 seconds before.
    private long _now = TimeSpan.FromSeconds(2).Ticks;

    /// <summary>Gets or sets how wrong the wall clock is.</summary>
    internal TimeSpan ClockError { get; set; }

    internal TimeSpan SinceBoot => new(GetTimestamp());

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _now;
    }

    public override DateTimeOffset GetUtcNow() => s_start.AddTicks(GetTimestamp()) + ClockError;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Gets whether a timer ends exactly after this time. What starts it can come over the thread pool, so a test waits for it before it moves the clock.</summary>
    internal bool HasTimer(TimeSpan dueTime)
    {
        lock (_gate) return _timers.Exists(timer => timer.Due == _now + dueTime.Ticks);
    }

    /// <summary>The loop is busy. Time passes, but the next turn has not run the timers yet.</summary>
    internal void DelayTimers(TimeSpan elapsed)
    {
        lock (_gate) _now += elapsed.Ticks;
    }

    /// <summary>Moves to the next timer and fires it, or to the end when no timer comes before.</summary>
    /// <returns><see langword="false"/> at the end.</returns>
    internal bool MoveToNext(TimeSpan end)
    {
        Timer? next;
        lock (_gate)
        {
            next = _timers.Where(timer => timer.Due <= end.Ticks).MinBy(static timer => timer.Due);
            _now = next is null ? end.Ticks : Math.Max(_now, next.Due);
            if (next is not null) _timers.Remove(next);
        }
        next?.Callback();
        return next is not null;
    }

    private sealed class Timer(ManualTime time, Action callback) : ITimer
    {
        internal readonly Action Callback = callback;
        internal long Due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
            lock (time._gate)
            {
                time._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = time._now + dueTime.Ticks;
                time._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (time._gate) time._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
