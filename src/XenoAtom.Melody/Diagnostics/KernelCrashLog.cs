// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>A failure of the kernel during an earlier boot. The end of PID 1 is one too: the kernel panics.</summary>
/// <param name="Reason">The name the kernel gives: <c>Panic</c>, or <c>Oops</c> when it could go on.</param>
/// <param name="Time">The time of the failure.</param>
/// <param name="Log">The end of the kernel log.</param>
public sealed record KernelCrash(string Reason, DateTimeOffset Time, string Log)
{
    private const string PanicMessage = "Kernel panic - not syncing";

    /// <summary>Gets a value indicating whether the failure ended the boot.</summary>
    public bool IsPanic => Reason == "Panic";

    /// <summary>
    /// Gets the line of the log that best tells the cause: the first fatal error of PID 1, else the fault that ended it, else the
    /// message of the panic.
    /// </summary>
    public string Cause
    {
        get
        {
            const string InitPrefix = KernelLog.InitSource + ": ";
            ReadOnlySpan<char> fault = default, panic = default;
            ReadOnlySpan<char> log = Log;
            foreach (Range range in log.Split('\n'))
            {
                // Only facility 0 is the kernel. In particular PID 1 logs the causes of earlier panics as user messages.
                ReadOnlySpan<char> line = log[range];
                bool fatal = line.StartsWith(KernelLog.FatalPrefix, StringComparison.Ordinal);
                if (!fatal && line is not ['<', >= '0' and <= '7', '>', ..]) continue;
                ReadOnlySpan<char> message = line[(fatal ? KernelLog.FatalPrefix.Length : 3)..];
                // The timestamp is optional (printk.time=0).
                if (message.StartsWith('['))
                {
                    int end = message.IndexOf("] ", StringComparison.Ordinal);
                    if (end >= 0) message = message[(end + 2)..];
                }

                if (fatal)
                {
                    if (message.StartsWith(InitPrefix, StringComparison.Ordinal) && message.Length > InitPrefix.Length &&
                        !char.IsWhiteSpace(message[InitPrefix.Length])) return CleanCause(message);
                }
                else if (message.StartsWith(PanicMessage, StringComparison.Ordinal)) panic = message;
                else if (message.Contains("[1]: segfault at ", StringComparison.Ordinal)) fault = message;
            }

            if (!fault.IsEmpty && panic.Contains("Attempted to kill init", StringComparison.Ordinal)) return CleanCause(fault);
            return panic.IsEmpty ? "unknown cause" : CleanCause(panic);
        }
    }

    // Recovery also prints the cause directly, outside the log writers.
    private static string CleanCause(ReadOnlySpan<char> message) => SystemLog.CleanLines(message[..Math.Min(message.Length, 1024)].ToString());

    /// <summary>Formats the report. The end of the log, which matters most, is kept when it is too long.</summary>
    internal string Format()
    {
        string head = string.Create(CultureInfo.InvariantCulture,
            $"Melody crash report\n\ncomponent   {KernelCrashLog.Component}\nreason      {Reason}\ntime        {Time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}\ncause       {Cause}\n\nkernel log\n");
        int kept = Math.Min(Log.Length, CrashReport.MaxLength - head.Length);
        return head + SystemLog.CleanLines(Log[^kept..]);
    }
}

/// <summary>
/// The kernel failures of the earlier boots, which the kernel saved in the storage of the firmware (<c>pstore</c>).
/// </summary>
/// <remarks>
/// They stay there until a boot succeeds, so their number is the number of boots in a row that failed.
/// </remarks>
public sealed class KernelCrashLog
{
    /// <summary>Name of the component in the crash reports.</summary>
    internal const string Component = "kernel";

    private const string PstoreDirectory = "/sys/fs/pstore";
    private const string EfiModule = "kernel/drivers/firmware/efi/efi-pstore.ko";

    private readonly string _pstore;
    private readonly string _runDirectory;
    private readonly List<string> _runReports = [];
    private readonly List<string> _readRecords = [];

    /// <summary>Initializes a new <see cref="KernelCrashLog"/>.</summary>
    public KernelCrashLog() : this(PstoreDirectory, CrashReporter.VolatileDirectory)
    {
    }

