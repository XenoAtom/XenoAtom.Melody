// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// A directory of crash reports, which only its owner can read. Each file name starts with a number that grows, so
/// that the order does not depend on the clock. There is one writer.
/// </summary>
internal sealed class CrashReportStore
{
    /// <summary>Reports kept for each component, so that one that keeps crashing does not remove those of the others.</summary>
    internal const int MaxReportsPerComponent = 5;

    /// <summary>Reports kept in total.</summary>
    internal const int MaxReports = 50;

    private const string ReportExtension = ".txt", PartialExtension = ".partial";
    private const int MaxComponentLength = 128;

    private readonly string _directory;

    /// <summary>Initializes a store. The directory is created with the first file.</summary>
    internal CrashReportStore(string directory) => _directory = directory;

    /// <summary>Reserves the name of the next report, without extension, and removes what an interrupted write left.</summary>
    internal string Prepare(string component, int pid)
    {
        PrivateDirectory.CreateOrRestrict(_directory);
        long last = 0;
        foreach (string path in Directory.EnumerateFiles(_directory))
        {
            string name = Path.GetFileName(path);
            bool partial = name.EndsWith(PartialExtension, StringComparison.Ordinal);
            if (partial) name = name[..^PartialExtension.Length];
            if (!TryParse(name, out long number, out _)) continue;
            if (partial) File.Delete(path);
            else last = Math.Max(last, number);
        }

        if (last == long.MaxValue) throw new IOException("Crash report numbers exhausted.");
        return string.Create(CultureInfo.InvariantCulture, $"{last + 1:D6}-{FileNamePart(component)}-{pid}");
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
        foreach (string existing in ListReports())
        {
            _ = TryParse(Path.GetFileName(existing), out _, out string component);
            int count = kept[component] = kept.GetValueOrDefault(component) + 1;
            if (count <= MaxReportsPerComponent && ++total <= MaxReports) continue;
            File.Delete(existing);
        }

        return path;
    }

    /// <summary>Gets the paths of the reports, the newest first.</summary>
    internal IReadOnlyList<string> ListReports()
    {
        if (!Directory.Exists(_directory)) return [];
        return Directory.EnumerateFiles(_directory)
            .Select(static path => (Path: path, IsValid: TryParse(System.IO.Path.GetFileName(path), out long number, out _), Number: number))
            .Where(static file => file.IsValid)
            .OrderByDescending(static file => file.Number)
            .Select(static file => file.Path)
            .ToList();
    }

    /// <summary>Tells whether an exception is a failure of the files, such as a full disk.</summary>
    internal static bool IsStorageError(Exception exception) => exception is IOException or UnauthorizedAccessException or LinuxException;

    /// <summary>Creates a file that only its owner can read.</summary>
    internal static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    // <number>-<component>-<pid>.txt
    private static bool TryParse(string fileName, out long number, out string component)
    {
        component = string.Empty;
        number = 0;
        ReadOnlySpan<char> name = fileName;
        if (!name.EndsWith(ReportExtension, StringComparison.Ordinal)) return false;
        name = name[..^ReportExtension.Length];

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
