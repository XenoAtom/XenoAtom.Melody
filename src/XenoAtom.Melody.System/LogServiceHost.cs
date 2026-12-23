// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The side of System of the log service: starts it, starts it again when it fails, and gives it the socket of each source.
/// </summary>
/// <remarks>
/// System never depends on the service. Its own messages wait in the kernel log. It keeps the receiving end of the sockets of all
/// sources, so that messages wait there while the service does not run. Any thread can use this class.
/// </remarks>
internal sealed class LogServiceHost : IDisposable
{
    /// <summary>The directory of the log, which only the service can read.</summary>
    internal const string LogDirectory = "/melody/log";

    private const string ExecutablePath = "/usr/lib/melody/melody-log";
    private const string ComponentId = "melody.log";
    // The user and the group.
    private const uint UserId = KernelLogCopyHeader.ReaderGroupId;
    private const int SocketBytes = 1024 * 1024;
    private const int MaxEndedSources = 8;
    private const int MaxDiskMiB = 256, MaxMemoryMiB = 16;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    // PID 1 gives System 5 seconds to end.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxRestartDelay = TimeSpan.FromMinutes(1);
    private static readonly Logger Log = LogManager.GetLogger("log");

    private readonly Lock _lock = new();
    private readonly List<Source> _sources = [];
    // PID 1 gives the service time to store the last messages of System, also when System crashes.
    private readonly CgroupManager _cgroups = new(CgroupManager.LastCgroupRoot);
    private readonly ComponentSupervisor _supervisor;
    private Timer? _timer;
    private SupervisedProcess? _process;
    private OwnedFd? _control;
    private TimeSpan _restartDelay = TimeSpan.FromSeconds(1);
    private long _startedAt, _restartAt = long.MaxValue;
    private int _lastQuery;
    private bool _stopped;
    private bool _persistent;

    internal LogServiceHost() => _supervisor = new ComponentSupervisor(_cgroups);

    /// <summary>Creates the socket of a process that is about to start.</summary>
    /// <returns>The sending end for that process, or <see langword="null"/>. It then has no <paramref name="source"/>.</returns>
    internal OwnedFd? OpenSource(out Source? source)
    {
        source = null;
        if (_stopped || !LinuxRuntimeInfo.IsSupportedLinuxTarget) return null;
        LinuxResult<(OwnedFd First, OwnedFd Second)> pair = UnixSocket.SocketPair();
        if (pair.IsError)
        {
            Log.Warn($"The kernel refused a socket for the log: {pair.Error}");
            return null;
        }

        (OwnedFd send, OwnedFd receive) = pair.Value;
        using (FdLease lease = send.Borrow()) _ = UnixSocket.SetSendBufferSize(lease.Fd, SocketBytes);
        source = new Source(receive);
        return send;
    }

    /// <summary>Tells the service which process has the other end of the socket.</summary>
    internal void Register(Source source, in LogSource identity)
    {
        lock (_lock)
        {
            source.Identity = identity;
            if (_stopped)
            {
                source.Dispose();
                return;
            }

            _sources.Add(source);
            Send(source);
        }
    }

    /// <summary>The process of a source has ended. What it sent is still stored.</summary>
    internal void Close(Source source)
    {
        lock (_lock)
        {
            source.Ended = true;
            if (!_sources.Contains(source) || source.IsDrained()) Remove(source);
            if (_sources.Count(static s => s.Ended) > MaxEndedSources)
            {
                Source oldest = _sources.First(static s => s.Ended);
                Remove(oldest);
                Log.Warn($"Stopped keeping the log socket of {oldest.Identity.Component} ({oldest.Identity.ProcessId}). Unread messages may be lost.");
            }
        }
    }

