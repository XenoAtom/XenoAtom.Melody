// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// The hardware watchdog of the machine, as PID 1 uses it. It has no timer of its own: when the loops of PID 1 stop, nobody feeds it,
/// and it resets the machine.
/// </summary>
internal sealed class MachineWatchdog
{
    // Writing everything to a slow disk can take longer than any step before.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromMinutes(2);

    private static readonly Logger Log = LogManager.GetLogger("supervisor");

    private Watchdog? _device;
    private TimeSpan _timeout;
    private long _nextFeed;

    /// <summary>
    /// Starts the watchdog, or tells in the log that the machine has none. Its driver is already loaded.
    /// </summary>
    /// <param name="timeout">How long PID 1 may stay silent. With zero, nothing happens.</param>
    public void Start(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || _device is not null) return;
        LinuxResult<Watchdog> opened = Watchdog.Open();
        if (!opened.TryGetValue(out _device))
        {
            string reason = opened.Error == LinuxError.NoSuchFileOrDirectory ? "no driver found a hardware watchdog" : opened.Error.ToString();
            Log.Warn($"Nothing resets this machine when the kernel or PID 1 hangs: {reason}.");
            return;
        }

        if (_device.HasResetMachine) Log.Error("The watchdog has ended an earlier boot: the kernel or PID 1 did not answer any more.");
        SetTimeout(timeout);
        Log.Info($"The watchdog '{_device.Identity}' resets the machine when PID 1 does not answer for {_timeout.TotalSeconds:0} s.");
    }

    /// <summary>Tells the watchdog that PID 1 works. The hardware gets it four times per period, however often the loops call this.</summary>
    public void Feed()
    {
        if (_device is null || Environment.TickCount64 < _nextFeed) return;
        LinuxResult fed = _device.Feed();
        if (fed.IsError) Log.Warn($"The watchdog cannot be fed: {fed.Error}.");
        PlanNextFeed();
    }

    /// <summary>Gives the shutdown more time. A hang in it is still covered.</summary>
    public void ExpectShutdown()
    {
        if (_device is not null && _timeout < ShutdownTimeout) SetTimeout(ShutdownTimeout);
    }

    /// <summary>Stops the watchdog, because the machine stays off.</summary>
    public void Stop()
    {
        if (_device is null) return;
        LinuxResult stopped = _device.Stop();
        if (stopped.IsError) Log.Warn($"The watchdog cannot be stopped: {stopped.Error}.");
        else _device = null;
    }

    /// <summary>Does work that takes long and cannot tell how far it is, and feeds the watchdog meanwhile.</summary>
    /// <param name="work">The work. It runs on another thread.</param>
    /// <param name="limit">When it takes longer, it hangs, and the watchdog can reset the machine.</param>
    /// <param name="interval">The time between two calls of <paramref name="feed"/>.</param>
    /// <param name="feed">Feeds the watchdog.</param>
    /// <returns>The result of the work.</returns>
    internal static T Wait<T>(Func<T> work, TimeSpan limit, TimeSpan interval, Action feed)
    {
        Task<T> task = Task.Run(work);
        for (long start = Environment.TickCount64; Task.WaitAny([task], interval) < 0;)
        {
            if (Environment.TickCount64 - start < limit.TotalMilliseconds) feed();
        }
        return task.GetAwaiter().GetResult();
    }

    private void SetTimeout(TimeSpan timeout)
    {
        LinuxResult<TimeSpan> set = _device!.SetTimeout(timeout);
        if (set.TryGetValue(out TimeSpan actual))
        {
            _timeout = actual;
        }
        else
        {
            Log.Warn($"The watchdog does not support {timeout.TotalSeconds:0} s: {set.Error}.");

            // The driver keeps its time, which nobody chooses below some seconds.
            if (_timeout == TimeSpan.Zero) _timeout = TimeSpan.FromSeconds(4);
            _ = _device.Feed();
        }

        PlanNextFeed();
    }

    private void PlanNextFeed() => _nextFeed = Environment.TickCount64 + (long)(_timeout.TotalMilliseconds / 4);
}
