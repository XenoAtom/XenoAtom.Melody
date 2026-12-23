// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Runtime;

/// <summary>The limits of the process of System itself. Its children get the ones of their <see cref="Capabilities.ResourceQuota"/>.</summary>
internal static class ProcessLimits
{
    /// <summary>
    /// Raises the number of files that this process can have open. System calls it at its start: each connection of a service is a descriptor
    /// in System, and the kernel gives a process 4096 at most when nobody raises it. A limit that is already higher stays.
    /// </summary>
    /// <param name="count">The number of files.</param>
    /// <exception cref="LinuxException">The caller is not root, or <paramref name="count"/> is above <c>/proc/sys/fs/nr_open</c>.</exception>
    internal static void RaiseOpenFiles(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        RLimitEntry limit = LinuxProcess.GetRLimit(RLimitResource.NoFile).ThrowIfError("get the limit of open files");
        ulong wanted = (ulong)count;
        if (limit.SoftLimit >= wanted) return;
        LinuxProcess.SetRLimit(limit with { SoftLimit = wanted, HardLimit = Math.Max(limit.HardLimit, wanted) }).ThrowIfError($"raise the limit of open files to {count}");
    }
}
