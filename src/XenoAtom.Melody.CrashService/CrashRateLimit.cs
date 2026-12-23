// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.CrashService;

/// <summary>Counts the crashes of each component. One that keeps crashing must not keep the receiver of the dumps busy or fill the log.</summary>
/// <remarks>Any thread can use it.</remarks>
internal sealed class CrashRateLimit
{
    // Crashes of one component reported in one minute.
    private const int MaxReportsPerMinute = 5;

    private static readonly Logger Log = LogManager.GetLogger("crash");
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<long>> _recent = new(StringComparer.Ordinal);

    /// <summary>Counts a crash, unless the component has reached its limit.</summary>
    /// <param name="component">The component.</param>
    /// <param name="now">The time in milliseconds, from a clock that never goes back.</param>
    /// <returns><see langword="false"/> if the crash gets no report.</returns>
    internal bool TryCount(string component, long now)
    {
        const int Minute = 60_000;
        lock (_gate)
        {
            if (!_recent.TryGetValue(component, out Queue<long>? times))
            {
                // Do not reset the quotas of active components when the table fills.
                if (_recent.Count >= 256)
                {
                    foreach (var pair in _recent)
                    {
                        if (now - pair.Value.Last() >= Minute) _recent.Remove(pair.Key);
                    }

                    if (_recent.Count >= 256) return false;
                }

                _recent[component] = times = new Queue<long>(MaxReportsPerMinute);
            }

            while (times.TryPeek(out long oldest) && now - oldest >= Minute) times.Dequeue();
            if (times.Count == MaxReportsPerMinute) return false;
            times.Enqueue(now);
            if (times.Count < MaxReportsPerMinute) return true;
        }

        Log.Warn($"Component '{component}' keeps crashing: the report limit for one minute has been reached.");
        return true;
    }
}
