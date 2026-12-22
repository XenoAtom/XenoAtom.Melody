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
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Receives the core dumps of all processes from the kernel, over the socket that <c>kernel.core_pattern</c> names, and keeps a
/// short report of each crash. PID 1 runs it: it survives the crash of Stage 2.
/// </summary>
/// <remarks>
/// A thread of its own takes one crash after the other, each within a time limit, so neither a slow disk nor a process that
/// crashes all the time delays the caller. The crashed process waits meanwhile, and <c>SIGKILL</c> still ends it at once.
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

    private readonly BoundedRingLogger _logger;
    private readonly bool _fullDumps;
    private readonly Dictionary<string, (long Start, int Count)> _recent = new(StringComparer.Ordinal);
    private OwnedFd? _listener;
    private volatile string? _generationId;
    private volatile bool _disposed;

    /// <summary>Initializes a new <see cref="CrashReporter"/>.</summary>
    /// <param name="logger">The logger that gets one line for each crash.</param>
    /// <param name="fullDumps">Whether to keep full core dumps too, when <c>/melody</c> is on a disk.</param>
    public CrashReporter(BoundedRingLogger logger, bool fullDumps = false)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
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

    /// <summary>Gets or sets the directory of the reports instead of the usual ones, for tests.</summary>
    internal string? DirectoryOverride { get; set; }

    /// <summary>
    /// Listens on the socket and makes the kernel send it every core dump. The calling process gives no core dump itself from
    /// then on: it could not receive it, and would wait for itself instead of ending.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The host is not a supported Linux.</exception>
    /// <exception cref="LinuxException">The socket cannot be created.</exception>
    /// <exception cref="IOException">The kernel does not support the coredump socket protocol, or its settings cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The process is not root.</exception>
    public void Start()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) throw new PlatformNotSupportedException("Core dumps are received on Linux only.");
        LinuxProcess.SetDumpable(false).ThrowIfError("prctl(PR_SET_DUMPABLE)");
        CrashReportStore.CreatePrivateDirectory(VolatileDirectory);
        Listen(SocketPath);

        // A cut dump keeps the small mappings, such as the stacks, when they come first.
        if (_fullDumps) File.WriteAllText("/proc/sys/kernel/core_sort_vma", "1");
        try
        {
            File.WriteAllText("/proc/sys/kernel/core_pattern", "@@" + SocketPath);
        }
        catch (IOException ex)
        {
            throw new IOException($"The kernel refuses the coredump socket (it requires Linux 6.17 or later): {ex.Message}", ex);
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
    public string Describe()
    {
        string[] directories = DirectoryOverride is { } single ? [single] : [PersistentDirectory, VolatileDirectory];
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
        return text.Append('\n').Append(File.ReadAllText(last)).ToString().TrimEnd();
    }

    /// <summary>Creates the socket and the thread that serves it.</summary>
    internal void Listen(string socketPath)
    {
        File.Delete(socketPath);
        OwnedFd listener = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec).ThrowIfError("create the coredump socket");
        try
        {
            using FdLease lease = listener.Borrow();
            UnixSocket.Bind(lease.Fd, Encoding.UTF8.GetBytes(socketPath)).ThrowIfError("bind the coredump socket");
            UnixSocket.Listen(lease.Fd, Backlog).ThrowIfError("listen on the coredump socket");
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        new Thread(() => Serve(listener)) { IsBackground = true, Name = "crash-reporter" }.Start();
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
                    using OwnedFd connection = accepted.ThrowIfError("accept a core dump");
                    Receive(connection);
                }
                catch (Exception ex)
                {
                    // Nothing about a crash may end PID 1. The pause bounds the log when the failure stays.
                    _logger.Error("crash", $"Failed to receive a crash: {ex.Message}");
                    Thread.Sleep(TimeSpan.FromSeconds(1));
                }
            }
        }
    }

    private void Receive(OwnedFd connection)
    {
        using FdLease lease = connection.Borrow();
        UCred peer = UnixSocket.GetPeerCredentials(lease.Fd).ThrowIfError("identify a crashed process");
        using OwnedFd pidFd = UnixSocket.GetPeerPidFd(lease.Fd).ThrowIfError("open a crashed process");
        using FdLease pidLease = pidFd.Borrow();

        // Exit keeps the information available when the process was killed meanwhile.
        PidFdInfo info = PidFd.GetInfo(pidLease.Fd, PidFdInfoMask.CoreDump | PidFdInfoMask.Exit).ThrowIfError("read the state of a crashed process");
        if ((info.CoreDumpState & PidFdCoreDumpState.Dumped) == 0)
        {
            _logger.Warn("crash", $"Refused a connection to the coredump socket from pid {peer.Pid}, which did not crash.");
            return;
        }

        var report = new CrashReport
        {
            Pid = peer.Pid,
            Uid = peer.Uid,
            Signal = (int)info.CoreDumpSignal,
            SignalCode = info.CoreDumpCode,
            Time = DateTimeOffset.UtcNow,
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
            GenerationId = GenerationId,
        };

        // The process waits for the acknowledgment, so /proc/<pid> is its own as long as it still exists afterwards.
        ReadProcess(report, $"/proc/{peer.Pid.ToString(CultureInfo.InvariantCulture)}");
        if (PidFd.GetInfo(pidLease.Fd, PidFdInfoMask.Pid).IsError)
        {
            report.Component = CrashReport.UnknownComponent;
            report.Name = report.CommandLine = report.Threads = report.ResidentMemory = null;
        }

        Receive(connection, report);
    }

    /// <summary>Takes the core dump of a crashed process from the kernel, closes the connection and writes the report.</summary>
    internal void Receive(OwnedFd connection, CrashReport report)
    {
        string directory = DirectoryOverride ?? (IsDiskMount("/melody") ? PersistentDirectory : VolatileDirectory);
        bool fullDump = _fullDumps && directory != VolatileDirectory;
        using var stream = new CoreDumpStream(connection, fullDump ? DumpTimeout : ReportTimeout);
        if (!TryCount(report.Component))
        {
            try
            {
                stream.Accept(CoreDumpMode.Reject);
            }
            catch (Exception ex) when (ex is IOException or LinuxException or TimeoutException)
            {
                // Closing the connection rejects the dump too.
            }

            connection.Dispose();
            return;
        }

        var store = new CrashReportStore(directory);
        string? name = null;
        CrashDumpFile? dump = null;
        try
        {
            try
            {
                name = store.Prepare(report.Component, report.Pid);
                if (fullDump) stream.Copy = (dump = store.CreateDump(name, MaxDumpBytes)).Input;
                stream.Accept(CoreDumpMode.Kernel);
                report.Core = ElfCoreSummary.Read(stream);
                if (dump is not null) CopyRest(stream, dump, report);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or LinuxException or TimeoutException or UnauthorizedAccessException)
            {
                // The process was killed, the kernel gave up or the disk is full. What is known stays worth a report.
                report.Incomplete = ex.Message;
            }
            finally
            {
                // The process ends now, whatever the disk does next.
                connection.Dispose();
            }

            if (dump is not null && stream.Position > 0) report.Dump = CompleteDump(dump, stream.Position);
            string path = store.Write(name ?? store.Prepare(report.Component, report.Pid), report);
            _logger.Error("crash", $"{report.Summarize()} Report: {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Error("crash", $"{report.Summarize()} The report cannot be written: {ex.Message}");
        }
        finally
        {
            dump?.Dispose();
        }
    }

    private static void CopyRest(CoreDumpStream stream, CrashDumpFile dump, CrashReport report)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (stream.Read(buffer) > 0)
            {
                if (!dump.IsFull) continue;
                report.Incomplete = "the full dump reached its size limit";
                return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string CompleteDump(CrashDumpFile dump, long received)
    {
        try
        {
            (string name, long bytes) = dump.Complete();
            return string.Create(CultureInfo.InvariantCulture, $"{name}, {bytes} bytes for {received} bytes of core dump");
        }
        catch (IOException ex)
        {
            return $"not kept: {ex.Message}";
        }
    }

    // A component that keeps crashing must not keep PID 1 busy or fill the log.
    private bool TryCount(string component)
    {
        (long start, int count) = _recent.GetValueOrDefault(component);
        if (count == 0 || Stopwatch.GetElapsedTime(start) > TimeSpan.FromMinutes(1))
        {
            if (_recent.Count >= 256) _recent.Clear();
            (start, count) = (Stopwatch.GetTimestamp(), 0);
        }

        _recent[component] = (start, ++count);
        if (count == MaxReportsPerMinute + 1)
        {
            _logger.Warn("crash", $"Component '{component}' keeps crashing: no more reports of it for a minute.");
        }

        return count <= MaxReportsPerMinute;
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
        // "0::/melody/<component>-<8 hexadecimal digits>[/<nested>]"
        const string Prefix = "0::/melody/";
        foreach (string line in cgroup.Split('\n'))
        {
            if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            string name = line[Prefix.Length..].Split('/')[0];
            int suffix = name.LastIndexOf('-');
            return suffix > 0 && name.Length - suffix == 9 ? name[..suffix] : name;
        }

        return null;
    }

    /// <summary>
    /// Tells whether a disk is mounted on <paramref name="path"/>. Without a mount, it is a directory of the read-only image.
    /// The filesystems in memory have no device, thus the major number 0.
    /// </summary>
    internal static bool IsDiskMount(string path) =>
        LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.None, StatxMask.BasicStats, out StatxBuffer stat).IsSuccess &&
        (stat.Attributes & StatxAttributes.MountRoot) != 0 && stat.DevMajor != 0;
}