    internal KernelCrashLog(string pstoreDirectory, string runDirectory)
    {
        _pstore = pstoreDirectory;
        _runDirectory = runDirectory;
    }

    /// <summary>Gets the failures, from the oldest to the newest.</summary>
    public IReadOnlyList<KernelCrash> Crashes { get; private set; } = [];

    /// <summary>
    /// Mounts <c>pstore</c> and loads the driver that keeps it in the EFI variables. From then on, the kernel saves its log when it
    /// panics.
    /// </summary>
    /// <param name="modules">Loads the driver.</param>
    /// <param name="kernelRelease">The release of the running kernel.</param>
    /// <returns>Why the log of a panic is not saved in the EFI variables, or <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public string? Enable(ModuleLoader modules, string kernelRelease)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(kernelRelease);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return "not running on Linux";

        MountStepResult mount = EarlySystemInit.MountVirtualFs(_pstore, "pstore", MountAttrFlags.NoDev | MountAttrFlags.NoSuid | MountAttrFlags.NoExec);
        if (!mount.Succeeded) return $"pstore cannot be mounted: {mount.Error}";
        if (!Directory.Exists("/sys/firmware/efi")) return "the machine did not boot with UEFI";

        // Alpine disables it by default.
        LinuxResult loaded = modules.LoadFromKernel(kernelRelease, EfiModule, "pstore_disable=0");
        return loaded.IsSuccess ? null : $"efi-pstore cannot be loaded: {loaded.Error}";
    }

    /// <summary>
    /// Reads the failures of the earlier boots, and copies them as crash reports in memory until <see cref="SaveAndClear()"/>.
    /// </summary>
    /// <exception cref="IOException">The storage cannot be read, or a report cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the storage or to the reports is denied.</exception>
    /// <exception cref="LinuxException">The directory of the reports cannot be checked.</exception>
    public void Read()
    {
        if (!ReadRecords(out IOException? failure)) return;
        foreach (KernelCrash crash in Crashes) _runReports.Add(Write(_runDirectory, crash));
        if (failure is not null) throw failure;
    }

    /// <summary>Reads the failures of the earlier boots, and copies nothing. The first call that finds records decides which ones <see cref="EraseRecords"/> erases.</summary>
    /// <param name="failure">Why some records could not be read, or <see langword="null"/>. <see cref="Crashes"/> has the others.</param>
    /// <returns><see langword="false"/> if the records were read before, or there is no storage.</returns>
    /// <exception cref="IOException">The storage cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the storage is denied.</exception>
    internal bool ReadRecords(out IOException? failure)
    {
        failure = null;
        if (_readRecords.Count != 0 || !Directory.Exists(_pstore)) return false;
        // Bound both the number and size of parts PID 1 takes from firmware, even for damaged records. The kernel writes parts of
        // about 2 KiB. A larger one is cut, because a record that is never read is never erased.
        const int MaxParts = 256, MaxPartLength = 16 * 1024;
        var files = new List<(DateTime Time, string Text)>();
        var paths = new List<string>();
        char[] buffer = new char[MaxPartLength];
        Exception? reason = null;
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(_pstore, "dmesg-*"))
        {
            if (++count > MaxParts)
            {
                reason = new IOException("Too many pstore records.");
                break;
            }

            try
            {
                // The kernel cannot decompress .enc.z records. Still reclaim their space on a successful boot.
                if (!path.EndsWith(".enc.z", StringComparison.Ordinal))
                {
                    using var reader = File.OpenText(path);
                    int length = reader.ReadBlock(buffer, 0, buffer.Length);
                    files.Add((File.GetLastWriteTimeUtc(path), new string(buffer, 0, length)));
                }
                paths.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason ??= ex;
            }
        }

        Crashes = Parse(files);
        _readRecords.AddRange(paths);
        if (reason is not null) failure = new IOException("Some pstore records could not be read.", reason);
        return true;
    }

    /// <summary>Erases the records that <see cref="ReadRecords"/> has read, and no others: not those that it could not read, and not those of failures during this boot. A failed deletion is retried by the next call.</summary>
    /// <returns>Why some records could not be erased, or <see langword="null"/>.</returns>
    internal IOException? EraseRecords()
    {
        Exception? reason = null;
        for (int i = _readRecords.Count - 1; i >= 0; i--)
        {
            try
            {
                File.Delete(_readRecords[i]);
                _readRecords.RemoveAt(i);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { reason ??= ex; }
        }

        return reason is null ? null : new IOException("Some pstore records could not be erased.", reason);
    }

    /// <summary>
    /// Moves the reports to the disk when <c>/melody</c> is on one, and makes room for the next failure. Call it once the boot has
    /// succeeded.
    /// </summary>
    /// <exception cref="IOException">A report cannot be written, or the storage cannot be cleared.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the storage or to the reports is denied.</exception>
    /// <exception cref="LinuxException">The directory of the reports cannot be checked.</exception>
    public void SaveAndClear() =>
        SaveAndClear(CrashReporter.IsDiskMount("/melody") ? CrashReporter.PersistentDirectory : null);

    internal void SaveAndClear(string? persistentDirectory)
    {
        // Stateless boots and full disks keep the reports in /run. Never erase the only copy.
        bool copied = _runReports.Count == Crashes.Count;
        IOException? eraseFailure = null;
        try
        {
            if (persistentDirectory is not null)
            {
                foreach (KernelCrash crash in Crashes) Write(persistentDirectory, crash);
                copied = true;
                foreach (string path in _runReports) File.Delete(path);
            }
        }
        finally
        {
            Crashes = [];
            _runReports.Clear();
            if (copied) eraseFailure = EraseRecords();
            _readRecords.Clear();
        }

        if (eraseFailure is not null) throw eraseFailure;
    }

    private static string Write(string directory, KernelCrash crash)
    {
        var store = new CrashReportStore(directory);
        return store.Write(store.Prepare(Component, 0), crash.Format());
    }

    /// <summary>
    /// Puts the parts of each failure together. A part starts with <c>Panic#1 Part2</c>, where 1 counts the failures of one boot,
    /// and part 1, which the kernel writes first, is the end of the log.
    /// </summary>
    internal static List<KernelCrash> Parse(IEnumerable<(DateTime Time, string Text)> files)
    {
        var parts = new List<(DateTime Time, string Crash, int Part, string Text)>();
        foreach ((DateTime time, string text) in files)
        {
            int end = text.IndexOf('\n');
            if (end <= 0 || end == text.Length - 1) continue;
            ReadOnlySpan<char> header = text.AsSpan(0, end);
            int hash = header.IndexOf('#');
            int space = header.IndexOf(" Part", StringComparison.Ordinal);
            if (hash < 0 || space <= hash || header[..hash] is not ("Panic" or "Oops") ||
                !uint.TryParse(header[(hash + 1)..space], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                !int.TryParse(header[(space + 5)..], NumberStyles.None, CultureInfo.InvariantCulture, out int part) || part < 1) continue;
            parts.Add((time, text[..space], part, text[(end + 1)..]));
        }

        var crashes = new List<(string Crash, List<(DateTime Time, string Text)> Parts)>();
        // Two boots reuse the same names. Even if part 1 is missing, never reach back past the panic=10 reboot delay.
        foreach ((DateTime time, string crash, int part, string text) in parts.OrderBy(static p => p.Time).ThenBy(static p => p.Part))
        {
            int index = part == 1 ? -1 : crashes.FindLastIndex(c => c.Crash == crash && time - c.Parts[^1].Time < TimeSpan.FromSeconds(10));
            if (index < 0) crashes.Add((crash, [(time, text)]));
            else crashes[index].Parts.Add((time, text));
        }

        return crashes.ConvertAll(static c =>
        {
            var log = new StringBuilder();
            for (int i = c.Parts.Count - 1; i >= 0; i--) log.Append(c.Parts[i].Text.TrimEnd('\n')).Append('\n');
            return new KernelCrash(c.Crash.Split('#')[0], new DateTimeOffset(c.Parts[0].Time, TimeSpan.Zero), log.ToString());
        });
    }
}
