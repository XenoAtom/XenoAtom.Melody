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
/// The copy of the kernel log of this boot in <c>/melody</c>. It has what PID 1 says while Stage 2 does not store it: when Stage 2 never
/// starts, in the recovery console, or just before a reboot.
/// </summary>
/// <param name="directory">The directory of the copies. Only this process may write there: a link could make it write anywhere.</param>
/// <param name="readerGroupId">The group that may read the copies, or <see langword="null"/> for none.</param>
/// <param name="header">Describes the boot. The last number comes from the records.</param>
/// <param name="read">
/// Calls its second argument with each record: all that the kernel has if the first one is <see langword="true"/>, otherwise those after
/// the last one that it gave.
/// </param>
internal sealed class KernelLogCopy(string directory, uint? readerGroupId, KernelLogCopyHeader header, Action<bool, Action<ReadOnlySpan<byte>>> read)
{
    /// <summary>How many boots have a copy.</summary>
    internal const int MaxFiles = 4;

    /// <summary>A copy that is larger starts again with what the kernel still has. The log service reads files up to twice as large.</summary>
    internal const long MaxAppendBytes = 8 * 1024 * 1024;

    private const string PartialExtension = ".tmp";

    private readonly string _path = Path.Combine(directory, header.BootId + KernelLogCopyHeader.Extension);

    // The file has every record that was read.
    private bool _isCurrent;

    /// <summary>
    /// Brings the copy up to date durably. It adds the new records, so that the copy keeps those that the kernel overwrites, and
    /// writes nothing if there are none.
    /// </summary>
    /// <exception cref="IOException">The copy cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The copy cannot be written.</exception>
    /// <exception cref="LinuxException">The directory is not one that this process owns, or the kernel log cannot be read.</exception>
    internal void Update()
    {
        // An installation mounts another disk, which has no copy yet.
        bool canAppend = _isCurrent && new FileInfo(_path) is { Exists: true, Length: < MaxAppendBytes };
        // After a failure nobody knows which records the file has.
        _isCurrent = false;
        if (!canAppend || !TryAppend()) Create();
        _isCurrent = true;
    }

    private bool TryAppend()
    {
        FileStream? stream = null;
        try
        {
            long last = CopyRecords(fromStart: false, () =>
            {
                if (stream is not null) return stream;
                stream = new FileStream(_path, FileMode.Open, FileAccess.Write);
                stream.Position = stream.Length;
                return stream;
            });
            if (stream is not null) Complete(stream, last);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    // Replaces the file, or leaves it as it is when it fails.
    private void Create()
    {
        PrepareDirectory(directory, readerGroupId);
        string partial = _path + PartialExtension;
        File.Delete(partial);
        try
        {
            using (FileStream stream = CreateFile(partial, readerGroupId))
            {
                stream.Write(Encoding.UTF8.GetBytes((header with { LastSequence = 0 }).Format()));
                Complete(stream, CopyRecords(fromStart: true, () => stream));
            }

            File.Move(partial, _path, overwrite: true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        // The clock can be wrong, but this boot is always the latest one.
        foreach (string old in Directory.EnumerateFiles(directory, "*" + KernelLogCopyHeader.Extension)
                     .Where(file => file != _path)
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

    // Returns the number of the last record, or -1 without one.
    private long CopyRecords(bool fromStart, Func<Stream> open)
    {
        long last = -1;
        read(fromStart, record =>
        {
            if (!KernelRecord.TryReadSequence(record, out long sequence)) return;
            last = sequence;
            Stream stream = open();
            stream.Write(record);
            if (record[^1] != (byte)'\n') stream.WriteByte((byte)'\n');
        });
        return last;
    }

    // The first line has the same length whatever the number is.
    private void Complete(FileStream stream, long last)
    {
        if (last >= 0)
        {
            stream.Position = 0;
            stream.Write(Encoding.UTF8.GetBytes((header with { LastSequence = last }).Format()));
        }

        stream.Flush(flushToDisk: true);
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