/// <summary>
/// The connection of the kernel for one core dump: the request and acknowledge protocol of <c>include/uapi/linux/coredump.h</c>,
/// then the bytes of the core dump. The time limit covers the whole connection.
/// </summary>
internal sealed class CoreDumpStream : Stream
{
    private const int MaxRequestBytes = 4096;

    private readonly OwnedFd _connection;
    private readonly TimeSpan _timeout;
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _position;

    /// <summary>Initializes a stream over a non-blocking socket, which the caller keeps.</summary>
    internal CoreDumpStream(OwnedFd connection, TimeSpan timeout)
    {
        _connection = connection;
        _timeout = timeout;
    }

    /// <summary>Gets or sets a stream that gets a copy of all the bytes of the core dump.</summary>
    internal Stream? Copy { get; set; }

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
        using (FdLease lease = _connection.Borrow())
        {
            int sent = UnixSocket.SendMsg(lease.Fd, MemoryMarshal.AsBytes(new ReadOnlySpan<CoreDumpAck>(in ack))).ThrowIfError("answer a coredump request");
            if (sent != Marshal.SizeOf<CoreDumpAck>()) throw new IOException("The answer to a coredump request was not sent whole.");
        }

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
        using FdLease lease = _connection.Borrow();
        while (true)
        {
            TimeSpan remaining = _timeout - Stopwatch.GetElapsedTime(_start);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("the core dump reached its time limit");

            LinuxResult<int> read = LinuxIO.Read(lease.Fd, buffer);
            if (read.IsSuccess) return read.Value;
            if (read.Error == LinuxError.Interrupted) continue;
            if (read.Error != LinuxError.TryAgain) throw new LinuxException(read.Error, "read a core dump");

            var poll = new PollFd(lease.Fd, PollEvents.In);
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
