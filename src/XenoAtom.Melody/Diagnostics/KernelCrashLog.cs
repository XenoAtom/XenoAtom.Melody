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
            string? fault = null, panic = null;
            foreach (string line in Log.Split('\n'))
            {
                // <10>[    1.234567] message
                int end = line.IndexOf("] ", StringComparison.Ordinal);
                string message = end < 0 ? line : line[(end + 2)..];
                if (line.StartsWith(KernelLog.FatalPrefix, StringComparison.Ordinal)) return message;
                if (message.StartsWith(PanicMessage, StringComparison.Ordinal)) panic = message;
                // Other processes can have faults too: the last one is the closest to the panic.
                else if (message.Contains("]: segfault at ", StringComparison.Ordinal)) fault = message;
            }

            return (panic is not null && panic.Contains("Attempted to kill init", StringComparison.Ordinal) ? fault : null) ?? panic ?? "unknown cause";
        }
    }

    /// <summary>Formats the report. The end of the log, which matters most, is kept when it is too long.</summary>
    internal string Format()
    {
        string head = string.Create(CultureInfo.InvariantCulture,
            $"Melody crash report\n\ncomponent   {KernelCrashLog.Component}\nreason      {Reason}\ntime        {Time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}\ncause       {Clean(Cause)}\n\nkernel log\n");
        string log = Clean(Log);
        int kept = Math.Min(log.Length, CrashReport.MaxLength - head.Length);
        return string.Concat(head, log.AsSpan(log.Length - kept));
    }

    private static string Clean(string text) => string.Create(text.Length, text, static (span, value) =>
    {
        for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(value[i]) && value[i] != '\n' ? ' ' : value[i];
    });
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

        string path = $"/lib/modules/{kernelRelease}/{EfiModule}";
        string? file = new[] { path, path + ".gz", path + ".zst", path + ".xz" }.FirstOrDefault(File.Exists);
        if (file is null) return "the kernel has no efi-pstore module";

        // Alpine disables it by default.
        LinuxResult loaded = modules.LoadFile(file, "pstore_disable=0");
        return loaded.IsSuccess || loaded.Error == LinuxError.FileExists ? null : $"efi-pstore cannot be loaded: {loaded.Error}";
    }

    /// <summary>
    /// Reads the failures of the earlier boots, and copies them as crash reports in memory until <see cref="SaveAndClear()"/>.
    /// </summary>
    /// <exception cref="IOException">The storage cannot be read, or a report cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the storage or to the reports is denied.</exception>
    /// <exception cref="LinuxException">The directory of the reports cannot be checked.</exception>
    public void Read()
    {
        if (!Directory.Exists(_pstore)) return;
        Crashes = Parse(Directory.EnumerateFiles(_pstore, "dmesg-*")
            // The kernel cannot decompress these.
            .Where(static path => !path.EndsWith(".enc.z", StringComparison.Ordinal))
            .Select(static path => (File.GetLastWriteTimeUtc(path), File.ReadAllText(path))));
        foreach (KernelCrash crash in Crashes) _runReports.Add(Write(_runDirectory, crash));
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
        try
        {
            if (persistentDirectory is null) return;
            foreach (KernelCrash crash in Crashes) Write(persistentDirectory, crash);
            foreach (string path in _runReports) File.Delete(path);
        }
        finally
        {
            // Even when the disk refused the reports: failures of the past must not count as failures of the next boots.
            Crashes = [];
            _runReports.Clear();
            if (Directory.Exists(_pstore))
            {
                foreach (string path in Directory.EnumerateFiles(_pstore).ToArray()) File.Delete(path);
            }
        }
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
            string header = end < 0 ? text : text[..end];
            int space = header.IndexOf(" Part", StringComparison.Ordinal);
            if (space <= 0 || !int.TryParse(header.AsSpan(space + 5), NumberStyles.None, CultureInfo.InvariantCulture, out int part)) continue;
            parts.Add((time, header[..space], part, end < 0 ? string.Empty : text[(end + 1)..]));
        }

        var crashes = new List<(DateTime Time, string Crash, List<string> Parts)>();
        // Two boots can use the same names: part 1 starts another failure.
        foreach ((DateTime time, string crash, int part, string text) in parts.OrderBy(static p => p.Time).ThenBy(static p => p.Part))
        {
            int index = part == 1 ? -1 : crashes.FindLastIndex(c => c.Crash == crash);
            if (index < 0) crashes.Add((time, crash, [text]));
            else crashes[index].Parts.Add(text);
        }

        return crashes.ConvertAll(static c =>
        {
            c.Parts.Reverse();
            var log = new StringBuilder();
            foreach (string part in c.Parts) log.Append(part.TrimEnd('\n')).Append('\n');
            return new KernelCrash(c.Crash.Split('#')[0], new DateTimeOffset(c.Time, TimeSpan.Zero), log.ToString());
        });
    }
}
