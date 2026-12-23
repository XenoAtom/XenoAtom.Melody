// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>One privilege of the kernel that a service can ask for. Without it, the kernel refuses the operation.</summary>
public enum KernelRight
{
    /// <summary>Read the messages of the kernel.</summary>
    ReadKernelLog = 0,

    /// <summary>Set the clock of the machine.</summary>
    SetTime = 1,

    /// <summary>Change the network cards, their addresses and the routes.</summary>
    ManageNetwork = 2,
}
