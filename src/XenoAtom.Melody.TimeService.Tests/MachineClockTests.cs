// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The tests of the service rely on what this clock promises.</summary>
[TestClass]
public sealed class MachineClockTests
{
    private static readonly DateTimeOffset s_start = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Advance_FiresAllTimers_AlsoWhenAnotherThreadAddsSome()
    {
        var clock = new MachineClock(s_start);
        bool isOver = false;
        var other = new Thread(() =>
        {
            while (!Volatile.Read(ref isOver)) clock.CreateTimer(static _ => { }, null, TimeSpan.FromDays(1), Timeout.InfiniteTimeSpan).Dispose();
        });
        other.Start();
        try
        {
            for (int i = 0; i < 2_000; i++)
            {
                bool hasFired = false;
                using ITimer timer = clock.CreateTimer(_ => Volatile.Write(ref hasFired, true), null, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                clock.Advance(TimeSpan.FromMilliseconds(1));
                Assert.IsTrue(Volatile.Read(ref hasFired), $"The timer {i} has not fired.");
            }
        }
        finally
        {
            Volatile.Write(ref isOver, true);
            other.Join();
        }
    }

    [TestMethod]
    public void Set_ChangesOnlyTheTime()
    {
        var clock = new MachineClock(s_start);
        bool hasFired = false;
        using ITimer timer = clock.CreateTimer(_ => hasFired = true, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        long start = clock.GetTimestamp();
        clock.Set(s_start.AddYears(1));
        clock.Add(TimeSpan.FromHours(1));
        Assert.AreEqual(s_start.AddYears(1).AddHours(1), clock.GetUtcNow());
        Assert.AreEqual(TimeSpan.Zero, clock.GetElapsedTime(start));
        Assert.IsFalse(hasFired);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(TimeSpan.FromSeconds(1), clock.GetElapsedTime(start));
        Assert.AreEqual(s_start.AddYears(1).AddHours(1).AddSeconds(1), clock.GetUtcNow());
        Assert.IsTrue(hasFired);
    }
}
