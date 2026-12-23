// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// Receives the crashes of all processes from the kernel, and keeps a report of each one. System creates the socket and names it to the kernel, so a crash waits there while the service starts again.
/// </summary>
/// <remarks>
/// The loop only accepts connections and answers clients. A crash is received on a thread of its own, and everything that waits for the disk runs on other threads too.
/// </remarks>
[MelodyService("melody.crash", Start = ServiceStart.Boot)]
[UseStateDirectory]
[UseKernelRight(KernelRight.ReceiveCrashDumps)]
[UseKernelRight(KernelRight.ReadKernelCrashes)]
[ServiceLimits(MemoryMiB = 96)]
internal sealed class CrashService(ServiceContext context) : ICrash, IServiceStart, IServiceStop
{
    /// <summary>The most reports that clients read at the same time.</summary>
    internal const int MaxReaders = 32;

    /// <summary>The most bytes of a part of a report in JSON.</summary>
    internal const int MaxPartBytes = 16 * 1024;

    /// <summary>How often a report is written again that waits for the disk.</summary>
    internal static readonly TimeSpan RetryTime = TimeSpan.FromMinutes(1);

    // System kills a service 4.5 seconds after it has asked it to stop.
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(4);

    // After an error that can pass, such as too many open files.
    private static readonly TimeSpan s_acceptPause = TimeSpan.FromMilliseconds(500);

    private readonly CrashStore _store = new(context.StateDirectory);
    private readonly CrashRateLimit _limit = new();
    private readonly HashSet<Task> _receiving = [];
    private readonly SemaphoreSlim _free = new(CrashReceiver.MaxCount);
    private KernelCrashes? _kernel;
    private Task _loaded = Task.CompletedTask;
    private int _readers;

    /// <summary>Gets what the machine tells the service. A test replaces it.</summary>
    internal CrashMachine Machine { get => field ??= CrashMachine.Get(); init; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // First the crashes that wait. They do not need the disk to be received.
        var receiver = new CrashReceiver(Machine, _store, _limit, context.Time);
        if (context.TakeDescriptor("coredump-socket") is { } listener) context.RunInBackground(stopping => AcceptAsync(listener, receiver, stopping));
        else context.Log.Warn("System gave no coredump socket, so the service does not receive crashes.");

        var kernel = _kernel = new KernelCrashes(Machine.PstoreDirectory, _store);
        _loaded = Task.Run(() =>
        {
            TrySynchronize();
            kernel.Read();
        }, CancellationToken.None);
        context.RunInBackground(RetryAsync);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Nobody accepts anymore. The next crashes wait for the next process of the service.
        try
        {
            await Task.WhenAll([_loaded, .. _receiving]).WaitAsync(s_stopTimeout, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            context.Log.Warn("A crash report is not stored at the end of the service.");
        }

        if (_store.HasUnsaved) await Task.Run(TrySynchronize, CancellationToken.None);
    }

    public async Task<CrashInfo[]> ListAsync(CancellationToken cancellationToken)
    {
        await _loaded.WaitAsync(cancellationToken);
        return _store.Crashes.Value;
    }

    public async IAsyncEnumerable<CrashInfo[]> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await _loaded.WaitAsync(cancellationToken);
        await foreach (CrashInfo[] crashes in _store.Crashes.WatchAsync(cancellationToken)) yield return crashes;
    }

