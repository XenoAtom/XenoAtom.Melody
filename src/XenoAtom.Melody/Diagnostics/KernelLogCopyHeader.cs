// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The first line of a copy of the kernel log: <c>melody-kernel-log 1 boot-id kernel started last</c>. PID 1 writes the copy, and the log
/// service of a later boot reads it. The records follow, one per line, as <c>/dev/kmsg</c> gives them. A line that starts with a space
/// belongs to the record before.
/// </summary>
/// <param name="BootId">The identifier that the kernel gave to the boot, which is also the name of the file.</param>
/// <param name="Kernel">The release of the kernel.</param>
/// <param name="StartedMs">When the boot started, in Unix milliseconds.</param>
/// <param name="LastSequence">The number of the last record.</param>
internal readonly record struct KernelLogCopyHeader(string BootId, string Kernel, long StartedMs, long LastSequence)
{
    /// <summary>The directory of the copies. Only PID 1 writes there.</summary>
    internal const string DirectoryPath = "/melody/early-log";

    internal const string Extension = ".txt";

    /// <summary>The group that may read the copies: that of the log service.</summary>
    internal const uint ReaderGroupId = 901;

    // With the version of the format.
    private const string Magic = "melody-kernel-log 1 ";
    private const long MaxStartedMs = 253402300799999; // The last one of DateTime.

    internal DateTime Started => DateTime.UnixEpoch.AddMilliseconds(StartedMs);

    /// <summary>Formats the line. Its length does not depend on the last number, which is only known after the records are written.</summary>
    internal string Format() => string.Create(CultureInfo.InvariantCulture, $"{Magic}{BootId} {Kernel} {StartedMs} {LastSequence:D19}\n");

    /// <summary>Parses the line, without its end.</summary>
    internal static bool TryParse(string line, out KernelLogCopyHeader header)
    {
        header = default;
        if (!line.StartsWith(Magic, StringComparison.Ordinal)) return false;
        string[] parts = line[Magic.Length..].Split(' ');
        if (parts.Length != 4 || !Guid.TryParseExact(parts[0], "D", out _) || parts[1].Length == 0 ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long started) || started > MaxStartedMs ||
            !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long last)) return false;
        header = new KernelLogCopyHeader(parts[0], parts[1], started, last);
        return true;
    }
}
