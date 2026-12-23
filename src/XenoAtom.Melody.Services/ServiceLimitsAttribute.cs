// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Sets how much of the machine the service can use. Each value is at least 1. What is not set has the default of the image.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, Inherited = false)]
public sealed class ServiceLimitsAttribute : Attribute
{
    /// <summary>Gets or sets the memory in MiB. A service that needs more is ended by the kernel.</summary>
    public int MemoryMiB { get; set; }

    /// <summary>Gets or sets the number of processes and threads.</summary>
    public int Processes { get; set; }

    /// <summary>Gets or sets the time of the processors in percent. One processor is 100, two are 200.</summary>
    public int CpuPercent { get; set; }

    /// <summary>Gets or sets the number of open files, connections included.</summary>
    public int OpenFiles { get; set; }
}
