// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// A directory of crash reports and full dumps, which only root can read. Each file name starts with a number that grows, so
/// that the order does not depend on the clock. The kernel log and the process dump receiver each have one writer.
/// </summary>
internal sealed class CrashReportStore
{
    /// <summary>Reports kept for each component, so that one that keeps crashing does not remove those of the others.</summary>
    internal const int MaxReportsPerComponent = 5;

    /// <summary>Reports kept in total.</summary>
    internal const int MaxReports = 50;

    /// <summary>Full dumps kept in total.</summary>
    internal const int MaxDumps = 2;

    /// <summary>Largest full dump on the disk.</summary>
    internal const long MaxDumpBytes = 256L * 1024 * 1024;

    private const string ReportExtension = ".txt", DumpExtension = ".core.zst", PartialExtension = ".partial";
    private const int MaxComponentLength = 128;

    private readonly string _directory;

    /// <summary>Initializes a store. The directory is created with the first file.</summary>
    internal CrashReportStore(string directory) => _directory = directory;

    /// <summary>Creates a directory that only its owner can enter, or restricts an existing one.</summary>
    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, OwnerOnly);
        // Both parents (/run and /melody) belong to PID 1. Do not chmod a link target or trust another owner's directory.
        if (OperatingSystem.IsLinux() &&
            (LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow,
                StatxMask.Type | StatxMask.Uid, out StatxBuffer stat).IsError || !stat.IsDirectory || stat.Uid != LinuxProcess.GetEuid()))
        {
            throw new UnauthorizedAccessException($"Expected a private crash directory at '{path}'.");
        }

        File.SetUnixFileMode(path, OwnerOnly);
    }

    /// <summary>Reserves the name of the next report, without extension, and removes what an interrupted write left.</summary>
    internal string Prepare(string component, int pid)
    {
        CreatePrivateDirectory(_directory);
        bool kernel = component == KernelCrashLog.Component && pid == 0;
        long last = 0;
        foreach (string path in Directory.EnumerateFiles(_directory))
        {
            string name = Path.GetFileName(path);
            bool partial = name.EndsWith(PartialExtension, StringComparison.Ordinal);
            if (partial) name = name[..^PartialExtension.Length];
            if (!TryParse(name, out long number, out _)) continue;
            // The other writer may still be streaming a dump or publishing a report. Reserve its number, not its file.
            if (partial && kernel == name.EndsWith($"-{KernelCrashLog.Component}-0{ReportExtension}", StringComparison.Ordinal))
                File.Delete(path);
            else
                last = Math.Max(last, number);
        }

        if (last == long.MaxValue) throw new IOException("Crash report numbers exhausted.");
        return string.Create(CultureInfo.InvariantCulture, $"{last + 1:D6}-{FileNamePart(component)}-{pid}");
    }

    /// <summary>Starts a full dump, after removing the oldest ones.</summary>
    /// <param name="name">The name from <see cref="Prepare"/>.</param>
    /// <param name="maxBytes">The largest size on the disk. A quarter of the free space also limits it.</param>
    internal CrashDumpFile CreateDump(string name, long maxBytes = MaxDumpBytes)
    {
        foreach (string path in List(DumpExtension).Skip(MaxDumps - 1)) File.Delete(path);
        long free = new DriveInfo(Path.GetFullPath(_directory)).AvailableFreeSpace;
        return new CrashDumpFile(Path.Combine(_directory, name + DumpExtension), PartialExtension, Math.Min(maxBytes, free / 4));
    }

    /// <summary>Writes a report durably, then removes the oldest ones over the limits.</summary>
    /// <param name="name">The name from <see cref="Prepare"/>.</param>
    /// <param name="report">The text.</param>
    /// <param name="replace">Whether the report exists and gets a new text. After a power cut, it has the old or the new one.</param>
    /// <returns>The path of the report.</returns>
    internal string Write(string name, string report, bool replace = false)
    {
        string path = Path.Combine(_directory, name + ReportExtension);
        string partial = path + PartialExtension;
        FileStream stream = CreateFile(partial);
        try
        {
            using (stream)
            {
                stream.Write(Encoding.UTF8.GetBytes(report));
                stream.Flush(flushToDisk: true);
            }

            File.Move(partial, path, replace);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        // The caller may now erase its own copy, so the new name must be on the disk too.
        using (var directory = new SecureDirectory(_directory)) directory.Flush();

        var kept = new Dictionary<string, int>(StringComparer.Ordinal);
        int total = 0;
        foreach (string existing in List(ReportExtension))
        {
            _ = TryParse(Path.GetFileName(existing), out _, out string component);
            int count = kept[component] = kept.GetValueOrDefault(component) + 1;
            if (count <= MaxReportsPerComponent && ++total <= MaxReports) continue;
            File.Delete(existing);
            File.Delete(existing[..^ReportExtension.Length] + DumpExtension);
        }

        // Flushing the files alone does not persist the new directory entries for the dump and its report.
        if (OperatingSystem.IsLinux())
        {
            using var directory = new SecureDirectory(_directory);
            directory.Flush();
        }

        return path;
    }

    /// <summary>Gets the paths of the reports, the newest first.</summary>
    internal IReadOnlyList<string> ListReports() => List(ReportExtension);

    /// <summary>Creates a file that only its owner can read.</summary>
    internal static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private List<string> List(string extension)
    {
        if (!Directory.Exists(_directory)) return [];
        return Directory.EnumerateFiles(_directory)
            .Select(static path => (Path: path, IsValid: TryParse(System.IO.Path.GetFileName(path), out long number, out _), Number: number))
            .Where(file => file.IsValid && file.Path.EndsWith(extension, StringComparison.Ordinal))
            .OrderByDescending(static file => file.Number)
            .Select(static file => file.Path)
            .ToList();
    }

    // <number>-<component>-<pid>.<extension>
    private static bool TryParse(string fileName, out long number, out string component)
    {
        component = string.Empty;
        number = 0;
        ReadOnlySpan<char> name = fileName;
        if (name.EndsWith(ReportExtension, StringComparison.Ordinal)) name = name[..^ReportExtension.Length];
        else if (name.EndsWith(DumpExtension, StringComparison.Ordinal)) name = name[..^DumpExtension.Length];
        else return false;

        int first = name.IndexOf('-');
        int last = name.LastIndexOf('-');
        if (first < 6 || last <= first + 1 || last - first - 1 > MaxComponentLength ||
            !long.TryParse(name[..first], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number == 0 ||
            !int.TryParse(name[(last + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;

        component = name[(first + 1)..last].ToString();
        return component.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    private static string FileNamePart(string component) =>
        string.Create(Math.Min(component.Length, MaxComponentLength), component, static (span, value) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = char.IsAsciiLetterOrDigit(value[i]) || value[i] is '.' or '_' or '-' ? value[i] : '_';
        });
}

/// <summary>
/// A full core dump that is being written, compressed with Zstandard. It has its final name once it is complete or cut.
/// </summary>
internal sealed class CrashDumpFile : IDisposable
{
    private readonly string _path;
    private readonly string _partialPath;
    private readonly long _maxBytes;
    private readonly FileStream _file;
    private ZstandardEncoder? _encoder;
    private bool _completed;

    internal CrashDumpFile(string path, string partialExtension, long maxBytes)
    {
        _path = path;
        _partialPath = path + partialExtension;
        _maxBytes = maxBytes;
        _file = CrashReportStore.CreateFile(_partialPath);
    }

    /// <summary>Gets the uncompressed length of the saved prefix.</summary>
    internal long BytesKept { get; private set; }

    /// <summary>Gets a value indicating whether a frame did not fit.</summary>
    internal bool IsFull { get; private set; }

    /// <summary>Gets the write error, if any. A failed write must not interrupt reading the ELF notes.</summary>
    internal string? Error { get; private set; }

    internal void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || IsFull || Error is not null) return;
        _encoder ??= new ZstandardEncoder(quality: 1);

        // Concatenated Zstandard frames: only write a whole frame that fits. Even a cut file decompresses to a valid prefix.
        int capacity = (int)Math.Min(ZstandardEncoder.GetMaxCompressedLength(data.Length), _maxBytes - _file.Position);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            if (_encoder.Compress(data, buffer.AsSpan(0, capacity), out _, out int written, isFinalBlock: true) != OperationStatus.Done)
            {
                IsFull = true;
                return;
            }

            _file.Write(buffer.AsSpan(0, written));
            BytesKept += data.Length;
            _encoder.Reset();
        }
        catch (IOException ex)
        {
            Error = ex.Message;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Ends the file, keeps it and returns its name and size.</summary>
    internal (string Name, long Bytes) Complete()
    {
        if (Error is not null || BytesKept == 0) throw new IOException(Error ?? "No core dump data was saved.");
        long bytes = _file.Position;
        _file.Flush(flushToDisk: true);
        _file.Dispose();
        File.Move(_partialPath, _path);
        _completed = true;
        return (Path.GetFileName(_path), bytes);
    }

    /// <summary>Deletes the file unless <see cref="Complete"/> succeeded.</summary>
    public void Dispose()
    {
        _encoder?.Dispose();
        if (_completed) return;
        try
        {
            _file.Dispose();
        }
        finally
        {
            File.Delete(_partialPath);
        }
    }
}
