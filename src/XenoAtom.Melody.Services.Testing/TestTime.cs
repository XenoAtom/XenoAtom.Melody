// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Testing;

/// <summary>The clock of a test, with timers that fire on a loop as those of <see cref="ServiceLoop.Time"/>.</summary>
internal sealed class TestTime(ServiceLoop loop, TimeProvider time) : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => time.LocalTimeZone;

    public override long TimestampFrequency => time.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

    public override long GetTimestamp() => time.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new Timer(loop, callback, state);
        timer.Start(time, dueTime, period);
        return timer;
    }

    private sealed class Timer(ServiceLoop loop, TimerCallback callback, object? state) : ITimer
    {
        private readonly ExecutionContext? _context = ExecutionContext.Capture();
        private ITimer? _timer;
        private volatile bool _isDisposed;

        internal void Start(TimeProvider time, TimeSpan dueTime, TimeSpan period) =>
            _timer = time.CreateTimer(static state =>
            {
                var timer = (Timer)state!;
                timer.Loop.Post(static state => ((Timer)state!).Fire(), timer);
            }, this, dueTime, period);

        private ServiceLoop Loop => loop;

        private void Fire()
        {
            if (_isDisposed) return;
            if (_context is null) callback(state);
            else ExecutionContext.Run(_context, static timer => ((Timer)timer!).Invoke(), this);
        }

        private void Invoke() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => !_isDisposed && _timer!.Change(dueTime, period);

        public void Dispose()
        {
            _isDisposed = true;
            _timer?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            if (loop.IsCurrent) return ValueTask.CompletedTask;

            // The underlying timer only posts. Its callback may still be running on the service loop.
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return loop.TryPost(static state => ((TaskCompletionSource)state!).SetResult(), ended)
                ? new ValueTask(Task.WhenAny(ended.Task, loop.Ended))
                : ValueTask.CompletedTask;
        }
    }
}
