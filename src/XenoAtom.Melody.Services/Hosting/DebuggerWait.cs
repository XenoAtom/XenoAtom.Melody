// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.Services;

/// <summary>Lets a process wait for a debugger before its own code runs, so that a person can also stop in the constructor.</summary>
internal static class DebuggerWait
{
    /// <summary>The longest wait. System knows it, and gives such a process this time in addition.</summary>
    internal static readonly TimeSpan MaxTime = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(100);

    /// <summary>A debugger attaches first, and then sends the breakpoints that the editor gives to it.</summary>
    private static readonly TimeSpan s_rest = TimeSpan.FromSeconds(1);

    /// <summary>Waits until a debugger is attached and has had time for its breakpoints. After <see cref="MaxTime"/> it gives up.</summary>
    /// <param name="id">The id of the service or of the app.</param>
    /// <param name="platform">The machine, or a test.</param>
    /// <param name="time">The clock.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    internal static async Task RunAsync(string id, ServicePlatform platform, TimeProvider time, CancellationToken cancellationToken)
    {
        platform.Report(id, LogLevel.Info, $"It waits up to {MaxTime.TotalMinutes:0} minutes for a debugger.");
        long start = time.GetTimestamp();
        while (!platform.IsDebuggerAttached)
        {
            if (time.GetElapsedTime(start) >= MaxTime)
            {
                platform.Report(id, LogLevel.Warn, "No debugger has come, so it starts without one.");
                return;
            }
            await Task.Delay(s_interval, time, cancellationToken);
        }
        await Task.Delay(s_rest, time, cancellationToken);
    }
}
