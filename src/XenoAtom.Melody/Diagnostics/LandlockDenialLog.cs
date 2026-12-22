// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Text;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Copies what Landlock refuses to confined components from the kernel to a <see cref="BoundedRingLogger"/>.
/// </summary>
/// <remarks>
/// <para>
/// It enables the Landlock tracepoints of Linux 7.3 in a trace instance of its own and reads them when <see cref="Poll"/> is called.
/// The mount stays detached. The instance itself belongs to the kernel and may outlive the host.
/// </para>
/// <para>
/// Each entry is a line of the kernel. The <c>landlock_enforce_domain</c> line of a component gives its process and its domain,
/// and the <c>landlock_deny_*</c> lines give the domain, the missing rights (<c>blockers</c>) and the object.
/// </para>
/// </remarks>
public sealed class LandlockDenialLog : IDisposable
{
    /// <summary>The number of lines that can be logged at once, enough for the start of a component.</summary>
    internal const int MaxBurstLines = 20;

    /// <summary>
    /// The time after which one more line can be logged. Logging is synchronous and slow on a serial port: a component that is
    /// refused something all the time must not hold up the host loop.
    /// </summary>
    internal const int MillisecondsPerLine = 500;

    private const string Category = "landlock";
    private const int MaxLineBytes = 8192;
    private const int MaxReadsPerPoll = 8;

    private const string DefaultInstance = "melody";

    private static readonly string[] Events =
    [
        "landlock_enforce_domain",
        "landlock_free_domain",
        "landlock_deny_access_fs",
        "landlock_deny_access_net",
        "landlock_deny_ptrace",
        "landlock_deny_scope_signal",
        "landlock_deny_scope_abstract_unix_socket",
    ];

    /// <summary>
    /// .NET writes the name of each thread to <c>/proc/&lt;pid&gt;/task/&lt;tid&gt;/comm</c>, which the read-only access to <c>/proc</c> refuses
    /// without any effect on the component. The kernel leaves out these denials only: a write (<c>blockers_access</c> is
    /// <c>LANDLOCK_ACCESS_FS_WRITE_FILE</c>) to that file. A quiet rule of Landlock cannot do it: it does not apply to the tracepoints.
    /// </summary>
    private const string FileDenialFilter = "!(pathname ~ \"/proc/*/task/*/comm\" && blockers_access == 2)";

    private readonly BoundedRingLogger _logger;
    private readonly string _instancePath;
    private readonly byte[] _buffer = new byte[MaxLineBytes];
    private readonly byte[] _partial = new byte[MaxLineBytes];
    private int _partialLength;
    private OwnedFd? _tracefs;
    private OwnedFd? _pipe;
    private int _availableLines = MaxBurstLines;
    private long _lastRefill;
    private long _suppressed;

