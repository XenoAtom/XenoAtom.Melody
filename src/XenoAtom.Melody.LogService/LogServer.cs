// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService;

/// <summary>
/// Receives the messages of all sources on one thread, and stores them at most once per second, or at once after an error.
/// </summary>
internal sealed class LogServer : IDisposable
{
    // A source with more to say waits for its next turn.
    internal const int MaxMessagesPerTurn = 256;
    private const int CommitDelayMs = 1000;
    // System waits 3 seconds for an answer.
    private const int AnswerTimeoutMs = 1000;
    private const int StopTimeoutMs = 2000;
    // PID 1 gives the service 2 seconds after the end of System.
    private const int CloseTimeoutMs = 1000;

    private readonly LogStore _store;
    private readonly OwnedFd _control;
    private readonly FdPin _controlPin;
    private readonly OwnedFd? _kernelLog;
    private readonly FdPin? _kernelPin;
    private readonly KernelLogReader _kernelReader = new();
    // The kernel, PID 1, and each System of this boot. They write few messages, but must not push out those of each other.
    private readonly Dictionary<(string Component, int ProcessId), KernelSource> _kernelSources = [];
    private readonly List<Source> _sources = [];
    private readonly byte[] _buffer = new byte[LogServiceProtocol.MaxPacketSize];
    private bool _readKernel;
    private long _lastRead = -1;

    /// <summary>Initializes a server that owns its descriptors but not the store.</summary>
    internal LogServer(LogStore store, OwnedFd control, OwnedFd? kernelLog)
    {
        _store = store;
        _control = control;
        _controlPin = control.Pin();
        _kernelLog = kernelLog;
        if (kernelLog is null) return;
        _kernelPin = kernelLog.Pin();
        _readKernel = true;
    }

    /// <summary>Runs until System stops the service, or is gone.</summary>
    internal void Run()
    {
        long commitAt = long.MaxValue;
        while (true)
        {
            long now = Environment.TickCount64;
            StoreKernel(now);
            // A quiet source need not send another packet just to report what it lost.
            long reportAt = long.MaxValue;
            foreach (Source source in _sources)
            {
                if (source.Lost == 0 && !source.Limit.HasSuppressed) continue;
                if (now >= source.Limit.WindowEnd) ReportLoss(source);
                else reportAt = Math.Min(reportAt, source.Limit.WindowEnd);
            }
            foreach (KernelSource source in _kernelSources.Values)
            {
                if (!source.Limit.HasSuppressed) continue;
                if (now >= source.Limit.WindowEnd) ReportSuppressed(source.Stored, source.Limit.Reset());
                else reportAt = Math.Min(reportAt, source.Limit.WindowEnd);
            }

            _store.FlushIfDue(now);
            if (_store.HasPending && commitAt == long.MaxValue) commitAt = now + CommitDelayMs;
            if (_store.HasPendingError || now >= commitAt)
            {
                _store.Commit();
                commitAt = _store.HasPending ? Environment.TickCount64 + CommitDelayMs : long.MaxValue;
            }

            long wakeAt = Math.Min(Math.Min(_store.FlushAt, _kernelReader.DueAt), Math.Min(reportAt, commitAt));
            Wait(wakeAt == long.MaxValue ? null : TimeSpan.FromMilliseconds(Math.Max(wakeAt - Environment.TickCount64, 0)));
            switch (ReadControl())
            {
                case ControlResult.Stop:
                    Drain(StopTimeoutMs, untilClosed: false);
                    _store.End();
                    return;
                case ControlResult.Closed:
                    // System ended without a stop, and PID 1 ends the other sources. The boot goes on, so it is not marked as ended.
                    Drain(CloseTimeoutMs, untilClosed: true);
                    return;
            }

            ReadSources();
        }
    }

    public void Dispose()
    {
        foreach (Source source in _sources) source.Dispose();
        _kernelPin?.Dispose();
        _kernelLog?.Dispose();
        _controlPin.Dispose();
        _control.Dispose();
    }

