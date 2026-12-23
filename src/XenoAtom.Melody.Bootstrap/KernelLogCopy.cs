// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// The copy of the kernel log of this boot in <c>/melody</c>. It has what PID 1 says while Stage 2 does not store it: when Stage 2 never
/// starts, in the console, or just before a reboot.
/// </summary>
/// <param name="directory">The directory of the copies. Only this process may write there: a link could make it write anywhere.</param>
/// <param name="readerGroupId">The group that may read the copies, or <see langword="null"/> for none.</param>
/// <param name="header">Describes the boot.</param>
/// <param name="read">
/// Calls its second argument with each record: all that the kernel has if the first one is <see langword="true"/>, otherwise those after
/// the last one that it gave.
/// </param>
internal sealed class KernelLogCopy(string directory, uint? readerGroupId, KernelLogCopyHeader header, Action<bool, Action<ReadOnlySpan<byte>>> read)
{
    /// <summary>How many boots have a copy.</summary>
    internal const int MaxFiles = 4;

    /// <summary>A copy that is larger starts again with what the kernel still has.</summary>
    internal const long MaxAppendBytes = 8 * 1024 * 1024;

    private const string PartialExtension = ".tmp";

    private readonly string _path = Path.Combine(directory, header.BootId + KernelLogCopyHeader.Extension);

    // What the file safely has: the number of its last record, and its length without what a failure left after it.
    private long _last = -1, _length;

    // The reader gave records that are not in the file.
    private bool _isBehind;

    /// <summary>
    /// Brings the copy up to date durably. It adds the new records, so that the copy keeps those that the kernel overwrites, and
    /// writes nothing if there are none.
    /// </summary>
    /// <exception cref="IOException">The copy cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The copy cannot be written.</exception>
    /// <exception cref="LinuxException">The directory is not one that this process owns, or the kernel log cannot be read.</exception>
    internal void Update()
    {
        if (_length is 0 or >= MaxAppendBytes || !File.Exists(_path)) Create();
        else Append();
    }

    /// <summary>Another file system is mounted now. It has no copy, or an earlier one of this boot, which the next update replaces with all that the kernel still has.</summary>
    internal void StartAgain() => _length = 0;

    private void Append()
    {
        bool fromStart = _isBehind;
        _isBehind = true;
        FileStream? stream = null;
        try
        {
            long last = CopyRecords(fromStart, _last, () =>
            {
                if (stream is not null) return stream;
                stream = new FileStream(_path, FileMode.Open, FileAccess.Write);
                stream.SetLength(_length);
                stream.Position = _length;
                return stream;
            });
            if (stream is not null) Complete(stream, last);
        }
        finally
        {
            stream?.Dispose();
        }

        _isBehind = false;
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
                stream.Write(Encoding.UTF8.GetBytes(header.Format()));
                Complete(stream, CopyRecords(fromStart: true, after: -1, () => stream));
            }

            File.Move(partial, _path, overwrite: true);
            _isBehind = false;
        }
        catch
        {
            _length = 0;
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
    private long CopyRecords(bool fromStart, long after, Func<Stream> open)
    {
        long last = -1;
        read(fromStart, record =>
        {
            if (!KernelRecord.TryReadSequence(record, out long sequence) || sequence <= after) return;
            last = sequence;
            Stream stream = open();
            stream.Write(record);
            if (record[^1] != (byte)'\n') stream.WriteByte((byte)'\n');
        });
        return last;
    }

    private void Complete(FileStream stream, long last)
    {
        stream.Flush(flushToDisk: true);
        (_last, _length) = (last, stream.Position);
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
