// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService;

/// <summary>
/// Stores the messages of all processes. System starts it first, gives it the socket of each process, and starts it again if it fails.
/// </summary>
/// <remarks>
/// The loop only waits for messages and clients. SQLite waits for the disk, so the <see cref="LogServer"/> runs on another thread, one step at a time. A client gets its messages in small steps
/// between those that store new ones, and only as fast as it asks for them.
/// </remarks>
[MelodyService("melody.log", Start = ServiceStart.Boot)]
[UseStateDirectory]
[UseKernelRight(KernelRight.ReadKernelLog)]
[ServiceLimits(MemoryMiB = 96)]
internal sealed class LogService(ServiceContext context) : ILog, IServiceStart, IServiceStop
{
    /// <summary>The environment variable with the identifier of the boot. The service cannot read <c>/proc/sys</c>.</summary>
    internal const string BootIdEnvironmentVariable = "MELODY_BOOT_ID";

    /// <summary>How many streams all clients can have open, and one of them.</summary>
    internal const int MaxReaders = 64, MaxReadersOfClient = 8;

    /// <summary>A query does not wait longer for messages that were written before it, because others can always write more.</summary>
    private const int CatchUpTimeoutMs = 1000;

    /// <summary>The process has a second after System is gone.</summary>
    private const int EndTimeoutMs = 850;

    /// <summary>Nothing watches the sources anymore at the end.</summary>
    private const int EndDelayMs = 20;

    private readonly SemaphoreSlim _store = new(1);
    private readonly SemaphoreSlim _read = new(1);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ManualResetEventSlim _isStored = new();
    private readonly Watched<(long Number, LogTurn Turn)> _turn = new(default);
    private readonly Dictionary<string, int> _readers = [];
    private LogServer? _server;
    private Task _running = Task.CompletedTask;
    private long _turns;
    private long _endAt = long.MaxValue;
    private int _catchingUp;
    private int _following;
    private bool _isStopped;

    /// <summary>Gets what the machine tells the service. A test replaces it.</summary>
    internal LogMachine Machine { get => field ??= LogMachine.Get(); init; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        LogMachine machine = Machine;
        var own = new OwnLogWriter(Wake) { MinimumLevel = LogLevel.Info };
        SystemLog.AddWriter(own);
        OwnedFd? kernelLog = context.TakeDescriptor("kernel-log");
        context.Stopping.Register(OnStopping);

        // The first turn opens the database. A source can come before, and a query waits for it.
        _running = RunAsync(() =>
        {
            string directory = context.StateDirectory;
            var store = new LogStore(new LogStoreOptions(directory, LogStoreOptions.GetMaxBytes(directory), machine.BootId, machine.Kernel, CopyDirectory: machine.CopyDirectory, Version: context.Version));
            return new LogServer(store, own, kernelLog);
        });
        // Its end is a failure, unless the service stops. It goes on after that, so it is not itself a work in the background.
        context.RunInBackground(stopping => _running.WaitAsync(stopping));
        if (kernelLog is not null) context.RunInBackground(stopping => WatchAsync(kernelLog, stopping));
        context.Log.Info("The log service started.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _isStopped = true;
        Wake();
        await _running;
        await UseServerAsync(static server =>
        {
            server.End();
            server.Dispose();
            return true;
        });
    }

    public async Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken)
    {
        if (!await UseServerAsync(server => server.AddSource(source, socket))) return;
        context.RunInBackground(stopping => WatchAsync(socket, stopping));
        Wake();
    }

