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

    /// <summary>Gets the time of the machine, to the minute.</summary>
    internal string Time { get; init; } = "";

    /// <summary>Gets whether the pointer is on the button.</summary>
    internal bool IsButtonHovered { get; init; }

    /// <summary>Gets whether the demo starts now. The button does nothing meanwhile.</summary>
    internal bool IsDemoStarting { get; init; }

    /// <summary>Gets why the demo did not start the last time, or <see langword="null"/>.</summary>
    internal string? DemoFault { get; init; }
}
