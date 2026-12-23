// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.SystemHost;

/// <summary>A file that an earlier process of System has left when it crashed.</summary>
/// <param name="Path">The file.</param>
/// <param name="Kind">What it is.</param>
/// <param name="ProcessId">The process.</param>
internal sealed record SystemCrashFile(string Path, CrashFile Kind, int ProcessId);

/// <summary>What <see cref="ServiceCrashes"/> does with the kernel and the disk. The real one calls Linux, and the one of the tests does not.</summary>
internal abstract class CrashFiles
{
    /// <summary>Has the kernel send the dumps to the service that receives them. On the loop.</summary>
    /// <exception cref="IOException">The kernel has refused it.</exception>
    /// <exception cref="UnauthorizedAccessException">The kernel has refused it.</exception>
    internal abstract void UseSocket();

    /// <summary>Has the kernel write the dumps into files, so that no process waits for the service. On the loop.</summary>
    /// <exception cref="IOException">The kernel has refused it.</exception>
    /// <exception cref="UnauthorizedAccessException">The kernel has refused it.</exception>
    internal abstract void UseFiles();

    /// <summary>Lets all processes end that wait for the service. On the loop.</summary>
    /// <returns>How many there were.</returns>
    /// <exception cref="LinuxException">The kernel has refused it.</exception>
    internal abstract int ReleaseWaiting();

    /// <summary>Finds what the earlier processes of System have left, the oldest first. On any thread.</summary>
    /// <exception cref="IOException">The disk cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk cannot be read.</exception>
    internal abstract IReadOnlyList<SystemCrashFile> Find();

    /// <summary>Opens one of these files. On any thread.</summary>
    /// <exception cref="LinuxException">The file cannot be opened.</exception>
    internal abstract OwnedFd Open(SystemCrashFile file);

    /// <summary>Deletes one of these files. On any thread.</summary>
    /// <exception cref="IOException">The disk cannot be changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk cannot be changed.</exception>
    internal abstract void Delete(SystemCrashFile file);

    /// <summary>Opens the report of .NET in the folder of a process that has ended. On any thread.</summary>
    /// <returns>The file, or <see langword="null"/> when there is none.</returns>
    /// <exception cref="LinuxException">The file cannot be opened.</exception>
    /// <exception cref="IOException">The folder cannot be read.</exception>
    internal abstract OwnedFd? OpenReport(OwnedFd folder);
}

/// <summary>The kernel and the disk.</summary>
internal sealed class LinuxCrashFiles : CrashFiles
{
    internal override void UseSocket() => CoreDumpSocket.Use();

    internal override void UseFiles() => CoreDumpFiles.Use();

    internal override int ReleaseWaiting() => CoreDumpSocket.CloseWaiting();

    internal override IReadOnlyList<SystemCrashFile> Find() =>
    [
        .. CoreDumpFiles.Find().Select(static file => new SystemCrashFile(file.Path, CrashFile.CoreDump, file.ProcessId)),
        .. DotnetCrashFiles.Find().Select(static file => new SystemCrashFile(file.Path, CrashFile.RuntimeReport, file.ProcessId)),
    ];

    internal override OwnedFd Open(SystemCrashFile file) =>
        LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(file.Path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NoFollow)).ThrowIfError($"open '{file.Path}'");

    internal override void Delete(SystemCrashFile file) => File.Delete(file.Path);

    internal override OwnedFd? OpenReport(OwnedFd folder) => DotnetCrashFiles.Open(folder);
}
