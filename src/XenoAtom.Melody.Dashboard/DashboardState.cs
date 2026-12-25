// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Dashboard;

/// <summary>Everything that the dashboard shows. Two equal states have the same picture.</summary>
internal sealed record DashboardState
{
    /// <summary>Gets the services, sorted by their id.</summary>
    internal ServiceStatus[] Services { get; init; } = [];

    /// <summary>Gets why the services are not known, or <see langword="null"/>.</summary>
    internal string? ServicesFault { get; init; }

    /// <summary>Gets the last messages, the newest one at the end.</summary>
    internal LogEntry[] Messages { get; init; } = [];

    /// <summary>Gets why the messages are not known, or <see langword="null"/>.</summary>
    internal string? MessagesFault { get; init; }

    /// <summary>Gets the address of the machine in the network.</summary>
    internal string Address { get; init; } = "";

    /// <summary>Gets the names of the PCs that are connected with the machine now, with a comma between them.</summary>
    internal string Controllers { get; init; } = "";

    /// <summary>Gets the time of the machine, to the minute, or <see langword="null"/> before it is known.</summary>
    internal DateTimeOffset? Time { get; init; }

    /// <summary>Gets the time zone of the machine, in which all times are shown.</summary>
    internal TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>Gets the button that the pointer is on, or <see langword="null"/>.</summary>
    internal DashboardButton? Hovered { get; init; }

    /// <summary>Gets the button whose app starts now, or <see langword="null"/>. The buttons do nothing meanwhile.</summary>
    internal DashboardButton? Starting { get; init; }

    /// <summary>Gets why the last button brought no app to the front, or <see langword="null"/>.</summary>
    internal string? StartFault { get; init; }
}

/// <summary>A button that starts an app.</summary>
/// <param name="Text">Its text.</param>
/// <param name="App">The id of the app.</param>
internal sealed record DashboardButton(string Text, string App)
{
    internal static readonly DashboardButton Demo = new("Start the demo", "melody.demo"), Settings = new("Settings", "melody.settings-page");

    /// <summary>All buttons, from left to right.</summary>
    internal static readonly DashboardButton[] All = [Demo, Settings];
}
