// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>One privilege of the kernel that a service can ask for. Without it, the kernel refuses the operation.</summary>
/// <remarks>The numbers are in compiled services, so they never change.</remarks>
public enum KernelRight
{
    /// <summary>Read the messages of the kernel.</summary>
    ReadKernelLog = 0,

    /// <summary>Set the clock of the machine.</summary>
    SetTime = 1,

    /// <summary>Change the network cards, their addresses and the routes.</summary>
    ManageNetwork = 2,

    /// <summary>
    /// Receive the memory of each process that crashes, over the socket <c>coredump-socket</c>. It contains the secrets of that process. The service also sees the control groups of all services, whose
    /// names tell which one has crashed.
    /// </summary>
    ReceiveCrashDumps = 3,

    /// <summary>Read and delete what the kernel kept of its own crashes, in <c>/sys/fs/pstore</c>.</summary>
    ReadKernelCrashes = 4,

    /// <summary>Load drivers and other modules into the kernel, and remove them. The kernel only takes modules that its own package has signed.</summary>
    LoadModules = 5,

    /// <summary>
    /// Learn about devices from <c>/sys</c> and from the socket <c>uevents</c>, and decide who can use them: change the owners, the modes and the links in <c>/dev</c>. The service cannot open a device
    /// itself.
    /// </summary>
    ManageDevices = 6,

    /// <summary>Read the keys of the machine and of the PC that is paired with it.</summary>
    ReadPairing = 7,
}
