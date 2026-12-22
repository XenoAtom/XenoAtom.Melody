// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// What a test can choose about its virtual machine. Everything else is as in <c>melody-builder dev</c>.
/// </summary>
public sealed record VmOptions
{
    /// <summary>
    /// Gets the image. Defaults to <see cref="VmImage.Default"/>.
    /// </summary>
    public VmImage? Image { get; init; }

    /// <summary>
    /// Gets the disk for the data of Melody. Without one, the data is in memory and lost at the end.
    /// </summary>
    public VmDisk? Disk { get; init; }

    /// <summary>
    /// Gets arguments that are added at the end of the kernel command line.
    /// </summary>
    public IReadOnlyList<string> KernelArguments { get; init; } = [];

    /// <summary>
    /// Gets the memory in MiB.
    /// </summary>
    public int MemoryMiB { get; init; } = 1536;

    /// <summary>
    /// Gets the number of processors.
    /// </summary>
    public int CpuCount { get; init; } = 2;

    /// <summary>
    /// Gets whether the test makes the kernel panic. Otherwise a panic ends each wait for the console with a failure.
    /// </summary>
    public bool ExpectPanic { get; init; }

    /// <summary>
    /// Gets what returns the ports for one attempt to start QEMU.
    /// </summary>
    internal Func<int, int[]> FindPorts { get; init; } = MelodyVm.FindFreePorts;
}
