// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;

namespace XenoAtom.Melody.Services;

// The timers, in a binary heap with the next one first. Each timer knows its position, so that one that is changed or disposed leaves nothing behind.
public sealed partial class ServiceLoop
{
    private readonly List<LoopTimer> _timers = [];
    private long _lastSequence;

    private void RunTimers()
    {
        // A timer that is set to 0 by its own callback comes with the next turn.
        long now = Stopwatch.GetTimestamp();
        while (!_isStopping)
        {
            LoopTimer timer;
            lock (_gate)
            {
                if (_timers.Count == 0 || _timers[0].Due > now) return;
                timer = _timers[0];
                Remove(timer);

                // Periods that passed while the loop was busy are skipped.
                if (timer.Period > 0) Add(timer, Math.Max(timer.Due + timer.Period, now + 1));
            }
            Run(static state => ((LoopTimer)state!).Fire(), timer);
        }
    }

    /// <summary>Gets the time until the next timer. Under the lock.</summary>
    private TimeSpan GetDelay()
    {
        if (_timers.Count == 0) return Timeout.InfiniteTimeSpan;
        long ticks = _timers[0].Due - Stopwatch.GetTimestamp();
        return ticks <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)Math.Ceiling(ticks * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
    }

    /// <summary>Under the lock.</summary>
    private void Add(LoopTimer timer, long due)
    {
        timer.Due = due;
        timer.Sequence = ++_lastSequence;
        timer.Index = _timers.Count;
        _timers.Add(timer);
        MoveUp(timer);
    }

    /// <summary>Under the lock.</summary>
    private void Remove(LoopTimer timer)
    {
        int index = timer.Index;
        if (index < 0) return;
        timer.Index = -1;
        LoopTimer last = _timers[^1];
        _timers.RemoveAt(_timers.Count - 1);
        if (last == timer) return;
        _timers[index] = last;
        last.Index = index;
        MoveUp(last);
        MoveDown(last);
    }

    private void MoveUp(LoopTimer timer)
    {
        while (timer.Index > 0)
        {
            LoopTimer parent = _timers[(timer.Index - 1) / 2];
            if (!timer.IsBefore(parent)) return;
            Swap(timer, parent);
        }
    }

    private void MoveDown(LoopTimer timer)
    {
        while (true)
        {
            int child = timer.Index * 2 + 1;
            if (child >= _timers.Count) return;
            if (child + 1 < _timers.Count && _timers[child + 1].IsBefore(_timers[child])) child++;
            if (!_timers[child].IsBefore(timer)) return;
            Swap(timer, _timers[child]);
        }
    }

    private void Swap(LoopTimer first, LoopTimer second)
    {
        (first.Index, second.Index) = (second.Index, first.Index);
        _timers[first.Index] = first;
        _timers[second.Index] = second;
    }

    /// <summary>The clock of the system, with timers of the loop.</summary>
    private sealed class LoopTime(ServiceLoop loop) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new LoopTimer(loop, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    private sealed class LoopTimer(ServiceLoop loop, TimerCallback callback, object? state) : ITimer
    {
        // As with the timers of .NET, the callback has the context of the code that created the timer.
        private readonly ExecutionContext? _context = ExecutionContext.Capture();
        private bool _isDisposed;

        // The loop sets these under its lock.
        internal long Due;
        internal long Sequence;
        internal long Period;
        internal int Index = -1;

        internal bool IsBefore(LoopTimer other) => Due < other.Due || (Due == other.Due && Sequence < other.Sequence);

        internal void Fire()
        {
            // Another callback can have disposed it, after it was taken out of the heap.
            if (Volatile.Read(ref _isDisposed)) return;
            if (_context is null) callback(state);
            else ExecutionContext.Run(_context, static timer => ((LoopTimer)timer!).Invoke(), this);
        }

        private void Invoke() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            long due = GetTicks(dueTime, nameof(dueTime));
            long periodTicks = GetTicks(period, nameof(period));
            bool isWakeNeeded;
            lock (loop._gate)
            {
                if (_isDisposed || loop._hasEnded) return false;
                loop.Remove(this);
                Period = periodTicks;
                if (due < 0) return true;
                loop.Add(this, Stopwatch.GetTimestamp() + due);

                // The loop sleeps until the timer that was the next one before.
                isWakeNeeded = loop._isWaiting && Index == 0;
                if (isWakeNeeded) loop._isWaiting = false;
            }
            if (isWakeNeeded) loop._poller.Wake();
            return true;
        }

        public void Dispose()
        {
            lock (loop._gate)
            {
                _isDisposed = true;
                loop.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();

            // The callback can run at this moment on the loop. It has ended when the loop comes to the next one.
            if (loop.IsCurrent) return ValueTask.CompletedTask;
            var isOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return loop.TryPost(static state => ((TaskCompletionSource)state!).SetResult(), isOver) ? new ValueTask(Task.WhenAny(isOver.Task, loop.Ended)) : ValueTask.CompletedTask;
        }

        /// <summary>Converts a time as the timers of .NET do. -1 means never.</summary>
        private static long GetTicks(TimeSpan time, string name)
        {
            if (time == Timeout.InfiniteTimeSpan) return -1;
            ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero, name);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(time, TimeSpan.FromMilliseconds(uint.MaxValue - 1), name);
            (long seconds, long rest) = Math.DivRem(time.Ticks, TimeSpan.TicksPerSecond);
            return seconds * Stopwatch.Frequency + rest * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        }
    }
}