    internal LandlockDenialLog(BoundedRingLogger logger, string instance = DefaultInstance)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _instancePath = $"instances/{instance}";
    }

    /// <summary>
    /// Starts to trace the Landlock denials. It requires <c>CAP_SYS_ADMIN</c> and the Landlock tracepoints of Linux 7.3.
    /// </summary>
    /// <param name="logger">The logger that receives the denials.</param>
    /// <returns>The started log, to poll and then to dispose, or the error of the kernel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is <see langword="null"/>.</exception>
    public static LinuxResult<LandlockDenialLog> TryStart(BoundedRingLogger logger) => TryStart(logger, DefaultInstance);

    internal static LinuxResult<LandlockDenialLog> TryStart(BoundedRingLogger logger, string instance)
    {
        var log = new LandlockDenialLog(logger, instance);
        try
        {
            LinuxResult started = log.Start();
            return started.IsError ? started.Error : LinuxResult<LandlockDenialLog>.Success(log);
        }
        finally
        {
            if (log._pipe is null) log.Dispose();
        }
    }

    /// <summary>Logs a bounded batch of the pending events, without waiting for new ones. Call from the host loop, never concurrently with disposal.</summary>
    public void Poll()
    {
        if (_pipe is null)
        {
            return;
        }

        LinuxError error = LinuxError.None;
        using (FdLease lease = _pipe.Borrow())
        {
            for (int i = 0; i < MaxReadsPerPoll; i++)
            {
                LinuxResult<int> read = LinuxIO.Read(lease.Fd, _buffer);
                if (read.Error == LinuxError.TryAgain || read.Error == LinuxError.Interrupted) break;
                if (read.IsError || read.Value == 0)
                {
                    error = read.IsError ? read.Error : LinuxError.IOError;
                    break;
                }

                Process(_buffer.AsSpan(0, read.Value), Environment.TickCount64);
            }
        }

        ReportSuppressed(Environment.TickCount64);
        if (error != LinuxError.None)
        {
            Dispose();
            Log(MelodyLogLevel.Warn, $"Stopped reading Landlock trace: {error}.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        LogSuppressed();
        _pipe?.Dispose();
        _pipe = null;
        if (_tracefs is not null)
        {
            using (FdLease lease = _tracefs.Borrow())
            {
                // Removing the instance disables its events.
                var removed = LinuxFs.UnlinkAt(lease.Fd, Encoding.ASCII.GetBytes(_instancePath), UnlinkAtFlags.RemoveDir);
                if (removed.IsError && removed.Error != LinuxError.NoSuchFileOrDirectory)
                    Log(MelodyLogLevel.Warn, $"Could not remove Landlock trace instance: {removed.Error}.");
            }
            _tracefs.Dispose();
            _tracefs = null;
        }
    }

    /// <summary>Logs the complete lines of <paramref name="chunk"/> and keeps the last one until its end is received.</summary>
    internal void Process(ReadOnlySpan<byte> chunk, long nowMilliseconds)
    {
        while (!chunk.IsEmpty)
        {
            int end = chunk.IndexOf((byte)'\n');
            ReadOnlySpan<byte> part = end < 0 ? chunk : chunk[..end];
            if (end < 0 || _partialLength != 0)
            {
                int count = Math.Min(part.Length, MaxLineBytes - _partialLength);
                part[..count].CopyTo(_partial.AsSpan(_partialLength));
                _partialLength += count;
                if (end < 0) return;

                part = _partial.AsSpan(0, _partialLength);
                _partialLength = 0;
            }

            LogLine(part[..Math.Min(part.Length, MaxLineBytes)].Trim(" \r\t"u8), nowMilliseconds);
            chunk = chunk[(end + 1)..];
        }
    }

    /// <summary>Logs how many events were not shown, once the rate allows it.</summary>
    internal void ReportSuppressed(long nowMilliseconds)
    {
        long earned = (nowMilliseconds - _lastRefill) / MillisecondsPerLine;
        if (earned > 0)
        {
            _availableLines = (int)Math.Min(MaxBurstLines, _availableLines + earned);
            _lastRefill += earned * MillisecondsPerLine;
        }

        // Keep a line for the next event: under a constant flow, the log would otherwise only contain summaries.
        if (_suppressed != 0 && _availableLines >= 2)
        {
            _availableLines--;
            LogSuppressed();
        }
    }

    private void LogSuppressed()
    {
        if (_suppressed == 0) return;
        Log(MelodyLogLevel.Warn, $"{_suppressed} more Landlock event(s) not shown.");
        _suppressed = 0;
    }

    private void LogLine(ReadOnlySpan<byte> line, long nowMilliseconds)
    {
        if (line.IsEmpty) return;
        if (TryParseLostEvents(line, out long lost))
        {
            _suppressed += lost;
            return;
        }

        ReportSuppressed(nowMilliseconds);
        if (_suppressed != 0 || _availableLines == 0)
        {
            _suppressed++;
            return;
        }

        _availableLines--;
        bool isDomain = line.IndexOf(": landlock_enforce_domain:"u8) >= 0 || line.IndexOf(": landlock_free_domain:"u8) >= 0;
        Log(isDomain ? MelodyLogLevel.Info : MelodyLogLevel.Warn, Encoding.UTF8.GetString(line));
    }

    /// <summary>Parses <c>CPU:0 [LOST 12 EVENTS]</c>, which the kernel writes for the events it overwrote before they were read.</summary>
    private static bool TryParseLostEvents(ReadOnlySpan<byte> line, out long count)
    {
        count = 0;
        ReadOnlySpan<byte> start = " [LOST "u8;
        ReadOnlySpan<byte> end = " EVENTS]"u8;
        int index = line.IndexOf(start);
        if (index < 0 || !line.StartsWith("CPU:"u8) || !line.EndsWith(end)) return false;

        ReadOnlySpan<byte> number = line[(index + start.Length)..];
        return Utf8Parser.TryParse(number, out count, out int length) && number[length..].SequenceEqual(end);
    }

    private void Log(MelodyLogLevel level, string message) =>
        _logger.Log(level, Category, message);

    internal static LinuxResult<OwnedFd> MountTracefs()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return LinuxError.OperationNotSupported;

        LinuxResult<OwnedFd> context = LinuxFs.FsOpen("tracefs"u8);
        if (context.IsError)
        {
            return context.Error;
        }

        using OwnedFd contextFd = context.Value;
        using FdLease contextLease = contextFd.Borrow();
        LinuxResult created = LinuxFs.FsConfig(contextLease.Fd, FsConfigCommand.CmdCreate, []);
        if (created.IsError)
        {
            return created.Error;
        }

        return LinuxFs.FsMount(
            contextLease.Fd, FsMountFlags.CloExec, MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec);
    }

    private LinuxResult Start()
    {
        LinuxResult<OwnedFd> mount = MountTracefs();
        if (mount.IsError)
        {
            return mount.Error;
        }

        using FdLease lease = mount.Value.Borrow();
        byte[] path = Encoding.ASCII.GetBytes(_instancePath);
        LinuxResult instance = LinuxFs.MkdirAt(lease.Fd, path, 0x1C0 /* 0700 */);
        if (instance.Error == LinuxError.FileExists)
        {
            // Reset stale events, filters and buffers after a crash. An active trace_pipe keeps the instance busy.
            instance = LinuxFs.UnlinkAt(lease.Fd, path, UnlinkAtFlags.RemoveDir);
            if (instance.IsSuccess) instance = LinuxFs.MkdirAt(lease.Fd, path, 0x1C0);
        }
        if (instance.IsError)
        {
            mount.Value.Dispose();
            return instance;
        }
        _tracefs = mount.Value;

        LinuxResult result = WriteControl(lease.Fd, "buffer_size_kb", "64"u8); // Per CPU
        if (result.IsError) return result;

        result = WriteControl(lease.Fd, "events/landlock/landlock_deny_access_fs/filter", Encoding.ASCII.GetBytes(FileDenialFilter));
        if (result.IsError) return result;

        foreach (string name in Events)
        {
            result = WriteControl(lease.Fd, $"events/landlock/{name}/enable", "1"u8);
            if (result.IsError) return result;
        }

        LinuxResult<OwnedFd> pipe = Open(lease.Fd, "trace_pipe", OpenFlags.ReadOnly | OpenFlags.NonBlocking);
        if (pipe.IsError)
        {
            return pipe.Error;
        }

        _pipe = pipe.Value;
        return LinuxResult.Success;
    }

    private LinuxResult WriteControl(BorrowedFd tracefs, string name, ReadOnlySpan<byte> value)
    {
        LinuxResult<OwnedFd> opened = Open(tracefs, name, OpenFlags.WriteOnly);
        if (opened.IsError)
        {
            return opened.Error;
        }

        using OwnedFd fd = opened.Value;
        using FdLease lease = fd.Borrow();
        LinuxResult<int> written = LinuxIO.Write(lease.Fd, value);
        if (written.IsError) return written.Error;
        return written.Value == value.Length ? LinuxResult.Success : LinuxError.IOError;
    }

    private LinuxResult<OwnedFd> Open(BorrowedFd tracefs, string name, OpenFlags flags)
    {
        OpenHow how = OpenHow.Create(flags | OpenFlags.CloExec);
        return LinuxFs.OpenAt2(tracefs, Encoding.ASCII.GetBytes($"{_instancePath}/{name}"), in how);
    }
}
