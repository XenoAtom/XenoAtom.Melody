// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.SystemHost;

/// <summary>Why Stage 2 ends, and what PID 1 does then.</summary>
public enum SystemEnd
{
    /// <summary>PID 1 asked for it, and the boot goes on without this process.</summary>
    Stop,

    /// <summary>Something that Stage 2 needs does not work. PID 1 decides which generation comes next.</summary>
    Failure,

    /// <summary>PID 1 starts Stage 2 again, with this generation or with another one. Where the machine compiles itself, PID 1 first builds the new sources.</summary>
    Restart,

    /// <summary>The machine restarts.</summary>
    Reboot,

    /// <summary>The machine is switched off.</summary>
    PowerOff,
}
