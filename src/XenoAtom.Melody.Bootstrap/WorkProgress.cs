// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Tells work that takes long from work that hangs. PID 1 feeds the watchdog beside it only while it goes on.
/// </summary>
internal sealed class WorkProgress
{
    private static readonly Logger Log = LogManager.GetLogger("supervisor");

    private long _last;

    /// <summary>Tells that the work goes on. Any thread may call it.</summary>
    public void Report() => Volatile.Write(ref _last, Environment.TickCount64);

    /// <summary>
    /// Waits for the end of the work.
    /// </summary>
    /// <param name="work">The work.</param>
    /// <param name="limit">How long nothing may happen until <paramref name="feed"/> is not called any more.</param>
    /// <param name="interval">How often <paramref name="feed"/> is called.</param>
    /// <param name="feed">Feeds the watchdog.</param>
    public void Wait(Task work, TimeSpan limit, TimeSpan interval, Action feed)
    {
        Report();
        bool hangs = false;
        while (Task.WaitAny([work], interval) < 0)
        {
            bool goesOn = Environment.TickCount64 - Volatile.Read(ref _last) < limit.TotalMilliseconds;
            if (goesOn) feed();
            else if (!hangs) Log.Error($"Nothing has happened for {limit.TotalMinutes:0} minutes. PID 1 does not feed the watchdog any more, so that it resets the machine.");
            hangs = !goesOn;
        }
    }
}
