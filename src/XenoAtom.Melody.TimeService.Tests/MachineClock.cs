// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>A clock that the test moves, and that the service can set. Setting it changes neither the timers nor the monotonic clock, as in the kernel.</summary>
internal sealed class MachineClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private long _offset;

    /// <summary>Gets how long the machine runs.</summary>
    internal TimeSpan Uptime => base.GetUtcNow() - Start;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Volatile.Read(ref _offset));

    // The one of the base class would follow the time.
    public override long GetTimestamp() => base.GetUtcNow().Ticks;

    /// <summary>Moves the clock. When this returns, all timers that are due have fired.</summary>
    internal new void Advance(TimeSpan time)
    {
        base.Advance(time);

        // The base class returns without firing them when another thread is just adding a timer: that one does it, some time later. One more timer, the last one that is due, tells when it is done.
        var isDone = new TaskCompletionSource();
        using ITimer last = CreateTimer(_ => isDone.SetResult(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        isDone.Task.Wait();
    }

    internal void Set(DateTimeOffset time) => Volatile.Write(ref _offset, (time - base.GetUtcNow()).Ticks);

    internal void Add(TimeSpan offset) => Interlocked.Add(ref _offset, offset.Ticks);
}
