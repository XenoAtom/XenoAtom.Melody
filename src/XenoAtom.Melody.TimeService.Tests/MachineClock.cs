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

    internal void Set(DateTimeOffset time) => Volatile.Write(ref _offset, (time - base.GetUtcNow()).Ticks);

    internal void Add(TimeSpan offset) => Interlocked.Add(ref _offset, offset.Ticks);
}
