// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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
/// The tracefs mount is never attached to the file system, so no other process sees it.
/// </para>
/// <para>
/// Each entry is a line of the kernel. The <c>landlock_enforce_domain</c> line of a component gives its process and its domain,
/// and the <c>landlock_deny_*</c> lines give the domain, the missing rights (<c>blockers</c>) and the object.
/// </para>
/// </remarks>
public sealed class LandlockDenialLog : IDisposable
{
    /// <summary>The maximum number of lines logged per second: a component must not be able to flood the log with denials.</summary>
    internal const int MaxLinesPerSecond = 20;

    private const string Category = "landlock";
    private const int MaxLineBytes = 8192;
    private const int MaxReadsPerPoll = 8;

    private static ReadOnlySpan<byte> InstancePath => "instances/melody"u8;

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

    private readonly BoundedRingLogger _logger;
    private readonly byte[] _buffer = new byte[MaxLineBytes];
    private readonly StringBuilder _line = new();
    private OwnedFd? _tracefs;
    private OwnedFd? _pipe;
    private long _windowStart = long.MinValue;
    private int _windowLines;
    private long _suppressed;

    internal LandlockDenialLog(BoundedRingLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Starts to trace the Landlock denials. It requires <c>CAP_SYS_ADMIN</c> and the Landlock tracepoints of Linux 7.3.
    /// </summary>
    /// <param name="logger">The logger that receives the denials.</param>
    /// <returns>The started log, to poll and then to dispose, or the error of the kernel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is <see langword="null"/>.</exception>
    public static LinuxResult<LandlockDenialLog> TryStart(BoundedRingLogger logger)
    {
        var log = new LandlockDenialLog(logger);
        LinuxResult started = log.Start();
        if (started.IsError)
        {
            log.Dispose();
            return started.Error;
        }

        return LinuxResult<LandlockDenialLog>.Success(log);
    }

    /// <summary>Logs the denials reported by the kernel since the last call, without blocking.</summary>
    public void Poll()
    {
        if (_pipe is null)
        {
            return;
        }

        using FdLease lease = _pipe.Borrow();
        // The number of reads is bounded, so that a component that causes denials in a loop cannot keep the caller here.
        for (int i = 0; i < MaxReadsPerPoll; i++)
        {
            LinuxResult<int> read = LinuxIO.Read(lease.Fd, _buffer);
            if (read.IsError || read.Value == 0)
            {
                break;
            }

            Process(_buffer.AsSpan(0, read.Value), Environment.TickCount64);
        }

        ReportSuppressed(Environment.TickCount64);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _pipe?.Dispose();
        _pipe = null;
        if (_tracefs is not null)
        {
            using (FdLease lease = _tracefs.Borrow())
            {
                // Removing the instance disables its events
                _ = LinuxFs.UnlinkAt(lease.Fd, InstancePath, UnlinkAtFlags.RemoveDir);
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
            // The kernel escapes paths and names to ASCII. Never keep more than a line of the kernel can hold.
            _line.Append(Encoding.UTF8.GetString(part[..Math.Min(part.Length, MaxLineBytes - Math.Min(_line.Length, MaxLineBytes))]));
            if (end < 0)
            {
                return;
            }

            LogLine(_line.ToString().Trim(), nowMilliseconds);
            _line.Clear();
            chunk = chunk[(end + 1)..];
        }
    }

    /// <summary>Logs the number of lines left out by the limit, once its period is over.</summary>
    internal void ReportSuppressed(long nowMilliseconds)
    {
        if (_suppressed != 0 && nowMilliseconds - _windowStart >= 1000)
        {
            _logger.Warn(Category, $"{_suppressed} more Landlock event(s) not shown.");
            _suppressed = 0;
        }
    }

    private void LogLine(string line, long nowMilliseconds)
    {
        if (line.Length == 0)
        {
            return;
        }

        if (_windowStart == long.MinValue || nowMilliseconds - _windowStart >= 1000)
        {
            ReportSuppressed(nowMilliseconds);
            _windowStart = nowMilliseconds;
            _windowLines = 0;
        }

        if (_windowLines == MaxLinesPerSecond)
        {
            _suppressed++;
            return;
        }

        _windowLines++;
        bool isDomain = line.Contains(": landlock_enforce_domain:", StringComparison.Ordinal) ||
            line.Contains(": landlock_free_domain:", StringComparison.Ordinal);
        _logger.Log(isDomain ? MelodyLogLevel.Info : MelodyLogLevel.Warn, Category, line);
    }

    private LinuxResult Start()
    {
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
            return created;
        }

        LinuxResult<OwnedFd> mount = LinuxFs.FsMount(
            contextLease.Fd, FsMountFlags.CloExec, MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec);
        if (mount.IsError)
        {
            return mount.Error;
        }

        _tracefs = mount.Value;
        using FdLease lease = _tracefs.Borrow();
        LinuxResult instance = LinuxFs.MkdirAt(lease.Fd, InstancePath, 0x1C0 /* 0700 */);
        if (instance.IsError && instance.Error != LinuxError.FileExists) // Left by a host that was killed
        {
            return instance;
        }

        LinuxResult result = WriteControl(lease.Fd, "buffer_size_kb", "64"); // Per CPU
        foreach (string name in Events)
        {
            if (result.IsError)
            {
                return result;
            }
            result = WriteControl(lease.Fd, $"events/landlock/{name}/enable", "1");
        }

        if (result.IsError)
        {
            return result;
        }

        LinuxResult<OwnedFd> pipe = Open(lease.Fd, "trace_pipe", OpenFlags.ReadOnly | OpenFlags.NonBlocking);
        if (pipe.IsError)
        {
            return pipe.Error;
        }

        _pipe = pipe.Value;
        return LinuxResult.Success;
    }

    private static LinuxResult WriteControl(BorrowedFd tracefs, string name, string value)
    {
        LinuxResult<OwnedFd> opened = Open(tracefs, name, OpenFlags.WriteOnly);
        if (opened.IsError)
        {
            return opened.Error;
        }

        using OwnedFd fd = opened.Value;
        using FdLease lease = fd.Borrow();
        LinuxResult<int> written = LinuxIO.Write(lease.Fd, Encoding.ASCII.GetBytes(value));
        return written.IsError ? written.Error : LinuxResult.Success;
    }

    private static LinuxResult<OwnedFd> Open(BorrowedFd tracefs, string name, OpenFlags flags)
    {
        OpenHow how = OpenHow.Create(flags | OpenFlags.CloExec);
        return LinuxFs.OpenAt2(tracefs, Encoding.ASCII.GetBytes($"{Encoding.ASCII.GetString(InstancePath)}/{name}"), in how);
    }
}