    /// <summary>Starts the service on the mounted <c>/melody</c>, and watches it.</summary>
    internal void Start()
    {
        lock (_lock)
        {
            if (_stopped || _timer is not null || !LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
            if (!File.Exists(ExecutablePath))
            {
                Log.Warn("This image has no log service. Messages are only kept in the kernel log.");
                return;
            }

            _persistent = CrashReporter.IsDiskMount("/melody");
            StartProcess();
            _timer = new Timer(static host => ((LogServiceHost)host!).OnTimer(), this, PollInterval, PollInterval);
        }
    }

    private void OnTimer()
    {
        // A query can take longer than the interval.
        if (!_lock.TryEnter()) return;
        try
        {
            PollCore();
        }
        catch (Exception ex)
        {
            // It would end this process.
            Log.Error(ex, "Cannot supervise the log service.");
        }
        finally
        {
            _lock.Exit();
        }
    }

    /// <summary>Starts the service again if it ended.</summary>
    internal void Poll()
    {
        lock (_lock) PollCore();
    }

    private void PollCore()
    {
        if (_stopped) return;
        // A successful send only queues the descriptor. Keep it until the last packet was actually read,
        // and retry transfers that did not fit in the control socket.
        for (int i = _sources.Count - 1; i >= 0; i--)
        {
            Source source = _sources[i];
            if (source.Ended && source.IsDrained()) Remove(source);
            else if (!source.Sent) Send(source);
        }

        if (_process is not null)
        {
            string reason;
            try
            {
                if (!_process.TryPollExit(out ProcessExitStatus status)) return;
                reason = $"exitCode={status.ExitCode}";
            }
            catch (LinuxException ex)
            {
                // A failed pidfd is no longer useful for supervision. Close it before trying again.
                reason = ex.Message;
            }

            Release();
            if (Environment.TickCount64 - _startedAt > MaxRestartDelay.TotalMilliseconds) _restartDelay = TimeSpan.FromSeconds(1);
            Log.Error($"The log service ended ({reason}). Uncommitted messages may have been lost. It starts again in {_restartDelay.TotalSeconds} s.");
            ScheduleRestart();
        }

        if (_process is null && Environment.TickCount64 >= _restartAt) StartProcess();
    }

    /// <summary>Asks the service for messages.</summary>
    /// <param name="boot">0 for this boot, -1 for the one before.</param>
    /// <param name="warningsOnly">Leaves out the messages below a warning.</param>
    /// <param name="count">The maximum number of messages.</param>
    internal string Query(int boot, bool warningsOnly, int count)
    {
        lock (_lock)
        {
            PollCore();
            if (_control is null) return Unavailable;

            using FdPin control = _control.Pin();
            return Query(control.Fd, new LogQuery(++_lastQuery, boot, warningsOnly, count));
        }
    }

    private const string Unavailable = "The log service is not available.";

    internal static string Query(BorrowedFd fd, LogQuery query)
    {
        byte[] buffer = new byte[LogServiceProtocol.MaxPacketSize];
        if (UnixSocket.SendMsg(fd, LogServiceProtocol.EncodeQuery(query), flags: MsgFlags.DontWait).IsError) return Unavailable;

        // A time limit alone doesn't bound how much a broken service can make System allocate.
        int maxChars = Math.Clamp(query.Count, 1, 100) * (2 * LogServiceProtocol.MaxPacketSize);
        var text = new StringBuilder();
        long end = Environment.TickCount64 + (long)QueryTimeout.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            LinuxResult<UnixRecvResult> received = UnixSocket.RecvMsg(fd, buffer, maxFds: 0, MsgFlags.DontWait);
            if (received.IsError)
            {
                if (received.Error != LinuxError.TryAgain && received.Error != LinuxError.Interrupted) return Unavailable;
                _ = XenoAtom.Linux.IO.Poll.Wait([new PollFd(fd, PollEvents.In)], TimeSpan.FromMilliseconds(Math.Max(end - Environment.TickCount64, 0)));
                continue;
            }

            int length;
            using (UnixRecvResult packet = received.Value) length = packet.BytesReceived;
            if (length == 0) return Unavailable;
            // An answer to the query before can still arrive.
            if (!LogServiceProtocol.TryDecodeAnswer(buffer.AsSpan(0, length), query.Id, out string part)) continue;
            if (part.Length == 0) return text.ToString().TrimEnd('\n');
            if (part.Length > maxChars - text.Length) break;
            text.Append(SystemLog.CleanLines(part));
        }

        return text.Append("(The log service did not finish its answer.)").ToString();
    }

