// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Receives the core dumps of all processes from the kernel, over the socket that <c>kernel.core_pattern</c> names, and keeps a
/// short report of each crash. PID 1 runs it: it survives the crash of Stage 2.
/// </summary>
/// <remarks>
/// One background thread receives crashes in turn. Socket reads share a deadline; queued connections and blocking
/// filesystem operations can take longer. The crashed process waits for the transfer unless interrupted by <c>SIGKILL</c>.
/// </remarks>
public sealed class CrashReporter : IDisposable
{
    /// <summary>Directory of the socket, and of the reports as long as <c>/melody</c> is not on a disk. Only root can enter it.</summary>
    public const string VolatileDirectory = "/run/melody-crash";

    /// <summary>Directory of the reports and the full dumps when <c>/melody</c> is on a disk.</summary>
    public const string PersistentDirectory = "/melody/crash";

    private const string SocketPath = VolatileDirectory + "/coredump.sock";

    // Crashes that wait for their turn. The kernel ends a process without a dump when the queue is full.
    private const int Backlog = 16;

    // Crashes of one component reported in one minute.
    private const int MaxReportsPerMinute = 5;

    private static readonly Logger Log = LogManager.GetLogger("crash");
    private readonly bool _fullDumps;
    private readonly Dictionary<string, Queue<long>> _recent = new(StringComparer.Ordinal);
    private OwnedFd? _listener;
    private volatile string? _generationId;
    private volatile bool _disposed;

    /// <summary>Initializes a new <see cref="CrashReporter"/>.</summary>
    /// <param name="fullDumps">Whether to keep full core dumps too, when <c>/melody</c> is on a disk.</param>
    public CrashReporter(bool fullDumps = false)
    {
        _fullDumps = fullDumps;
    }

    /// <summary>Gets or sets the generation that runs, for the reports.</summary>
    public string? GenerationId
    {
        get => _generationId;
        set => _generationId = value;
    }

    /// <summary>Gets or sets the time limit for the reports without a full dump.</summary>
    internal TimeSpan ReportTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets or sets the time limit for the reports with a full dump.</summary>
    internal TimeSpan DumpTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the largest full dump.</summary>
    internal long MaxDumpBytes { get; set; } = CrashReportStore.MaxDumpBytes;

    /// <summary>Gets the directory that replaces the one on the disk, for tests. It counts as a mounted disk.</summary>
    internal string? DirectoryOverride { get; init; }

    /// <summary>Gets the directory of the reports in memory. Tests replace it.</summary>
    internal string RunDirectory { get; init; } = VolatileDirectory;

