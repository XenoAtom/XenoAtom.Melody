// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The dumps of processes that crash while nobody receives them over <see cref="CoreDumpSocket"/>. The kernel writes them into files, and System gives these to the service that keeps the reports.
/// </summary>
/// <remarks>
/// Only System leaves such a file. The kernel looks for the directory as the crashed process does, and a service does not see it. So nothing is written then, and the process ends at once.
/// </remarks>
internal static class CoreDumpFiles
{
    /// <summary>The setting of the kernel that names the receiver of the dumps.</summary>
    internal const string PatternPath = "/proc/sys/kernel/core_pattern";

    /// <summary>The directory of the files, which only root can enter.</summary>
    internal const string Directory = "/melody/crash-early";

    /// <summary>The most bytes of a file. The registers and the names of the mapped files come first, and nobody reads the memory after them.</summary>
    internal const ulong MaxBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The most files, so that a System that crashes again and again does not fill the disk. The rescue mode starts after three crashes, and has to find all of them, with room for one of its own.
    /// </summary>
    internal const int MaxCount = 4;

    private const string Prefix = "core.";

    /// <summary>Creates the directory, and makes room for the next file.</summary>
    /// <exception cref="IOException">The files cannot be changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The directory is a link, or belongs to somebody else.</exception>
    internal static void Prepare(string directory = Directory)
    {
        PrivateDirectory.CreateOrRestrict(directory);
        foreach ((string path, _) in Find(directory).SkipLast(MaxCount - 1)) File.Delete(path);
    }

    /// <summary>Has the kernel write all dumps into files from now on. No process waits for anybody then.</summary>
    /// <exception cref="IOException">The kernel has refused it.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root.</exception>
    internal static void Use() => File.WriteAllText(PatternPath, $"{Directory}/{Prefix}%p");

    /// <summary>Finds the files.</summary>
    /// <returns>The path of each file and the process that has crashed, the oldest first.</returns>
    /// <exception cref="IOException">The directory cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root.</exception>
    internal static IReadOnlyList<(string Path, int ProcessId)> Find(string directory = Directory)
    {
        if (!System.IO.Directory.Exists(directory)) return [];
        var files = new List<(string Path, int ProcessId)>();
        foreach (string path in System.IO.Directory.EnumerateFiles(directory, Prefix + "*").OrderBy(File.GetLastWriteTimeUtc))
        {
            if (int.TryParse(Path.GetFileName(path.AsSpan())[Prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int processId) && processId > 0) files.Add((path, processId));
        }

        return files;
    }
}
