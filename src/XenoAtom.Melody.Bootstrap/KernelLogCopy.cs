// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Copies the kernel log to <c>/melody</c>. It has what PID 1 says while Stage 2 does not store it: when Stage 2 never starts, in the
/// recovery console, or just before a reboot.
/// </summary>
internal static class KernelLogCopy
{
    /// <summary>How many boots have a copy.</summary>
    internal const int MaxFiles = 4;

    private const string PartialExtension = ".tmp";

    /// <summary>Writes the copy of a boot durably. It replaces the one before, or leaves it as it is when it fails.</summary>
    /// <param name="directory">The directory of the copies. Only this process may write there: a link could make it write anywhere.</param>
    /// <param name="readerGroupId">The group that may read the copies, or <see langword="null"/> for none.</param>
    /// <param name="header">Describes the boot. The last number comes from the records.</param>
    /// <param name="read">Calls its argument with each record.</param>
    /// <exception cref="IOException">The copy cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The copy cannot be written.</exception>
    /// <exception cref="LinuxException">The directory is not one that this process owns, or the kernel log cannot be read.</exception>
    internal static void Write(string directory, uint? readerGroupId, KernelLogCopyHeader header, Action<Action<ReadOnlySpan<byte>>> read)
    {
        PrepareDirectory(directory, readerGroupId);
        string path = Path.Combine(directory, header.BootId + KernelLogCopyHeader.Extension);
        string partial = path + PartialExtension;
        File.Delete(partial);
        try
        {
            using (FileStream stream = CreateFile(partial, readerGroupId))
            {
                stream.Write(Encoding.UTF8.GetBytes((header with { LastSequence = 0 }).Format()));
                long last = -1;
                read(record =>
                {
                    if (!KernelRecord.TryReadSequence(record, out long sequence)) return;
                    last = sequence;
                    stream.Write(record);
                    if (record[^1] != (byte)'\n') stream.WriteByte((byte)'\n');
                });
                if (last >= 0)
                {
                    stream.Position = 0;
                    stream.Write(Encoding.UTF8.GetBytes((header with { LastSequence = last }).Format()));
                }

                stream.Flush(flushToDisk: true);
            }

            File.Move(partial, path, overwrite: true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        // The clock can be wrong, but this boot is always the latest one.
        foreach (string old in Directory.EnumerateFiles(directory, "*" + KernelLogCopyHeader.Extension)
                     .Where(file => file != path)
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Skip(MaxFiles - 1)
                     .Concat(Directory.EnumerateFiles(directory, "*" + PartialExtension))
                     .ToArray())
        {
            File.Delete(old);
        }

        // The new name must be on the disk too: the power can be cut at any time.
        if (!OperatingSystem.IsLinux()) return;
        using var entries = new SecureDirectory(directory);
        entries.Flush();
    }

    private static void PrepareDirectory(string path, uint? readerGroupId)
    {
        if (!OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        Directory.CreateDirectory(path, mode);
        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.NoFollow | OpenFlags.CloExec);
        using OwnedFd directory = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how).ThrowIfError($"open {path}");
        using FdLease lease = directory.Borrow();
        if (readerGroupId is uint group) LinuxFs.Fchown(lease.Fd, LinuxProcess.GetEuid(), group).ThrowIfError($"give {path} to its readers");
        LinuxFs.Fchmod(lease.Fd, (uint)mode).ThrowIfError($"restrict {path}");
    }

    private static FileStream CreateFile(string path, uint? readerGroupId)
    {
        // CreateNew does not follow a link.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        var stream = new FileStream(path, options);
        try
        {
            if (readerGroupId is uint group && OperatingSystem.IsLinux())
            {
                LinuxFs.Fchown(BorrowedFd.FromRaw((int)stream.SafeFileHandle.DangerousGetHandle()), LinuxProcess.GetEuid(), group)
                    .ThrowIfError("give the copy of the kernel log to its readers");
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
