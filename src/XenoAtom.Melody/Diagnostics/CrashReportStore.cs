// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// A directory of crash reports and full dumps, which only root can read. Each file name starts with a number that grows, so
/// that the order does not depend on the clock. One thread writes to it.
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
    private const int MaxComponentLength = 64;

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
        File.SetUnixFileMode(path, OwnerOnly);
    }

    /// <summary>Reserves the name of the next report, without extension, and removes what an interrupted write left.</summary>
    internal string Prepare(string component, int pid)
    {
        CreatePrivateDirectory(_directory);
        long last = 0;
        foreach (string path in Directory.EnumerateFiles(_directory))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(PartialExtension, StringComparison.Ordinal)) File.Delete(path);
            else if (TryParse(name, out long number, out _)) last = Math.Max(last, number);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{last + 1:D6}-{FileNamePart(component)}-{pid}");
    }

    /// <summary>Starts a full dump, after removing the oldest ones.</summary>
    /// <param name="name">The name from <see cref="Prepare"/>.</param>
    /// <param name="maxBytes">The largest size on the disk. A quarter of the free space also limits it.</param>
    internal CrashDumpFile CreateDump(string name, long maxBytes = MaxDumpBytes)
    {
        Remove(List(DumpExtension).Skip(MaxDumps - 1));
        long free = new DriveInfo(Path.GetFullPath(_directory)).AvailableFreeSpace;
        return new CrashDumpFile(Path.Combine(_directory, name + DumpExtension), PartialExtension, Math.Min(maxBytes, free / 4));
    }

    /// <summary>Writes a report durably, then removes the oldest ones over the limits.</summary>
    /// <returns>The path of the report.</returns>
    internal string Write(string name, CrashReport report)
    {
        string path = Path.Combine(_directory, name + ReportExtension);
        using (FileStream stream = CreateFile(path + PartialExtension))
        {
            stream.Write(Encoding.UTF8.GetBytes(report.Format()));
            stream.Flush(flushToDisk: true);
        }

        File.Move(path + PartialExtension, path);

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

    private static void Remove(IEnumerable<string> paths)
    {
        foreach (string path in paths) File.Delete(path);
    }

    // <number>-<component>-<pid>.<extension>
    private static bool TryParse(string fileName, out long number, out string component)
    {
        component = string.Empty;
        int first = fileName.IndexOf('-');
        int last = fileName.LastIndexOf('-');
        if (first < 0 || !long.TryParse(fileName.AsSpan(0, first), NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            number = 0;
            return false;
        }

        if (last > first) component = fileName[(first + 1)..last];
        return true;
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
    private readonly ZstandardStream _compressor;
    private bool _completed;

    internal CrashDumpFile(string path, string partialExtension, long maxBytes)
    {
        _path = path;
        _partialPath = path + partialExtension;
        _maxBytes = maxBytes;
        _file = CrashReportStore.CreateFile(_partialPath);
        _compressor = new ZstandardStream(_file, CompressionLevel.Fastest, leaveOpen: true);
    }

    /// <summary>Gets the stream that takes the core dump.</summary>
    internal Stream Input => _compressor;

    /// <summary>Gets a value indicating whether the file has no room left. The compressor can still hold the last blocks.</summary>
    internal bool IsFull => _file.Position >= _maxBytes;

    /// <summary>Ends the file, keeps it and returns its name and size.</summary>
    internal (string Name, long Bytes) Complete()
    {
        _compressor.Dispose();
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
        if (_completed) return;
        try
        {
            _compressor.Dispose();
        }
        catch (IOException)
        {
            // A full disk: the file is deleted anyway.
        }

        _file.Dispose();
        File.Delete(_partialPath);
    }
}