    /// <summary>
    /// Listens on the socket and makes the kernel send it every core dump. The calling process gives no core dump itself from
    /// then on: it could not receive it, and would wait for itself instead of ending.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The host is not a supported Linux.</exception>
    /// <exception cref="InvalidOperationException">The reporter is already listening.</exception>
    /// <exception cref="ObjectDisposedException">The reporter has been disposed.</exception>
    /// <exception cref="LinuxException">The socket cannot be created.</exception>
    /// <exception cref="IOException">The kernel does not support the coredump socket protocol, or its settings cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The process is not root.</exception>
    public void Start()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) throw new PlatformNotSupportedException("Core dumps are received on Linux only.");
        LinuxProcess.SetDumpable(false).ThrowIfError("prctl(PR_SET_DUMPABLE)");
        CrashReportStore.CreatePrivateDirectory(VolatileDirectory);
        Listen(SocketPath);

        try
        {
            // A cut dump keeps the small mappings, such as the stacks, when they come first.
            if (_fullDumps) File.WriteAllText("/proc/sys/kernel/core_sort_vma", "1");
            File.WriteAllText("/proc/sys/kernel/core_pattern", "@@" + SocketPath);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Stops listening. The kernel then ends a crashed process without a dump.</summary>
    public void Dispose()
    {
        _disposed = true;
        if (_listener is not { } listener) return;
        // Wakes the thread, which closes the socket.
        if (listener.TryBorrow(out FdLease lease))
        {
            using (lease) _ = UnixSocket.Shutdown(lease.Fd, ShutdownHow.ReadWrite);
        }
    }

    /// <summary>Lists the reports and shows the newest one, for the recovery console.</summary>
    /// <exception cref="IOException">A report could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to a report was denied.</exception>
    /// <exception cref="LinuxException">The report could not be opened safely.</exception>
    public string Describe()
    {
        string[] directories = [DirectoryOverride ?? PersistentDirectory, RunDirectory];
        var text = new StringBuilder();
        var newest = new List<string>();
        foreach (string directory in directories)
        {
            IReadOnlyList<string> reports = new CrashReportStore(directory).ListReports();
            if (reports.Count > 0) newest.Add(reports[0]);
            foreach (string path in reports) text.Append(path).Append('\n');
        }

        // The numbers only order the reports of one directory.
        if (newest.MaxBy(File.GetLastWriteTimeUtc) is not { } last) return "No crash reports.";
        using var reader = new StreamReader(SecureDirectory.OpenReadPath(last));
        char[] buffer = new char[CrashReport.MaxLength];
        int length = reader.ReadBlock(buffer, 0, buffer.Length);
        return text.Append('\n').Append(buffer, 0, length).ToString().TrimEnd();
    }

    /// <summary>Creates the socket and the thread that serves it.</summary>
    internal void Listen(string socketPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listener is not null) throw new InvalidOperationException("The crash reporter is already listening.");
        OwnedFd listener = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec).ThrowIfError("create the coredump socket");
        try
        {
            using FdLease lease = listener.Borrow();
            UnixSocket.Bind(lease.Fd, Encoding.UTF8.GetBytes(socketPath)).ThrowIfError("bind the coredump socket");
            UnixSocket.Listen(lease.Fd, Backlog).ThrowIfError("listen on the coredump socket");
            _listener = listener;
            new Thread(() => Serve(listener)) { IsBackground = true, Name = "crash-reporter" }.Start();
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private void Serve(OwnedFd listener)
    {
        using (listener)
        {
            while (!_disposed)
            {
                try
                {
                    using FdLease lease = listener.Borrow();
                    LinuxResult<OwnedFd> accepted = UnixSocket.Accept4(lease.Fd, SocketType.CloExec | SocketType.NonBlocking);
                    if (accepted.IsError && (_disposed || accepted.Error == LinuxError.Interrupted)) continue;
                    Receive(accepted.ThrowIfError("accept a core dump"));
                }
                catch (Exception ex)
                {
                    // Nothing about a crash may end PID 1. The pause bounds the log when the failure stays.
                    Log.Error($"Failed to receive a crash: {ex.Message}");
                    Thread.Sleep(TimeSpan.FromSeconds(1));
                }
            }
        }
    }

    private CrashReport? ReadPeer(BorrowedFd socket)
    {
        UCred peer = UnixSocket.GetPeerCredentials(socket).ThrowIfError("identify a crashed process");
        using OwnedFd pidFd = UnixSocket.GetPeerPidFd(socket).ThrowIfError("open a crashed process");
        using FdLease pidLease = pidFd.Borrow();

        // Exit keeps the information available when the process was killed meanwhile.
        PidFdInfo info = PidFd.GetInfo(pidLease.Fd, PidFdInfoMask.CoreDump | PidFdInfoMask.Exit).ThrowIfError("read the state of a crashed process");
        const PidFdInfoMask required = PidFdInfoMask.CoreDump | PidFdInfoMask.CoreDumpSignal | PidFdInfoMask.CoreDumpCode;
        if ((info.Mask & required) != required || (info.CoreDumpState & PidFdCoreDumpState.Dumped) == 0)
        {
            Log.Warn($"Refused a connection to the coredump socket from pid {peer.Pid}, which did not crash.");
            return null;
        }

        var report = new CrashReport
        {
            Pid = peer.Pid,
            Uid = peer.Uid,
            Signal = (int)info.CoreDumpSignal,
            SignalCode = unchecked((int)info.CoreDumpCode),
            Time = DateTimeOffset.UtcNow,
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
        };

        // SO_PEERCRED and SO_PEERPIDFD refer to the same struct pid. The numeric pid can be reused after SIGKILL:
        // never read an already reaped peer, and only keep /proc data if the same pidfd still identifies it afterwards.
        if ((info.Mask & PidFdInfoMask.Pid) == 0 || info.Pid != peer.Pid) return report;
        report.GenerationId = GenerationId;
        ReadProcess(report, $"/proc/{peer.Pid.ToString(CultureInfo.InvariantCulture)}");
        ValidateProcess(report, pidLease.Fd);
        return report;
    }

    internal static void ValidateProcess(CrashReport report, BorrowedFd pidFd)
    {
        var current = PidFd.GetInfo(pidFd, PidFdInfoMask.Pid);
        if (current.IsSuccess && (current.Value.Mask & PidFdInfoMask.Pid) != 0 && current.Value.Pid == report.Pid) return;

        report.Component = CrashReport.UnknownComponent;
        report.GenerationId = report.Name = report.CommandLine = report.Threads = report.ResidentMemory = null;
    }

    /// <summary>Takes a core dump, closes the connection and writes the report. Tests provide the peer of a simulated kernel.</summary>
    internal void Receive(OwnedFd connection, CrashReport? report = null)
    {
        long start = Stopwatch.GetTimestamp();
        CrashReportStore store;
        bool onDisk;
        string? name = null;
        CrashDumpFile? dump = null;
        try
        {
            // Use one lease for both peer identification and the transfer. Disposing an OwnedFd alone does not close
            // a leased socket, so release both before flushing the files.
            using (connection)
            {
                using FdLease socket = connection.Borrow();
                report ??= ReadPeer(socket.Fd);
                if (report is null) return;

                bool accept = TryCount(report.Component, Environment.TickCount64);
                onDisk = accept && (DirectoryOverride is not null || IsDiskMount("/melody"));
                store = new CrashReportStore(onDisk ? DirectoryOverride ?? PersistentDirectory : RunDirectory);
                bool fullDump = onDisk && _fullDumps;
                using var stream = new CoreDumpStream(socket.Fd, start, fullDump ? DumpTimeout : ReportTimeout);
                try
                {
                    stream.Accept(accept ? CoreDumpMode.Kernel : CoreDumpMode.Reject);
                    if (!accept) return;

                    if (fullDump) stream.Copy = dump = TryOpenDump(store, report, out name);
                    report.Core = ElfCoreSummary.Read(stream);
                    if (dump is not null) CopyRest(stream, dump, report);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or LinuxException or TimeoutException)
                {
                    if (!accept) return; // Closing the socket also rejects the dump.
                    report.Incomplete = ex.Message;
                }
            }
        }
        finally
        {
            if (dump is not null && report is not null) report.Dump = CompleteDump(dump);
        }

        if (!TryWriteReport(store, name, report) && onDisk)
            TryWriteReport(new CrashReportStore(RunDirectory), null, report);
    }

    private CrashDumpFile? TryOpenDump(CrashReportStore store, CrashReport report, out string? name)
    {
        name = null;
        try
        {
            name = store.Prepare(report.Component, report.Pid);
            return store.CreateDump(name, MaxDumpBytes);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            // A failed full dump must not cost us the notes.
            report.Dump = $"not kept: {ex.Message}";
            return null;
        }
    }

    private bool TryWriteReport(CrashReportStore store, string? name, CrashReport report)
    {
        try
        {
            string path = store.Write(name ?? store.Prepare(report.Component, report.Pid), report.Format());
            Log.Error($"{report.Summarize()} Report: {path}");
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Log.Error($"{report.Summarize()} The report cannot be written: {ex.Message}");
            return false;
        }
    }

    private static void CopyRest(CoreDumpStream stream, CrashDumpFile dump, CrashReport report)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (dump.Error is null && !dump.IsFull && stream.Read(buffer) > 0)
            {
                // CoreDumpStream copies each read into the dump, including the headers and notes.
            }

            if (dump.IsFull) report.Incomplete = "the full dump reached its size limit";
            else if (dump.Error is null && report.Core is { } core && stream.Position < core.MinimumLength)
                report.Incomplete = "the full dump ended early";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or LinuxException;

    private static string CompleteDump(CrashDumpFile dump)
    {
        try
        {
            using (dump)
            {
                (string name, long bytes) = dump.Complete();
                return string.Create(CultureInfo.InvariantCulture, $"{name}, {bytes} bytes for {dump.BytesKept} bytes of core dump");
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return $"not kept: {ex.Message}";
        }
    }

    // A component that keeps crashing must not keep PID 1 busy or fill the log.
    internal bool TryCount(string component, long now)
    {
        const int Minute = 60_000;
        if (!_recent.TryGetValue(component, out Queue<long>? times))
        {
            // Do not reset the quotas of active components when the table fills.
            if (_recent.Count >= 256)
            {
                foreach (var pair in _recent)
                {
                    if (now - pair.Value.Last() >= Minute) _recent.Remove(pair.Key);
                }

                if (_recent.Count >= 256) return false;
            }

            _recent[component] = times = new Queue<long>(MaxReportsPerMinute);
        }

        while (times.TryPeek(out long oldest) && now - oldest >= Minute) times.Dequeue();
        if (times.Count == MaxReportsPerMinute) return false;
        times.Enqueue(now);
        if (times.Count == MaxReportsPerMinute)
            Log.Warn($"Component '{component}' keeps crashing: the report limit for one minute has been reached.");
        return true;
    }

    /// <summary>Reads what <c>/proc</c> tells about a process. What cannot be read stays unknown.</summary>
    internal static void ReadProcess(CrashReport report, string procDirectory)
    {
        try
        {
            report.Component = ParseComponent(ReadStart("cgroup")) ?? CrashReport.UnknownComponent;
            report.Name = ReadStart("comm").TrimEnd('\n');
            report.CommandLine = ReadStart("cmdline").TrimEnd('\0').Replace('\0', ' ');
            foreach (string line in ReadStart("status").Split('\n'))
            {
                if (line.StartsWith("Threads:", StringComparison.Ordinal)) report.Threads = line["Threads:".Length..].Trim();
                else if (line.StartsWith("VmRSS:", StringComparison.Ordinal)) report.ResidentMemory = line["VmRSS:".Length..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        string ReadStart(string file)
        {
            Span<byte> buffer = stackalloc byte[4096];
            using FileStream stream = File.OpenRead(Path.Combine(procDirectory, file));
            return Encoding.UTF8.GetString(buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)]);
        }
    }

    /// <summary>
    /// Gets the component from <c>/proc/&lt;pid&gt;/cgroup</c>. Only the supervisor can write the name of a cgroup, unlike the
    /// name, the command line and the environment of a process.
    /// </summary>
    internal static string? ParseComponent(string cgroup)
    {
        // "0::/melody/system/<service>", "0::/melody-last/<service>-<number>" or "0::/melody/<component>-<8 hexadecimal digits>", each with "[/<nested>]"
        const string Prefix = "0::/melody/", ServicePrefix = Prefix + "system/", LastPrefix = "0::/melody-last/";
        foreach (string line in cgroup.Split('\n'))
        {
            string component;
            if (line.StartsWith(ServicePrefix, StringComparison.Ordinal))
            {
                component = line[ServicePrefix.Length..].Split('/')[0];
            }
            else
            {
                bool isLast = line.StartsWith(LastPrefix, StringComparison.Ordinal);
                if (!isLast && !line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                string name = line[(isLast ? LastPrefix : Prefix).Length..].Split('/')[0];
                int suffix = name.LastIndexOf('-');
                int digits = name.Length - suffix - 1;
                if (suffix <= 0 || (isLast ? digits == 0 : digits != 8) || name.AsSpan(suffix + 1).ContainsAnyExcept("0123456789abcdefABCDEF")) return null;
                component = name[..suffix];
            }

            return ComponentManifest.IsValidLogicalName(component) ? component : null;
        }

        return null;
    }

    /// <summary>
    /// Tells whether a disk is mounted on <paramref name="path"/>. Without a mount, it is a directory of the read-only image.
    /// The filesystems in memory have no device, thus the major number 0.
    /// </summary>
    internal static bool IsDiskMount(string path) => IsMount(path, out bool isDisk) && isDisk;

    /// <summary>Tells whether a filesystem is mounted on <paramref name="path"/>, on a disk or in memory.</summary>
    internal static bool IsMount(string path, out bool isDisk)
    {
        bool isMount = LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.None, StatxMask.BasicStats, out StatxBuffer stat).IsSuccess &&
                       (stat.Attributes & StatxAttributes.MountRoot) != 0;
        isDisk = isMount && stat.DevMajor != 0;
        return isMount;
    }
}

/// <summary>
/// The connection of the kernel for one core dump: the request and acknowledge protocol of <c>include/uapi/linux/coredump.h</c>,
/// then the bytes of the core dump. All socket reads share one deadline.
/// </summary>
internal sealed class CoreDumpStream : Stream
{
    private const int MaxRequestBytes = 4096;

    private readonly BorrowedFd _connection;
    private readonly TimeSpan _timeout;
    private readonly long _start;
    private long _position;

    /// <summary>Initializes a stream over a non-blocking socket, which the caller keeps.</summary>
    internal CoreDumpStream(BorrowedFd connection, long start, TimeSpan timeout)
    {
        _connection = connection;
        _start = start;
        _timeout = timeout;
    }

    /// <summary>Gets or sets the optional copy of the core dump.</summary>
    internal CrashDumpFile? Copy { get; set; }

    /// <summary>Answers the request of the kernel with <paramref name="mode"/>.</summary>
    /// <exception cref="IOException">The process was killed, or the kernel does not support or accept the mode.</exception>
    /// <exception cref="TimeoutException">The time limit elapsed.</exception>
    internal void Accept(CoreDumpMode mode)
    {
        CoreDumpRequest request = default;
        ReceiveExactly(MemoryMarshal.AsBytes(new Span<CoreDumpRequest>(ref request)));
        int known = Marshal.SizeOf<CoreDumpRequest>();
        if (request.Size < known || request.Size > MaxRequestBytes || request.AckSize < Marshal.SizeOf<CoreDumpAck>() || (request.Mask & mode) != mode)
        {
            throw new IOException($"Unsupported coredump request (size={request.Size}, ack={request.AckSize}, mask={request.Mask}).");
        }

        // The fields of a later kernel.
        ReceiveExactly(new byte[(int)request.Size - known]);

        var ack = new CoreDumpAck { Size = (uint)Marshal.SizeOf<CoreDumpAck>(), Mask = mode };
        int sent = UnixSocket.SendMsg(_connection, MemoryMarshal.AsBytes(new ReadOnlySpan<CoreDumpAck>(in ack))).ThrowIfError("answer a coredump request");
        if (sent != Marshal.SizeOf<CoreDumpAck>()) throw new IOException("The answer to a coredump request was not sent whole.");

        CoreDumpMark mark = default;
        ReceiveExactly(MemoryMarshal.AsBytes(new Span<CoreDumpMark>(ref mark)));
        if (mark != CoreDumpMark.Accepted) throw new IOException($"The kernel refused the answer to a coredump request ({mark}).");
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        int count = Receive(buffer);
        _position += count;
        Copy?.Write(buffer[..count]);
        return count;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    private void ReceiveExactly(Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int count = Receive(buffer);
            if (count == 0) throw new EndOfStreamException("The process ended before its core dump.");
            buffer = buffer[count..];
        }
    }

    private int Receive(Span<byte> buffer)
    {
        while (true)
        {
            TimeSpan remaining = _timeout - Stopwatch.GetElapsedTime(_start);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("the core dump reached its time limit");

            LinuxResult<int> read = LinuxIO.Read(_connection, buffer);
            if (read.IsSuccess) return read.Value;
            if (read.Error == LinuxError.Interrupted) continue;
            if (read.Error != LinuxError.TryAgain) throw new LinuxException(read.Error, "read a core dump");

            var poll = new PollFd(_connection, PollEvents.In);
            LinuxResult<int> polled = Poll.Wait(new Span<PollFd>(ref poll), remaining);
            if (polled.IsError && polled.Error != LinuxError.Interrupted) throw new LinuxException(polled.Error, "wait for a core dump");
        }
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <summary>Gets the number of bytes of the core dump received so far.</summary>
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
