// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;

#pragma warning disable MEL003 // It runs in the steps of the DeviceWorker, which are not on the loop.

namespace XenoAtom.Melody.DevicesService;

/// <summary>
/// Loads drivers, and does not wait for one that takes long. Nothing can end a driver that hangs in its start, so it keeps its thread, and the other devices go on without it.
/// When it ends later, its devices appear with events, as those that are plugged in.
/// </summary>
/// <param name="load">Loads a module.</param>
/// <param name="limit">How long to wait for one.</param>
/// <param name="log">Where it tells which driver is late.</param>
internal sealed class DriverLoader(Func<string, LinuxResult> load, TimeSpan limit, Logger log)
{
    /// <summary>More would take all threads that the service may have.</summary>
    internal const int MaxLate = 8;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<LinuxResult>> _running = new(StringComparer.Ordinal);

    /// <summary>Loads a module.</summary>
    /// <returns>The result of the kernel, <see cref="LinuxError.TimedOut"/> when it takes too long, or <see cref="LinuxError.Busy"/> when too many others have not ended.</returns>
    internal LinuxResult Load(string path)
    {
        Task<LinuxResult>? task;
        lock (_gate)
        {
            if (_running.TryGetValue(path, out task))
            {
                // Another device needs it too. It was already waited for.
                if (!task.IsCompleted) return LinuxError.TimedOut;
                _running.Remove(path);
                return task.GetAwaiter().GetResult();
            }

            if (_running.Values.Count(static task => !task.IsCompleted) >= MaxLate) return LinuxError.Busy;
            task = Task.Factory.StartNew(() => load(path), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _running.Add(path, task);
        }

        long start = Stopwatch.GetTimestamp();
        if (task.Wait(limit))
        {
            lock (_gate) _running.Remove(path);
            return task.Result;
        }

        string driver = Path.GetFileName(path);
        log.Warn($"The driver '{driver}' has not started in {limit.TotalSeconds:0.#} s. The other devices go on without it.");
        _ = task.ContinueWith((Task<LinuxResult> ended) =>
        {
            string result = ended.IsFaulted ? ended.Exception.InnerException!.Message : ended.Result.IsSuccess ? "success" : ended.Result.Error.ToString();
            log.Info($"The driver '{driver}' ended its start after {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s: {result}.");
        }, TaskScheduler.Default);
        return LinuxError.TimedOut;
    }

    /// <summary>Tells which drivers have not ended their start. From any thread.</summary>
    internal string Describe()
    {
        lock (_gate)
        {
            string[] names = [.. _running.Where(static pair => !pair.Value.IsCompleted).Select(static pair => Path.GetFileName(pair.Key)).Order(StringComparer.Ordinal)];
            return names.Length == 0 ? "No driver is starting." : $"These drivers have not started: {string.Join(", ", names)}.";
        }
    }
}