    /// <summary>Has the service store all messages before the machine stops. Later messages are not stored.</summary>
    internal void Stop()
    {
        lock (_lock)
        {
            if (_stopped) return;
            StopProcess(StopTimeout);
            Dispose();
        }
    }

    /// <summary>
    /// Lets go of the service without a stop, like the end of this process. The service stores what is left and ends by itself.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            _timer?.Dispose();
            _control?.Dispose();
            _control = null;
            _process?.Dispose();
            _process = null;
            foreach (Source source in _sources) source.Dispose();
            _sources.Clear();
        }
    }

    /// <summary>Kills the service, to test that it starts again.</summary>
    internal void Kill()
    {
        lock (_lock)
        {
            if (_process?.PidFdHandle is not { } handle) return;
            using FdLease process = handle.Borrow();
            PidFd.SendSignal(process.Fd, 9).ThrowIfError("kill the log service");
        }
    }

    private void StartProcess()
    {
        _restartAt = long.MaxValue;
        _startedAt = Environment.TickCount64;
        try
        {
            CreateDirectory(LogDirectory);
            using OwnedFd kernelLog = Open("/dev/kmsg", OpenFlags.ReadOnly | OpenFlags.NonBlocking);
            using OwnedFd console = Open("/dev/console", OpenFlags.WriteOnly | OpenFlags.NoControllingTerminal);
            (OwnedFd control, OwnedFd serviceControl) = UnixSocket.SocketPair().ThrowIfError("create the control socket of the log service");
            _control = control;
            using (serviceControl)
            using (FdPin kernelPin = kernelLog.Pin())
            using (FdPin consolePin = console.Pin())
            using (FdPin controlPin = serviceControl.Pin())
            {
                _process = _supervisor.Launch(CreateLaunchSpec(controlPin.Fd, kernelPin.Fd, consolePin.Fd));
            }

            foreach (Source source in _sources) Send(source);

            Log.Info($"Started the log service (pid={_process.Pid}, persistent={_persistent}).");
        }
        catch (Exception ex)
        {
            Release();
            Log.Error(ex, $"The log service cannot start. System tries again in {_restartDelay.TotalSeconds} s.");
            ScheduleRestart();
        }
    }

    private ComponentLaunchSpec CreateLaunchSpec(BorrowedFd control, BorrowedFd kernelLog, BorrowedFd console)
    {
        var directories = new Dictionary<string, ResolvedDirectoryGrant>(StringComparer.Ordinal)
        {
            ["log"] = new("log", LogDirectory, DirectoryRights.Read | DirectoryRights.Write | DirectoryRights.Create | DirectoryRights.Delete | DirectoryRights.List,
                NoSymlinks: true, NoCrossMount: true),
        };
        // A granted directory must exist, and PID 1 may have failed to create this one.
        if (Directory.Exists(KernelLogCopyHeader.DirectoryPath))
        {
            directories["early-log"] = new("early-log", KernelLogCopyHeader.DirectoryPath, DirectoryRights.Read | DirectoryRights.List, NoSymlinks: true, NoCrossMount: true);
        }

        return new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant(
                componentId: ComponentId,
                generationId: "os",
                entry: "melody-log",
                profile: IsolationProfile.App,
                network: NetworkIsolationMode.None,
                quota: new ResourceQuota(MemoryBytes: 96L * 1024 * 1024, CpuQuotaPercent: 100, MaxPids: 16, MaxOpenFiles: 256),
                requireLandlock: true,
                directories: directories,
                devices: new Dictionary<string, ResolvedDeviceGrant>(StringComparer.Ordinal),
                services: new HashSet<string>(StringComparer.Ordinal)),
            ExecutablePath = ExecutablePath,
            Arguments =
            [
                ExecutablePath,
                LogDirectory,
                File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(),
                File.ReadAllText("/proc/sys/kernel/osrelease").Trim(),
                (_persistent ? MaxDiskMiB : MaxMemoryMiB).ToString(CultureInfo.InvariantCulture),
                KernelLogCopyHeader.DirectoryPath,
            ],
            Uid = UserId,
            Gid = UserId,
            OutlivesParent = true,
            ExtraFdMappings =
            [
                new(console, 2),
                new(control, LogServiceProtocol.ControlFd),
                new(kernelLog, LogServiceProtocol.KernelLogFd),
            ],
        };
    }

    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, mode);
        using OwnedFd directory = Open(path, OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.NoFollow);
        using FdLease lease = directory.Borrow();
        // CreateDirectory does not apply the mode when the directory already exists.
        LinuxFs.Fchmod(lease.Fd, (uint)mode).ThrowIfError($"restrict {path} to the log service");
        LinuxFs.Fchown(lease.Fd, UserId, UserId).ThrowIfError($"give {path} to the log service");
    }

    private static OwnedFd Open(string path, OpenFlags flags)
    {
        OpenHow how = OpenHow.Create(flags | OpenFlags.CloExec);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how).ThrowIfError($"open {path}");
    }

    private void Send(Source source)
    {
        if (_control is null || source.Sent) return;
        using (FdLease control = _control.Borrow())
        using (FdLease socket = source.Socket.Borrow())
        {
            source.Sent = UnixSocket.SendMsg(control.Fd, LogServiceProtocol.EncodeSource(source.Identity), [socket.Fd], MsgFlags.DontWait).IsSuccess;
        }
    }

    private void Remove(Source source)
    {
        _sources.Remove(source);
        source.Dispose();
    }

    private void StopProcess(TimeSpan timeout)
    {
        _restartAt = long.MaxValue;
        if (_process is null) return;
        try
        {
            using FdLease control = _control!.Borrow();
            using FdLease process = _process.PidFdHandle!.Borrow();
            bool asked = UnixSocket.SendMsg(control.Fd, [(byte)LogControl.Stop], flags: MsgFlags.DontWait).IsSuccess;
            if (!asked || !PidFd.WaitForReap(process.Fd, timeout).TryGetValue(out bool ended) || !ended) Log.Warn("The log service did not stop in time.");
        }
        catch (Exception ex)
        {
            Log.Warn($"The log service did not stop as it should: {ex.Message}");
        }

        Release();
    }

    private void ScheduleRestart()
    {
        _restartAt = Environment.TickCount64 + (long)_restartDelay.TotalMilliseconds;
        _restartDelay = TimeSpan.FromTicks(Math.Min(_restartDelay.Ticks * 2, MaxRestartDelay.Ticks));
    }

    // The group kills a service that still runs.
    private void Release()
    {
        _process?.Dispose();
        _process = null;
        _control?.Dispose();
        _control = null;
        foreach (Source source in _sources) source.Sent = false;
        try
        {
            _cgroups.KillAndRemoveAllCgroups(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Log.Warn($"Incomplete cleanup of the log service: {ex.Message}");
        }
    }

    /// <summary>The receiving end of the socket of one process.</summary>
    internal sealed class Source(OwnedFd socket) : IDisposable
    {
        internal OwnedFd Socket { get; } = socket;

        internal LogSource Identity { get; set; }

        /// <summary>The running service has this source.</summary>
        internal bool Sent { get; set; }

        /// <summary>The process has ended.</summary>
        internal bool Ended { get; set; }

        internal bool IsDrained()
        {
            using FdLease lease = Socket.Borrow();
            // Peek without consuming anything. Even a truncated packet means there is more to read.
            LinuxResult<UnixRecvResult> result = UnixSocket.RecvMsg(lease.Fd, stackalloc byte[1], 0, MsgFlags.Peek | MsgFlags.DontWait);
            if (result.IsError) return false;
            using UnixRecvResult packet = result.Value;
            return packet.BytesReceived == 0;
        }

        public void Dispose() => Socket.Dispose();
    }
}