    private void Wait(TimeSpan? timeout, bool isStopping = false)
    {
        int count = _sources.Count + 2;
        PollFd[] polled = ArrayPool<PollFd>.Shared.Rent(count);
        // The kernel ignores a negative descriptor. A closed control socket would end each wait at once.
        polled[0] = new PollFd(isStopping ? BorrowedFd.Invalid : _controlPin.Fd, PollEvents.In);
        polled[1] = new PollFd(_readKernel ? _kernelPin!.Fd : BorrowedFd.Invalid, PollEvents.In);
        for (int i = 0; i < _sources.Count; i++) polled[i + 2] = new PollFd(_sources[i].Fd, PollEvents.In);
        _ = Poll.Wait(polled.AsSpan(0, count), timeout);
        ArrayPool<PollFd>.Shared.Return(polled);
    }

    private ControlResult ReadControl()
    {
        while (true)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.RecvMsg(_controlPin.Fd, _buffer, maxFds: 1, MsgFlags.DontWait);
            if (result.IsError) return result.Error == LinuxError.TryAgain || result.Error == LinuxError.Interrupted ? ControlResult.Continue : ControlResult.Closed;
            using UnixRecvResult packet = result.Value;
            ReadOnlySpan<byte> data = _buffer.AsSpan(0, packet.BytesReceived);
            if (data.IsEmpty) return ControlResult.Closed;
            if (data[0] == (byte)LogControl.Stop) return ControlResult.Stop;
            if (LogServiceProtocol.TryDecodeQuery(data, out LogQuery query))
            {
                Answer(query);
            }
            else if (LogServiceProtocol.TryDecodeSource(data, out LogSource source) && packet.ReceivedFds is [var socket])
            {
                _sources.Add(new Source(_store.AddSource(source), new OwnedFd(socket.Detach())));
            }
        }
    }

    // System waits for the answer, so this may wait for System.
    private void Answer(LogQuery query)
    {
        // Right after the start, the kernel log has more than one turn reads.
        long end = Environment.TickCount64 + AnswerTimeoutMs;
        bool more;
        do
        {
            more = ReadSources();
            StoreKernel(Environment.TickCount64);
        }
        while (more && Environment.TickCount64 < end);

        // The last message of PID 1 or System may still get a line, which then becomes a message of its own.
        if (!more) StoreKernel(Environment.TickCount64, all: true);
        foreach (string line in _store.Query(query))
        {
            for (int start = 0; start < line.Length; start += MaxAnswerLength)
            {
                string lineEnd = start + MaxAnswerLength >= line.Length ? "\n" : string.Empty;
                if (!Send(string.Concat(line.AsSpan(start, Math.Min(MaxAnswerLength, line.Length - start)), lineEnd))) return;
            }
        }

        Send(string.Empty);

        bool Send(string text)
        {
            byte[] packet = LogServiceProtocol.EncodeAnswer(query.Id, text);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                LinuxResult<int> sent = UnixSocket.SendMsg(_controlPin.Fd, packet, flags: MsgFlags.DontWait);
                if (sent.IsSuccess) return true;
                if (sent.Error != LinuxError.TryAgain) return false;
                _ = Poll.Wait([new PollFd(_controlPin.Fd, PollEvents.Out)], TimeSpan.FromSeconds(1));
            }

            return false;
        }
    }

    // A UTF-16 character takes at most 3 bytes.
    private const int MaxAnswerLength = LogServiceProtocol.MaxPacketSize / 4;

    // Reads what the sources sent, or with untilClosed also what they still send, and waits for the end of the last message of the kernel log.
    private void Drain(int timeoutMs, bool untilClosed)
    {
        long end = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            bool more = ReadSources();
            long now = Environment.TickCount64;
            StoreKernel(now);
            bool isOpen = untilClosed && _sources.Count > 0;
            if (!more && !isOpen && _kernelReader.DueAt == long.MaxValue) break;
            if (now >= end)
            {
                if (more || isOpen) _store.AddOwn(LogLevel.Warn, "The log service ran out of time while stopping. Unread messages may be lost.");
                break;
            }

            if (!more) Wait(TimeSpan.FromMilliseconds(Math.Max(Math.Min(end, _kernelReader.DueAt) - now, 0)), isStopping: true);
        }

        StoreKernel(Environment.TickCount64, all: true);
        foreach (Source source in _sources) ReportLoss(source);
        foreach (KernelSource source in _kernelSources.Values) ReportSuppressed(source.Stored, source.Limit.Reset());
    }

    /// <returns><see langword="true"/> if a source may have more messages.</returns>
    private bool ReadSources()
    {
        bool more = _readKernel && ReadKernel();
        for (int i = _sources.Count - 1; i >= 0; i--)
        {
            switch (ReadSource(_sources[i]))
            {
                case SourceResult.More:
                    more = true;
                    break;
                case SourceResult.Closed:
                    // Its last messages may have been over the limit.
                    ReportLoss(_sources[i]);
                    _store.RemoveSource(_sources[i].Stored);
                    _sources[i].Dispose();
                    _sources.RemoveAt(i);
                    break;
            }
        }

        return more;
    }

    private SourceResult ReadSource(Source source)
    {
        for (int i = 0; i < MaxMessagesPerTurn; i++)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.RecvMsg(source.Fd, _buffer, maxFds: 0, MsgFlags.DontWait);
            if (result.IsError)
            {
                if (result.Error == LinuxError.TryAgain) return SourceResult.Empty;
                if (result.Error == LinuxError.Interrupted) continue;
                if (result.Error != LinuxError.MessageTooLong && result.Error != LinuxError.BadMessage) return SourceResult.Closed;
                ReportInvalid(source);
                continue;
            }

            int length;
            using (UnixRecvResult packet = result.Value) length = packet.BytesReceived;
            if (length == 0) return SourceResult.Closed;
            ReadOnlySpan<byte> data = _buffer.AsSpan(0, length);
            if (data.Length <= LogServiceProtocol.HeaderSize ||
                LogRecord.Read(data[LogServiceProtocol.HeaderSize..], out LogRecord record, out _) != OperationStatus.Done)
            {
                ReportInvalid(source);
                continue;
            }

            // The loss header comes from the source. It must not bypass the rate limit by creating a row per packet.
            long now = Environment.TickCount64;
            if (source.Lost != 0 && now >= source.Limit.WindowEnd) ReportLoss(source);
            source.Lost += BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (source.Limit.TryTake(now, out int suppressed)) _store.Add(source.Stored, in record);
            ReportSuppressed(source.Stored, suppressed);
        }

        return SourceResult.More;
    }

    private bool ReadKernel()
    {
        for (int i = 0; i < MaxMessagesPerTurn; i++)
        {
            LinuxResult<int> result = LinuxIO.Read(_kernelPin!.Fd, _buffer);
            if (result.IsError)
            {
                if (result.Error == LinuxError.TryAgain) return false;
                // BrokenPipe: the kernel overwrote records before they were read. The next read continues with the oldest one it still has.
                if (result.Error == LinuxError.Interrupted || result.Error == LinuxError.BrokenPipe) continue;
                _readKernel = false;
                _store.AddOwn(LogLevel.Error, $"The kernel log cannot be read: {result.Error}");
                return false;
            }

            if (!KernelRecord.TryParse(_buffer.AsSpan(0, result.Value), out KernelRecord record)) continue;
            // The numbers start at 0 and have no gaps. What the kernel overwrote after it was stored is not lost.
            if (record.Sequence > Math.Max(_lastRead, _store.KernelSequence) + 1) _store.AddOwn(LogLevel.Warn, LogStore.OverwrittenText);
            _lastRead = record.Sequence;
            if (record.Sequence > _store.KernelSequence) _kernelReader.Add(in record, Environment.TickCount64);
        }

        return true;
    }

    private void StoreKernel(long now, bool all = false)
    {
        IReadOnlyList<KernelMessage> messages = _kernelReader.Take(now, all, out long sequence);
        if (messages.Count == 0) return;
        var accepted = new List<(StoredSource, KernelMessage)>(messages.Count);
        foreach (KernelMessage message in messages)
        {
            if (!_kernelSources.TryGetValue((message.Component, message.ProcessId), out KernelSource? source))
            {
                source = new KernelSource(_store.AddSource(LogStore.GetKernelSource(message)));
                _kernelSources.Add((message.Component, message.ProcessId), source);
            }

            if (source.Limit.TryTake(now, out int suppressed)) accepted.Add((source.Stored, message));
            ReportSuppressed(source.Stored, suppressed);
        }

        _store.AddKernel(accepted, DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64), sequence);
    }

    // Once per source: one that sends nothing else must not fill the log.
    private void ReportInvalid(Source source)
    {
        if (source.InvalidReported) return;
        source.InvalidReported = true;
        AddNote(source.Stored, "The source sent a message that is not valid. More of them are ignored.");
    }

    private void ReportLoss(Source source)
    {
        ReportSuppressed(source.Stored, source.Limit.Reset());
        if (source.Lost == 0) return;
        AddNote(source.Stored, string.Create(CultureInfo.InvariantCulture, $"{source.Lost} messages were lost: the log service was too slow or not running."));
        source.Lost = 0;
    }

    private void ReportSuppressed(StoredSource source, int count)
    {
        if (count > 0) AddNote(source, string.Create(CultureInfo.InvariantCulture, $"{count} messages were left out: more than {RateLimit.MaxMessages} in {RateLimit.WindowMs / 1000} seconds."));
    }

    private void AddNote(StoredSource source, string text) =>
        _store.AddOwn(LogLevel.Warn, $"{source.Source.Component} ({source.Source.ProcessId.ToString(CultureInfo.InvariantCulture)}): {text}");

    private enum ControlResult
    {
        Continue,
        Stop,
        Closed,
    }

    private enum SourceResult
    {
        Empty,
        More,
        Closed,
    }

    private sealed class KernelSource(StoredSource stored)
    {
        internal StoredSource Stored { get; } = stored;

        internal RateLimit Limit { get; } = new();
    }

    private sealed class Source(StoredSource stored, OwnedFd socket) : IDisposable
    {
        private readonly FdPin _pin = socket.Pin();

        internal StoredSource Stored { get; } = stored;

        internal BorrowedFd Fd => _pin.Fd;

        internal RateLimit Limit { get; } = new();

        internal bool InvalidReported { get; set; }

        internal long Lost { get; set; }

        public void Dispose()
        {
            _pin.Dispose();
            socket.Dispose();
        }
    }
}

/// <summary>Limits the messages of one source, so that it cannot push those of the others out of the store.</summary>
internal sealed class RateLimit
{
    /// <summary>The limit of journald.</summary>
    internal const int MaxMessages = 10_000;
    internal const int WindowMs = 30_000;

    private int _count;

    internal long WindowEnd { get; private set; }

    internal bool HasSuppressed => _count > MaxMessages;

    /// <summary>Counts a message.</summary>
    /// <param name="suppressed">How many were refused in the window that just ended.</param>
    /// <returns><see langword="false"/> if the message is over the limit.</returns>
    internal bool TryTake(out int suppressed) => TryTake(Environment.TickCount64, out suppressed);

    internal bool TryTake(long now, out int suppressed)
    {
        suppressed = 0;
        if (now >= WindowEnd)
        {
            suppressed = Reset();
            WindowEnd = now + WindowMs;
        }

        return ++_count <= MaxMessages;
    }

    /// <summary>Starts again.</summary>
    /// <returns>How many messages were refused.</returns>
    internal int Reset()
    {
        int suppressed = Math.Max(_count - MaxMessages, 0);
        _count = 0;
        return suppressed;
    }
}
