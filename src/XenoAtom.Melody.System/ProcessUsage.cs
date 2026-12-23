// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What a process has used, for the tests that measure it.</summary>
/// <param name="ProcessorTime">The time that all its threads have run.</param>
/// <param name="PrivateBytes">The memory that no other process has.</param>
/// <param name="ProportionalBytes">The same with its part of the memory that it shares, so the sum of all processes counts each page once.</param>
internal readonly record struct ProcessUsage(TimeSpan ProcessorTime, long PrivateBytes, long ProportionalBytes)
{
    /// <summary>Reads what a process has used until now.</summary>
    /// <param name="processId">The process.</param>
    /// <exception cref="ArgumentException">There is no such process.</exception>
    /// <exception cref="IOException">The process has ended meanwhile.</exception>
    public static ProcessUsage Read(int processId)
    {
        using Process process = Process.GetProcessById(processId);
        return Parse(process.TotalProcessorTime, File.ReadAllText($"/proc/{processId}/smaps_rollup"));
    }

    /// <summary>Parses the lines of <c>smaps_rollup</c>, such as <c>Private_Dirty:  123 kB</c>.</summary>
    internal static ProcessUsage Parse(TimeSpan processorTime, string memory)
    {
        long privateBytes = 0, proportionalBytes = 0;
        foreach (ReadOnlySpan<char> line in memory.AsSpan().EnumerateLines())
        {
            int colon = line.IndexOf(':');
            if (colon < 0 || !line.EndsWith(" kB")) continue;
            ReadOnlySpan<char> name = line[..colon];
            if (name is not ("Private_Clean" or "Private_Dirty" or "Pss")) continue;
            long bytes = long.Parse(line[(colon + 1)..^3], NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture) * 1024;
            if (name is "Pss") proportionalBytes = bytes;
            else privateBytes += bytes;
        }
        return new ProcessUsage(processorTime, privateBytes, proportionalBytes);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{ProcessorTime.TotalMilliseconds:0} ms of processor time, {PrivateBytes / 1048576.0:0.0} MiB of private memory, {ProportionalBytes / 1048576.0:0.0} MiB with its part of the shared memory");
}
