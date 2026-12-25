// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using LogEntry = XenoAtom.Melody.Contracts.LogEntry;

namespace XenoAtom.Melody.Dashboard.Tests;

/// <summary>What the machine of a test has.</summary>
internal static class Samples
{
    internal const int Width = 800, Height = 600;

    internal static readonly DateTimeOffset Time = new(2026, 12, 23, 5, 17, 32, TimeSpan.Zero);

    /// <summary>A time zone that each computer has. It never changes its clocks.</summary>
    internal static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    internal static ServiceStatus Service(string id, ServiceState state = ServiceState.Ready, int restarts = 0) =>
        new(id, "1.0.0", state, Time, state is ServiceState.Stopped or ServiceState.Failed ? null : 42, restarts);

    internal static LogEntry Message(string text, LogLevel level = LogLevel.Info) => new(1, Time, TimeSpan.FromSeconds(3), level, "melody.log", 42, "test", 0, text, null);

    /// <summary>Gets the pixels of a state, as the screen shows them.</summary>
    internal static uint[] Draw(DashboardState state, int width = Width, int height = Height)
    {
        var pixels = new uint[width * height];
        DashboardView.Draw(new Canvas(pixels, width, height), state);
        return pixels;
    }
}