    public async IAsyncEnumerable<LogBoot> ListBootsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using Reader reader = AddReader();
        (long, int)? last = null;
        while (true)
        {
            List<LogBoot> boots = await ReadAsync(store => store.ReadBoots(ref last), cancellationToken);
            if (boots.Count == 0) yield break;
            foreach (LogBoot boot in boots) yield return boot;
        }
    }

    public IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken) => ReadAsync(query, isFollowing: false, cancellationToken);

    public IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken) => ReadAsync(query, isFollowing: true, cancellationToken);

    private async IAsyncEnumerable<LogEntry> ReadAsync(LogQuery query, bool isFollowing, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (query.Count < 1) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The count of the messages has to be at least 1.");
        if (isFollowing && query.Boot != 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Only this boot, which is 0, gets new messages.");
        using Reader reader = AddReader();
        await CatchUpAsync(cancellationToken);

        LogSearch search = await ReadAsync(store => store.BeginSearch(query), cancellationToken);
        while (await ReadAsync(store => store.Search(search), cancellationToken))
        {
        }

        Queue<long> ids = search.TakeIds();
        while (ids.Count > 0)
        {
            foreach (LogEntry entry in await ReadAsync(store => store.ReadEntries(search, ids), cancellationToken)) yield return entry;
        }

        if (!isFollowing) yield break;
        long last = search.LastId;
        _following++;
        Wake();
        try
        {
            await foreach ((_, LogTurn turn) in _turn.WatchAsync(cancellationToken))
            {
                if (turn.LastId == last) continue;
                long before;
                do
                {
                    before = last;
                    foreach (LogEntry entry in await ReadAsync(store => store.ReadNewEntries(search, ref last), cancellationToken)) yield return entry;
                }
                while (last != before);
            }
        }
        finally
        {
            _following--;
        }
    }

    /// <summary>Reads what the sources sent, until System stops the service or is gone. It runs on the loop, and the turns do not.</summary>
    private async Task RunAsync(Func<LogServer> open)
    {
        try
        {
            await UseStoreAsync(() => _server = open());
            while (true)
            {
                long number = ++_turns;
                // At the end, each turn can be the last one.
                bool isEnding = _endAt != long.MaxValue, isComplete = _catchingUp > 0, isFollowed = _following > 0;
                LogTurn turn = await UseServerAsync(server =>
                {
                    server.IsFollowed = isFollowed;
                    return server.Run(commit: isEnding, completeKernel: isComplete);
                });
                _turn.Value = (number, turn);
                if (_isStopped) return;

                long now = Environment.TickCount64;
                bool isTimeOver = now >= _endAt;
                if (isTimeOver || (isEnding && !turn.HasMore && !turn.HasOpenSources))
                {
                    await UseServerAsync(server =>
                    {
                        server.EndWithoutSystem(isTimeOver && (turn.HasMore || turn.HasOpenSources));
                        return true;
                    });
                    return;
                }

                if (turn.HasMore) continue;
                long wakeAt = _endAt == long.MaxValue ? turn.WakeAt : now + EndDelayMs;
                await _wake.WaitAsync(wakeAt == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(wakeAt - now, 0, int.MaxValue));
            }
        }
        finally
        {
            _isStored.Set();
        }
    }

    /// <summary>The service stops, or System is gone: only a stop calls <see cref="StopAsync"/> soon after.</summary>
    private void OnStopping()
    {
        _endAt = Environment.TickCount64 + EndTimeoutMs;
        Wake();
        // Without System, the main method ends when the connections are closed. This thread keeps the process until the last messages are stored.
        new Thread(() => _isStored.Wait(EndTimeoutMs + 50)) { Name = "end of the log" }.Start();
    }

    /// <summary>Begins a turn when something arrives.</summary>
    private async Task WatchAsync(OwnedFd descriptor, CancellationToken cancellationToken)
    {
        try
        {
            using LoopWatch watch = context.Loop.Watch(descriptor);
            EpollEvents events;
            do
            {
                // Only what is new, because the messages stay in the socket until they are stored. The kernel log also reports an error when it has overwritten messages.
                events = await watch.WaitAsync(EpollEvents.In | EpollEvents.RdHup | EpollEvents.EdgeTriggered, cancellationToken);
                Wake();
            }
            while ((events & (EpollEvents.RdHup | EpollEvents.Hup)) == 0);
        }
        catch (ObjectDisposedException)
        {
            // The process ended before, and all its messages are stored.
        }
    }

    /// <summary>From any thread.</summary>
    private void Wake()
    {
        // Two at the same time only cause a turn too many.
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>Waits until everything is read that was written before the call.</summary>
    private async Task CatchUpAsync(CancellationToken cancellationToken)
    {
        // The turn that runs now may already have read the source.
        long first = _turns + 1;
        long end = long.MaxValue;
        _catchingUp++;
        Wake();
        try
        {
            await foreach ((long number, LogTurn turn) in _turn.WatchAsync(cancellationToken))
            {
                if (number < first) continue;
                if (!turn.HasMore || Environment.TickCount64 >= end) return;
                // The copies of the kernel log have an end, and the rest comes after them.
                if (!turn.IsImporting && end == long.MaxValue) end = Environment.TickCount64 + CatchUpTimeoutMs;
            }
        }
        finally
        {
            _catchingUp--;
        }
    }

    /// <summary>Reads something small. Only one client at a time waits for the store, so that new messages wait for at most one.</summary>
    private async Task<T> ReadAsync<T>(Func<LogStore, T> read, CancellationToken cancellationToken)
    {
        await _read.WaitAsync(cancellationToken);
        try
        {
            return await UseServerAsync(server => read(server.Store));
        }
        finally
        {
            _read.Release();
        }
    }

    private Task<T> UseServerAsync<T>(Func<LogServer, T> use) =>
        UseStoreAsync(() => use(_server ?? throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The log could not be opened.")));

    private async Task<T> UseStoreAsync<T>(Func<T> use)
    {
        await _store.WaitAsync();
        try
        {
            return await Task.Run(use);
        }
        finally
        {
            _store.Release();
        }
    }

    private Reader AddReader()
    {
        string client = ServiceCaller.Current.Component;
        int count = _readers.GetValueOrDefault(client);
        if (count == MaxReadersOfClient || _readers.Values.Sum() == MaxReaders) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "Too many streams of the log are open.");
        _readers[client] = count + 1;
        return new Reader(this, client);
    }

    private readonly struct Reader(LogService service, string client) : IDisposable
    {
        public void Dispose()
        {
            if (--service._readers[client] == 0) service._readers.Remove(client);
        }
    }
}

/// <summary>What the machine tells the log service.</summary>
/// <param name="BootId">The identifier that the kernel gave to this boot.</param>
/// <param name="Kernel">The release of the kernel.</param>
/// <param name="CopyDirectory">Where PID 1 keeps the kernel logs of the last boots.</param>
internal sealed record LogMachine(string BootId, string Kernel, string? CopyDirectory)
{
    internal static LogMachine Get()
    {
        string? bootId = Environment.GetEnvironmentVariable(LogService.BootIdEnvironmentVariable);
        if (string.IsNullOrEmpty(bootId)) throw new InvalidOperationException($"System did not set {LogService.BootIdEnvironmentVariable}.");
        return new LogMachine(bootId, LinuxProcess.Uname().ThrowIfError("uname").Release, KernelLogCopyHeader.DirectoryPath);
    }
}