    public async IAsyncEnumerable<string> ReadReportAsync(string id, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await _loaded.WaitAsync(cancellationToken);
        if (_readers == MaxReaders) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "Too many crash reports are being read.");
        _readers++;
        try
        {
            string text = await Task.Run(() => _store.ReadReport(id), cancellationToken) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "There is no such crash report.");
            for (int start = 0; start < text.Length;)
            {
                int length = JsonTextLimit.GetFittingLength(text.AsSpan(start), MaxPartBytes);
                yield return text.Substring(start, length);
                start += length;
            }
        }
        finally
        {
            _readers--;
        }
    }

    public async Task AddFileAsync(CrashFile kind, string component, int processId, OwnedFd file, CancellationToken cancellationToken)
    {
        using (file)
        {
            if (kind is not (CrashFile.RuntimeReport or CrashFile.CoreDump)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{kind}' is not a file of a crash.");
            await AddAsync(component, processId, () => AddFile(kind, component, processId, file), cancellationToken);
        }
    }

    public async Task AddExitAsync(string component, int processId, int signal, DateTimeOffset time, CancellationToken cancellationToken)
    {
        if (signal is < 1 or > 64) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"{signal} is not a signal.");
        await AddAsync(component, processId, () => AddExit(component, processId, signal, time), cancellationToken);
    }

    public async Task BootConfirmedAsync(CancellationToken cancellationToken)
    {
        await _loaded.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(_kernel!.Confirm, CancellationToken.None);
        }
        catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, exception.Message, exception);
        }
    }

    /// <summary>Stores what System tells of a crashed process.</summary>
    /// <param name="component">The component, which is checked here.</param>
    /// <param name="processId">The process, which is checked here.</param>
    /// <param name="add">Stores it. It does not run on the loop.</param>
    /// <param name="cancellationToken">Cancels the call, as long as nothing was stored.</param>
    private async Task AddAsync(string component, int processId, Action add, CancellationToken cancellationToken)
    {
        if (!CapabilityGrant.IsValidComponentId(component)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The component has no valid name.");
        if (processId <= 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The id of the process has to be positive.");

        // The disk can have the other part of the crash.
        await _loaded.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(add, CancellationToken.None);
        }
        catch (InvalidDataException exception)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, exception.Message, exception);
        }
        catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, exception.Message, exception);
        }
    }

    /// <summary>Accepts the connections of the kernel. Each one is a process that waits.</summary>
    private async Task AcceptAsync(OwnedFd listener, CrashReceiver receiver, CancellationToken cancellationToken)
    {
        using (listener)
        using (LoopWatch watch = context.Loop.Watch(listener))
        {
            bool isStuck = false;
            while (true)
            {
                await watch.WaitAsync(EpollEvents.In, cancellationToken);

                // Without a free thread, the next process waits in the queue of the socket. But when the disk does not answer at all, nobody may wait for it.
                bool isFree = await _free.WaitAsync(isStuck ? TimeSpan.Zero : CrashReceiver.ReleaseTimeout, cancellationToken);
                isStuck = !isFree;
                OwnedFd? connection = null;
                try
                {
                    connection = Accept(listener);
                }
                catch (LinuxException exception) when (exception.Error == LinuxError.TooManyOpenFiles || exception.Error == LinuxError.FileTableOverflow || exception.Error == LinuxError.OutOfMemory || exception.Error == LinuxError.NoBufferSpace)
                {
                    context.Log.Error($"A crash waits: {exception.Message}");
                    await Task.Delay(s_acceptPause, context.Time, cancellationToken);
                }

                if (connection is not null && isFree)
                {
                    Task receiving = receiver.Start(connection);
                    _receiving.Add(receiving);
                    _ = ForgetAsync(receiving);
                    continue;
                }

                if (isFree) _free.Release();
                if (connection is null) continue;
                connection.Dispose();
                context.Log.Error("A crash gets no report, because the earlier ones are not stored yet.");
            }
        }
    }

    private async Task ForgetAsync(Task receiving)
    {
        await receiving;
        _receiving.Remove(receiving);
        _free.Release();
    }

    /// <summary>Accepts a connection, if one is there.</summary>
    private static OwnedFd? Accept(OwnedFd listener)
    {
        using FdLease lease = listener.Borrow();
        LinuxResult<OwnedFd> accepted = UnixSocket.Accept4(lease.Fd, SocketType.CloExec | SocketType.NonBlocking);
        return accepted.IsError && (accepted.Error == LinuxError.TryAgain || accepted.Error == LinuxError.Interrupted) ? null : accepted.ThrowIfError("accept a crash");
    }

    /// <summary>Writes the reports again that could not be written.</summary>
    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(RetryTime, context.Time, cancellationToken);
            if (_store.HasUnsaved) await Task.Run(TrySynchronize, CancellationToken.None);
        }
    }

    private void TrySynchronize()
    {
        try
        {
            _store.Synchronize();
        }
        catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
        {
            context.Log.Error($"The crash reports on the disk cannot be used: {exception.Message}");
        }
    }

    /// <summary>Reads the file of a crashed process and stores what it tells. Not on the loop.</summary>
    private void AddFile(CrashFile kind, string component, int processId, OwnedFd file)
    {
        (Stream content, DateTimeOffset time) = Machine.OpenFile(file);
        using (content)
        {
            if (kind == CrashFile.CoreDump)
            {
                // Only these files are on the disk, so an earlier boot can have left them.
                (time, TimeSpan? uptime) = Locate(time);
                CrashReport report = ReadDump(content, component, processId, time, uptime);
                _store.Add(CrashReceiver.CreateRecord(report, uptime is null ? Guid.Empty : Machine.BootId), report.Format(), keepUnsaved: false, allow: null, out bool isKnown);
                if (!isKnown) context.Log.Error(report.Summarize());
                return;
            }

            (time, _) = Locate(time);

            byte[] buffer = new byte[RuntimeReport.MaxBytes + 1];
            RuntimeReport runtime = RuntimeReport.Parse(buffer.AsSpan(0, content.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)));
            var record = new CrashRecord(time, Machine.BootId, component, processId, runtime.Signal, CrashParts.Runtime, runtime.Exception, runtime.Method);
            if (AddCounted(record, runtime.Format(component, processId, time)) is { } crash)
                context.Log.Error($"Component '{component}' crashed (pid={processId}): {crash.Exception ?? crash.Signal} in {crash.Method ?? "unknown code"}. Report: {crash.Id}");
        }
    }

    /// <summary>Stores the crash of a process, unless there is a report of it. Not on the loop.</summary>
    private void AddExit(string component, int processId, int signal, DateTimeOffset time)
    {
        (time, TimeSpan? uptime) = Locate(time);
        var report = new CrashReport
        {
            Component = component,
            GenerationId = Machine.GenerationId,
            Pid = processId,
            Signal = signal,
            Time = time,
            Uptime = uptime,
            Incomplete = "the process has left no file, and nobody could receive its dump",
        };
        if (AddCounted(CrashReceiver.CreateRecord(report, Machine.BootId) with { Parts = CrashParts.Exit }, report.Format()) is { } crash)
            context.Log.Error($"{report.Summarize()} Report: {crash.Id}");
    }

    /// <summary>Stores a crash that is new, or the other part of one that has counted.</summary>
    /// <returns>The crash, or <see langword="null"/> when the store has this already.</returns>
    private CrashInfo? AddCounted(CrashRecord record, string text)
    {
        CrashInfo crash = _store.Add(record, text, keepUnsaved: false, () => _limit.TryCount(record.Component, CrashReceiver.GetMilliseconds(context.Time)), out bool isKnown)
            ?? throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"'{record.Component}' crashes too often, so this crash gets no report.");
        return isKnown ? null : crash;
    }

    /// <summary>Finds a time in this boot.</summary>
    /// <returns>The time, which is never in the future, and how long after the boot it was. That is <see langword="null"/> for an earlier boot, and for a time from before somebody set the clock.</returns>
    private (DateTimeOffset Time, TimeSpan? Uptime) Locate(DateTimeOffset time)
    {
        DateTimeOffset now = context.Time.GetUtcNow(), start = now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (time > now) time = now;
        return (time, time >= start ? time - start : null);
    }

    private CrashReport ReadDump(Stream content, string component, int processId, DateTimeOffset time, TimeSpan? uptime)
    {
        // The signal is in the dump, and not in the message as for the socket.
        var notes = new CrashReport { Pid = processId, Signal = 0, Time = time };
        CrashReceiver.ReadNotes(notes, content);
        return new CrashReport
        {
            Component = component,
            GenerationId = uptime is null ? null : Machine.GenerationId,
            Pid = processId,
            Uid = notes.Core?.Uid,
            Signal = notes.Core?.Signal?.SignalNumber ?? 0,
            SignalCode = notes.Core?.Signal?.Code ?? 0,
            Time = time,
            Uptime = uptime,
            Name = notes.Name,
            CommandLine = notes.CommandLine,
            Threads = notes.Threads,
            Core = notes.Core,
            Incomplete = notes.Incomplete,
        };
    }
}
