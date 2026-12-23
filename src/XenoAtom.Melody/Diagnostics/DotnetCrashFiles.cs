// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>The reports that .NET writes when a process crashes: the type of the exception and the C# stacks of all threads, which a dump of the kernel does not have.</summary>
internal static class DotnetCrashFiles
{
    /// <summary>The folder for the reports of System.</summary>
    internal const string SystemFolder = CoreDumpSocket.Directory;

    /// <summary>The folder for the reports of a service, as the service sees it. Each process has one of its own, in memory.</summary>
    internal const string ServiceFolder = "/run/melody/crash";

    // .NET creates it in the folder that it was given.
    private const string SubFolder = ".dotnet/crash-reports";
    private const string Extension = ".crashreport.json";

    // Less than the 10 seconds after which System is killed, or kills a service, that was aborted because it hangs.
    private const string TimeoutSeconds = "5";

    /// <summary>Sets the variables that make .NET write a report.</summary>
    /// <param name="environment">The environment of the process.</param>
    /// <param name="folder">An existing folder into which the process can write.</param>
    internal static void AddVariables(IDictionary<string, string> environment, string folder)
    {
        environment["DOTNET_EnableCrashReportOnly"] = "1";
        environment["DOTNET_CrashReportRootPath"] = folder;
        environment["DOTNET_CrashReportTimeoutSeconds"] = TimeoutSeconds;
    }

    /// <summary>Finds the reports in a folder that only a trusted process can change, and deletes those that .NET could not complete.</summary>
    /// <returns>The path of each report and the process that has crashed, the oldest first.</returns>
    /// <exception cref="IOException">The folder cannot be read, or a file cannot be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder cannot be read, or a file cannot be deleted.</exception>
    internal static IReadOnlyList<(string Path, int ProcessId)> Find(string folder = SystemFolder)
    {
        folder = Path.Combine(folder, SubFolder);
        if (!Directory.Exists(folder)) return [];
        foreach (string partial in Directory.EnumerateFiles(folder, $"*{Extension}.tmp")) File.Delete(partial);

        // report-<time>-<process>.crashreport.json
        var files = new List<(string Path, int ProcessId)>();
        foreach (string path in Directory.EnumerateFiles(folder, $"*{Extension}").OrderBy(File.GetLastWriteTimeUtc))
        {
            string name = Path.GetFileName(path)[..^Extension.Length];
            if (int.TryParse(name.AsSpan(name.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int processId) && processId > 0) files.Add((path, processId));
        }

        return files;
    }

    /// <summary>Opens the report that a process has left in its own folder. The process can have put there whatever it wants, so this follows no link and does not wait for anything.</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The file, whose type nobody has checked, or <see langword="null"/> if there is none.</returns>
    /// <exception cref="LinuxException">The folder or the file cannot be opened.</exception>
    /// <exception cref="IOException">The folder cannot be read.</exception>
    internal static OwnedFd? Open(OwnedFd folder)
    {
        const ResolveFlags OnlyBeneath = ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks;
        using FdLease root = folder.Borrow();
        var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec, resolve: OnlyBeneath);
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(root.Fd, System.Text.Encoding.UTF8.GetBytes(SubFolder), in how);
        if (opened.IsError && opened.Error == LinuxError.NoSuchFileOrDirectory) return null;
        using OwnedFd reports = opened.ThrowIfError("open the folder of a crash report");
        using FdLease lease = reports.Borrow();

        // Its name starts with the time.
        if (Directory.EnumerateFiles($"/proc/self/fd/{lease.RawFd}", $"*{Extension}").Select(Path.GetFileName).Max(StringComparer.Ordinal) is not { } name) return null;
        how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NoFollow | OpenFlags.NonBlocking, resolve: OnlyBeneath);
        return LinuxFs.OpenAt2(lease.Fd, System.Text.Encoding.UTF8.GetBytes(name), in how).ThrowIfError("open a crash report");
    }
}
