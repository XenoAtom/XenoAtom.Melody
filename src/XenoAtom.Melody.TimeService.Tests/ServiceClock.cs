// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The clock as one process of the service sees it. It knows for how many points in time the service waits.</summary>
internal sealed class ServiceClock(TimeProvider time) : TimeProvider
{
    private int _waitCount;

    /// <summary>Gets for how many points in time the service waits.</summary>
    internal int WaitCount => Volatile.Read(ref _waitCount);

    public override long TimestampFrequency => time.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

    public override long GetTimestamp() => time.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Wait(this, time, callback, state, dueTime, period);

    /// <summary>A timer of <see cref="Task.Delay(TimeSpan, TimeProvider)"/>, which fires once. The wait is over before the service goes on.</summary>
    private sealed class Wait : ITimer
    {
        private readonly ServiceClock _clock;
        private readonly ITimer _timer;
        private bool _isOver;

        internal Wait(ServiceClock clock, TimeProvider time, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _clock = clock;
            _timer = time.CreateTimer(_ =>
            {
                End();
                callback(state);
            }, null, dueTime, period);

            // Not earlier: the test moves the clock as soon as it sees the wait, and a timer that starts after that is late.
            Interlocked.Increment(ref clock._waitCount);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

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

        private void End()
        {
            if (!Interlocked.Exchange(ref _isOver, true)) Interlocked.Decrement(ref _clock._waitCount);
        }
    }
}
