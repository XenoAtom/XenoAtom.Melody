// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Well-defined process exit codes returned by Stage 2 (<c>XenoAtom.Melody.System</c>) to PID 1
/// (<c>XenoAtom.Melody.Bootstrap</c>). Restart/rebuild handling requires matching supervisor support;
/// returning these codes alone does not build or activate a generation.
/// </summary>
public enum SystemExitCode
{
    /// <summary>Clean shutdown requested via <c>SIGTERM</c>, <c>SIGINT</c>, or normal host cancellation.</summary>
    Success = 0,

    /// <summary>Unrecoverable initialization or runtime error.</summary>
    FatalError = 1,

    /// <summary>Clean restart of the active generation was requested.</summary>
    RestartRequested = 42,

    /// <summary>An in-guest source rebuild and activation was requested via the UI or dev channel.</summary>
    RebuildRequested = 75,

    /// <summary>A restart of the machine was requested, to start the copy of the system that an update has written.</summary>
    MachineRestartRequested = 76,
}
