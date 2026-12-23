// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The sockets into which the processes write their log messages. System creates one for each process and gives the other end to the log service. It keeps a copy of that end, so
/// messages wait in the socket while the log service does not run, and its next process gets them. The clients of the log service wait until it has all sockets, so that no answer
/// misses the messages in them.
/// </summary>
/// <remarks>Everything runs on the loop of the manager. No process waits for the log.</remarks>
internal sealed class ServiceLogs : IDisposable
{
    /// <summary>How many sockets of ended processes wait for the log service. A service that crashes all the time would otherwise fill the memory while no log service runs.</summary>
    internal const int MaxEnded = 8;

    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1);
    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly SystemClient _system;
    private readonly ServiceSockets _sockets;
    private readonly TimeProvider _time;
    private readonly bool _hasLogService;

    // The oldest first.
    private readonly List<ProcessLog> _logs = [];
    private IServiceProcess? _process;
    private JsonRpcConnection? _connection;
    private bool _isAdding;
    private bool _isWatching;
    private bool _isDisposed;

    /// <summary>Creates the object.</summary>
    /// <param name="plan">Tells whether there is a log service.</param>
    /// <param name="manager">Tells when the log service comes and goes.</param>
    /// <param name="broker">Connects System with the log service, and then the other clients.</param>
    /// <param name="sockets">Creates the sockets.</param>
    /// <param name="time">The clock.</param>
    internal ServiceLogs(BootPlan plan, ServiceManager manager, ConnectionBroker broker, ServiceSockets sockets, TimeProvider time)
    {
        _manager = manager;
        _broker = broker;
        _system = new SystemClient(manager, broker, sockets, time, preparesProviders: true);
        _sockets = sockets;
        _time = time;
        _hasLogService = plan.Find(ServiceStopOrder.LogService) is not null;
        if (_hasLogService) broker.HoldClients(ServiceStopOrder.LogService);
        manager.Ready += OnReady;
        manager.Down += OnDown;
    }

    /// <summary>Gets how many sockets System keeps.</summary>
    internal int Count => _logs.Count;

    /// <summary>Gets whether the log service can get sockets now.</summary>
    internal bool IsConnected => _connection is { Completion.IsCompleted: false };

    /// <summary>Creates the socket of a process that is about to start.</summary>
    /// <param name="service">The service of the process.</param>
    /// <returns>The socket, or <see langword="null"/> when nobody would read it: for the log service itself, and in an image without one.</returns>
    /// <exception cref="LinuxException">The kernel has no socket for it.</exception>
    internal ProcessLog? Open(ServiceEntry service)
    {
        if (!_hasLogService || service.Id == ServiceStopOrder.LogService) return null;
        (OwnedFd write, OwnedFd read) = _sockets.CreateLogPair();
        return new ProcessLog(this, service, write, read);
    }

    /// <summary>Lets go of all sockets. What is still in them, only a log service that runs can read.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _manager.Ready -= OnReady;
        _manager.Down -= OnDown;
        Disconnect();
        foreach (ProcessLog log in _logs) log.Close();
        _logs.Clear();
    }

    /// <summary>The socket of one process.</summary>
    internal sealed class ProcessLog(ServiceLogs owner, ServiceEntry service, OwnedFd write, OwnedFd read) : IDisposable
    {
        private bool _isClosed;

        /// <summary>Gets the end for the process.</summary>
        internal OwnedFd Write => write;

        /// <summary>Gets who writes, or <see langword="null"/> before the process has started.</summary>
        internal LogSource? Source { get; private set; }

        internal OwnedFd Read => read;

        /// <summary>Gets or sets the connection over which the log service got the socket.</summary>
        internal JsonRpcConnection? Reader { get; set; }

        /// <summary>Gets or sets whether the message with <see cref="Read"/> may not have left yet. Until then it stays open, because the connection would end otherwise.</summary>
        internal bool IsPassing { get; set; }

        internal bool HasEnded { get; private set; }

        /// <summary>The process has started, so its messages go to the log service.</summary>
        internal void Start(int processId)
        {
            // The log service sees the end of the process only when nobody else has this end.
            write.Dispose();
            Source = new LogSource(service.Id, service.Manifest.Version, Path.GetFileNameWithoutExtension(service.Manifest.Entry), processId);
            owner.Add(this);
        }

        /// <summary>The process has ended, or has never started. What it has written is still stored.</summary>
        public void Dispose()
        {
            write.Dispose();
            if (HasEnded) return;
            HasEnded = true;
            if (Source is null) read.Dispose();
            else owner.OnEnded();
        }

        /// <summary>System does not need the socket anymore.</summary>
        internal void Close()
        {
            _isClosed = true;
            if (!IsPassing) read.Dispose();
        }

        internal void OnPassed()
        {
            IsPassing = false;
            if (_isClosed) read.Dispose();
        }
    }

    private void Add(ProcessLog log)
    {
        if (_isDisposed)
        {
            log.Close();
            return;
        }
        _logs.Add(log);
        _ = AddAllAsync();
    }

    private void OnReady(string service, IServiceProcess process)
    {
        if (service != ServiceStopOrder.LogService) return;
        Disconnect();
        _process = process;
        _ = StayConnectedAsync(process);
    }

    private void OnDown(string service, string reason)
    {
        // The process can still store what it has, and its next one gets all sockets again.
        if (service == ServiceStopOrder.LogService) Disconnect();
    }

    private void Disconnect()
    {
        _process = null;
        if (_connection is not { } connection) return;
        _connection = null;
        _ = connection.CloseAsync();
    }

    /// <summary>Opens the log service, and opens it again when only the connection ends and the process goes on. Otherwise nobody would read the messages of later processes.</summary>
    private async Task StayConnectedAsync(IServiceProcess process)
    {
        while (_process == process)
        {
            string reason = "The connection has ended.";
            try
            {
                JsonRpcConnection connection = _connection = _system.Open<ILog>();
                _ = AddAllAsync();
                await connection.Completion;
            }
            catch (Exception exception) when (exception is JsonRpcException or LinuxException)
            {
                reason = exception.Message;
            }
            await Task.Delay(s_retryDelay, _time);
            if (_process != process) return;

            // Its clients have waited long enough: the next connection can end in the same way.
            _broker.ReleaseClients(ServiceStopOrder.LogService);
            Log.Warn($"System opens the log service again: {reason}");
        }
    }

    /// <summary>Gives the log service all sockets that it does not have. One after the other, so that few descriptors are on their way.</summary>
    private async Task AddAllAsync()
    {
        if (_isAdding) return;
        _isAdding = true;
        while (_connection is { } connection && _logs.Find(log => log.Reader != connection) is { } log)
        {
            log.Reader = connection;
            log.IsPassing = true;
            try
            {
                await connection.GetClient<ILog>().AddSourceAsync(log.Source!, log.Read);
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.DeadlineExceeded)
            {
                // It may have the socket. To add it twice does nothing. Its clients have waited long enough.
                log.Reader = null;
                if (_connection == connection) ReleaseClients();
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
            {
                // It gets the socket over the next connection.
            }
            catch (Exception exception)
            {
                Log.Warn($"The log service does not read the messages of {log.Source!.Component} (pid {log.Source.ProcessId}): {exception.Message}");
            }
            log.OnPassed();
            if (log.Reader is null) await Task.Delay(s_retryDelay, _time);
        }
        _isAdding = false;
        ReleaseClients();
    }

    private void ReleaseClients()
    {
        // Otherwise the next connection does it, to the same process or to the next one.
        if (IsConnected) _broker.ReleaseClients(ServiceStopOrder.LogService);
    }

    private void OnEnded()
    {
        if (_isDisposed) return;
        RemoveEnded();
        if (!_isWatching) _ = WatchEndedAsync();
    }

    private async Task WatchEndedAsync()
    {
        _isWatching = true;
        while (_logs.Exists(static log => log.HasEnded))
        {
            await Task.Delay(s_interval, _time);
            RemoveEnded();
        }
        _isWatching = false;
    }

    /// <summary>Closes the sockets of ended processes whose messages are all stored, and the oldest ones when too many are left.</summary>
    private void RemoveEnded()
    {
        foreach (ProcessLog log in _logs.Where(log => log.HasEnded && _sockets.IsEmpty(log.Read)).ToArray()) Remove(log);
        for (int left = _logs.Count(static log => log.HasEnded); left > MaxEnded; left--)
        {
            ProcessLog oldest = _logs.Find(static log => log.HasEnded)!;
            Log.Warn($"The last messages of {oldest.Source!.Component} (pid {oldest.Source.ProcessId}) are lost, because no log service has read them.");
            Remove(oldest);
        }
    }

    private void Remove(ProcessLog log)
    {
        _logs.Remove(log);
        log.Close();
    }
}
