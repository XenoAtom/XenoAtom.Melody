// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The clock as one process of the service sees it. It knows for how many points in time the service waits.</summary>
internal sealed class ServiceClock(TimeProvider time) : TimeProvider
{
    private readonly HashSet<Wait> _waits = [];

    /// <summary>Gets for how many points in time the service waits. One that has come does not count, also when the service has not noticed it yet.</summary>
    internal int WaitCount
    {
        get
        {
            lock (_waits) return _waits.Count(static wait => !wait.HasCome);
        }
    }

    /// <summary>Gets whether the service waits for a time of this length. The deadlines of its calls to other services are such times too.</summary>
    internal bool IsWaiting(TimeSpan time)
    {
        lock (_waits) return _waits.Any(wait => wait.DueTime == time && !wait.HasCome);
    }

    public override long TimestampFrequency => time.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

    public override long GetTimestamp() => time.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Wait(this, time, callback, state, dueTime, period);

    /// <summary>A timer. Its wait is over before the service goes on.</summary>
    private sealed class Wait : ITimer
    {
        private readonly ServiceClock _clock;
        private readonly ITimer _timer;

        // Under the lock of the waits.
        private long _start;
        private TimeSpan _dueTime;

        internal Wait(ServiceClock clock, TimeProvider time, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _clock = clock;
            _timer = time.CreateTimer(_ =>
            {
                End();
                callback(state);
            }, null, dueTime, period);
            Begin(dueTime);
        }

        internal TimeSpan DueTime => _dueTime;

        internal bool HasCome => _clock.GetElapsedTime(_start) >= _dueTime;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            End();
            bool isChanged = _timer.Change(dueTime, period);
            Begin(dueTime);
            return isChanged;
        }

        public void Dispose()
        {
            End();
            _timer.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            End();
            return _timer.DisposeAsync();
        }

        /// <summary>Not before the timer runs: the test moves the clock as soon as it sees the wait, and a timer that starts after that is late.</summary>
        private void Begin(TimeSpan dueTime)
        {
            if (dueTime == Timeout.InfiniteTimeSpan) return;
            lock (_clock._waits)
            {
                _start = _clock.GetTimestamp();
                _dueTime = dueTime;
                _clock._waits.Add(this);
            }
        }

        private void End()
        {
            lock (_clock._waits) _clock._waits.Remove(this);
        }
    }
}
