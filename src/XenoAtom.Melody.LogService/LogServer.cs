// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Diagnostics;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService;

/// <summary>What a turn of the <see cref="LogServer"/> has left to do.</summary>
/// <param name="HasMore">Something may still wait that this turn has not read.</param>
/// <param name="IsImporting">Copies of the kernel log are not stored yet.</param>
/// <param name="HasOpenSources">A process can still send messages.</param>
/// <param name="WakeAt">When the next turn has something to do even if nothing arrives, on the clock of <see cref="Environment.TickCount64"/>.</param>
/// <param name="LastId">The last message that is stored for good.</param>
internal readonly record struct LogTurn(bool HasMore, bool IsImporting, bool HasOpenSources, long WakeAt, long LastId);

/// <summary>
/// Reads the messages of all sources in turns, and stores them at most once per second, or at once after an error or a few hundred messages. It never waits for a source. Any thread can use it,
/// but only one at a time.
/// </summary>
/// <remarks>
/// A message stays in the socket of its source until it is stored: a turn only peeks at the packets, and removes them after the commit. So a process that ends at any point leaves them to the next
/// one, which at most stores some of them again.
/// </remarks>
internal sealed class LogServer : IDisposable
{
    /// <summary>A source with more to say waits for its next turn, and a commit first removes these messages from its socket.</summary>
    internal const int MaxMessagesPerTurn = 256;
    // Messages can be much longer than usual. A socket has space for at least 200 KiB.
    private const int MaxBytesPerTurn = 128 * 1024;
    private const int CommitDelayMs = 1000;
    private const int EndTimeoutMs = 1000;
    private const PollEvents ReadHangUp = (PollEvents)0x2000; // POLLRDHUP

    private readonly LogStore _store;
    private readonly OwnLogWriter _own;
    private readonly Source _ownSource;
    private readonly OwnedFd? _kernelLog;
    private readonly FdPin? _kernelPin;
    private readonly KernelLogReader _kernelReader = new();
    // The kernel, PID 1, and each System of this boot. They write few messages, but must not push out those of each other.
    private readonly Dictionary<(string Component, int ProcessId), Source> _kernelSources = [];
    private readonly List<SocketSource> _sources = [];
    private readonly byte[] _buffer = new byte[LogServiceProtocol.MaxPacketSize];
    private bool _readKernel;
    private long _lastRead = -1;
    private long _commitAt = long.MaxValue;

    /// <summary>Initializes a server that owns the store and the kernel log.</summary>
    /// <param name="store">The store.</param>
    /// <param name="own">The messages of the log service itself.</param>
    /// <param name="kernelLog">The kernel log, or <see langword="null"/>.</param>
    internal LogServer(LogStore store, OwnLogWriter own, OwnedFd? kernelLog)
    {
        _store = store;
        _own = own;
        _ownSource = new Source(store.Self);
        _kernelLog = kernelLog;
        if (kernelLog is null) return;
        _kernelPin = kernelLog.Pin();
        _readKernel = true;
        // The process before may have read messages that it did not store. This fails if it is no kernel log, in a test.
        _ = LinuxIO.LSeek(_kernelPin.Fd, 0, SeekWhence.Set);
    }

    internal LogStore Store => _store;

    /// <summary>Adds a source, and takes over its socket.</summary>
    /// <returns><see langword="false"/> if it has this socket already. The new copy is then closed.</returns>
    /// <exception cref="JsonRpcException">It is not a socket that keeps the limits of packets.</exception>
    internal bool AddSource(LogSource source, OwnedFd socket)
    {
        FdPin pin = socket.Pin();
        try
        {
            LinuxResult<SocketType> type = UnixSocket.GetSocketType(pin.Fd);
            if (type.IsError || type.Value != SocketType.SeqPacket) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The source needs a SOCK_SEQPACKET socket.");
            ulong cookie = UnixSocket.GetCookie(pin.Fd).ThrowIfError("SO_COOKIE");
            // Two readers of one socket would remove the packets of each other.
            if (!_sources.Exists(other => other.Cookie == cookie))
            {
                // The process before has left its place, behind messages that it may not have stored.
                UnixSocket.SetPeekOffset(pin.Fd, 0).ThrowIfError("SO_PEEK_OFF");
                // Descriptors would only take space. A kernel that cannot refuse them closes them with their packet.
                _ = UnixSocket.SetPassRights(pin.Fd, false);
                _sources.Add(new SocketSource(_store.AddSource(source), cookie, socket, pin));
                return true;
            }
        }
        catch
        {
            pin.Dispose();
            socket.Dispose();
            throw;
        }

        pin.Dispose();
        socket.Dispose();
        return false;
    }

    /// <summary>Reads a part of what waits, and commits when it is time.</summary>
    /// <param name="commit">Commits now.</param>
    /// <param name="completeKernel">Does not wait for more lines of the last message of the kernel log, when nothing else waits. A line that still comes becomes a message of its own.</param>
    internal LogTurn Run(bool commit, bool completeKernel)
    {
        bool more = Read();
        long now = Environment.TickCount64;
        StoreKernel(now, all: completeKernel && !more);
        long reportAt = ReportLosses(now);
        _store.FlushIfDue(now);

        bool isWaiting = _store.HasPending, isFull = false;
        foreach (SocketSource source in _sources)
        {
            isWaiting |= source.HasPeeked;
            isFull |= source.Peeked >= MaxMessagesPerTurn || source.PeekedBytes >= MaxBytesPerTurn;
        }

        if (!isWaiting) _commitAt = long.MaxValue;
        else if (_commitAt == long.MaxValue) _commitAt = now + CommitDelayMs;
        if (commit || isFull || _store.HasPendingError || now >= _commitAt) Commit();
        RemoveClosedSources();
        return new LogTurn(more, _store.HasImports, _sources.Count > 0, Math.Min(Math.Min(_store.FlushAt, _kernelReader.DueAt), Math.Min(reportAt, _commitAt)), _store.LastId);
    }

    /// <summary>Stores what all sources have sent, for at most one second, and marks the boot as ended as it should.</summary>
    internal void End()
    {
        long end = Environment.TickCount64 + EndTimeoutMs;
        while (true)
        {
            LogTurn turn = Run(commit: true, completeKernel: false);
            long now = Environment.TickCount64;
            if (!turn.HasMore && _kernelReader.DueAt == long.MaxValue) break;
            if (now >= end)
            {
                if (turn.HasMore) AddTimeOver();
                break;
            }

#pragma warning disable MEL003 // It does not run on the loop.
            if (!turn.HasMore) Thread.Sleep((int)Math.Clamp(Math.Min(end, _kernelReader.DueAt) - now, 1, EndTimeoutMs));
#pragma warning restore MEL003
        }

        Finish();
        _store.End();
    }

    /// <summary>Stores what is left when System is gone. The boot goes on, so it is not marked as ended.</summary>
    /// <param name="isTimeOver">Sources can still have messages.</param>
    internal void EndWithoutSystem(bool isTimeOver)
    {
        if (isTimeOver) AddTimeOver();
        Finish();
    }

    public void Dispose()
    {
        foreach (SocketSource source in _sources) source.Dispose();
        _sources.Clear();
        _kernelPin?.Dispose();
        _kernelLog?.Dispose();
        _store.Dispose();
    }

    private void AddTimeOver() => _store.AddOwn(LogLevel.Warn, "The log service ran out of time while stopping. Unread messages may be lost.");

    private void Finish()
    {
        StoreKernel(Environment.TickCount64, all: true);
        ReportLoss(_ownSource);
        foreach (SocketSource source in _sources) ReportLoss(source);
        foreach (Source source in _kernelSources.Values) ReportLoss(source);
        Commit();
    }

    private void Commit()
    {
        _store.Commit();
        // Also after a failure: the store has counted what it could not write. A socket that nobody empties would lose the next messages without an end.
        foreach (SocketSource source in _sources) source.RemovePeeked();
        _commitAt = _store.HasPending ? Environment.TickCount64 + CommitDelayMs : long.MaxValue;
    }

    private void RemoveClosedSources()
    {
        for (int i = _sources.Count - 1; i >= 0; i--)
        {
            SocketSource source = _sources[i];
            if (!source.IsClosed || source.HasPeeked) continue;
            _store.RemoveSource(source.Stored);
            source.Dispose();
            _sources.RemoveAt(i);
        }
    }

    /// <returns><see langword="true"/> if something may have more messages.</returns>
    private bool Read()
    {
        // The store only has one number for all it has of the kernel log, so the copies come first.
        bool more = _store.HasImports;
        if (more) _store.ImportNext();
        else more = _readKernel && ReadKernel();

        more |= ReadOwn();
        foreach (SocketSource source in _sources) more |= ReadSource(source);
        return more;
    }

    private bool ReadSource(SocketSource source)
    {
        if (source.IsClosed) return false;
        for (int i = 0, bytes = 0; i < MaxMessagesPerTurn && bytes < MaxBytesPerTurn; i++)
        {
            LinuxResult<int> result = UnixSocket.PeekPacket(source.Fd, _buffer);
            if (result.IsError)
            {
                if (result.Error == LinuxError.TryAgain) return false;
                // A peer that ends with unread packets of its own resets the connection. The error comes once, before the packets.
                if (result.Error == LinuxError.Interrupted || result.Error == LinuxError.ConnectionReset) continue;
                AddNote(source.Stored, $"The messages of the source cannot be read: {result.Error}");
                Close(source);
                return false;
            }

            int length = result.Value;
            if (length == 0 && source.IsAtEnd())
            {
                Close(source);
                return false;
            }

            source.OnPeeked(length);
            bytes += length;
            if (length <= _buffer.Length)
            {
                AddPacket(source, _buffer.AsSpan(0, length));
                continue;
            }

            // Otherwise, the next peek gives the rest of this packet.
            _ = UnixSocket.SetPeekOffset(source.Fd, source.PeekedBytes);
            ReportInvalid(source);
        }

        return true;
    }

    private void Close(SocketSource source)
    {
        source.IsClosed = true;
        // Its last messages may have been over the limit.
        ReportLoss(source);
    }

    private bool ReadOwn()
    {
        for (int i = 0; i < MaxMessagesPerTurn; i++)
        {
            if (!_own.TryTake(out byte[]? packet)) return false;
            AddPacket(_ownSource, packet);
        }

        return true;
    }

    private void AddPacket(Source source, ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= LogServiceProtocol.HeaderSize || LogRecord.Read(packet[LogServiceProtocol.HeaderSize..], out LogRecord record, out _) != OperationStatus.Done)
        {
            ReportInvalid(source);
            return;
        }

        // The loss header comes from the source. It must not bypass the rate limit by creating a row per packet.
        long now = Environment.TickCount64;
        if (source.Lost != 0 && now >= source.Limit.WindowEnd) ReportLoss(source);
        source.Lost += BinaryPrimitives.ReadUInt32LittleEndian(packet);
        if (source.Limit.TryTake(now, out int suppressed)) _store.Add(source.Stored, in record);
        ReportSuppressed(source.Stored, suppressed);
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

            if (result.Value == 0)
            {
                // Only what a test uses as the kernel log has an end.
                _readKernel = false;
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

    private void StoreKernel(long now, bool all)
    {
        IReadOnlyList<KernelMessage> messages = _kernelReader.Take(now, all, out long sequence);
        if (messages.Count == 0) return;
        var accepted = new List<(StoredSource, KernelMessage)>(messages.Count);
        foreach (KernelMessage message in messages)
        {
            if (!_kernelSources.TryGetValue((message.Component, message.ProcessId), out Source? source))
            {
                source = new Source(_store.AddSource(LogStore.GetKernelSource(message)));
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

    /// <summary>Reports the losses whose time has come. A quiet source need not send another packet for that.</summary>
    /// <returns>When the next ones are due.</returns>
    private long ReportLosses(long now)
    {
        long next = ReportLossIfDue(_ownSource, now);
        foreach (SocketSource source in _sources) next = Math.Min(next, ReportLossIfDue(source, now));
        foreach (Source source in _kernelSources.Values) next = Math.Min(next, ReportLossIfDue(source, now));
        return next;
    }

    private long ReportLossIfDue(Source source, long now)
    {
        if (source.Lost == 0 && !source.Limit.HasSuppressed) return long.MaxValue;
        if (now < source.Limit.WindowEnd) return source.Limit.WindowEnd;
        ReportLoss(source);
        return long.MaxValue;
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

    private class Source(StoredSource stored)
    {
        internal StoredSource Stored { get; } = stored;

        internal RateLimit Limit { get; } = new();

        internal bool InvalidReported { get; set; }

        internal long Lost { get; set; }
    }

    private sealed class SocketSource(StoredSource stored, ulong cookie, OwnedFd socket, FdPin pin) : Source(stored), IDisposable
    {
        // A socket cannot hold so many.
        private const int MaxEmptyPackets = 10_000;

        /// <summary>Packets without content, which are not in <see cref="Peeked"/>.</summary>
        private int _empty;

        internal ulong Cookie { get; } = cookie;

        internal BorrowedFd Fd => pin.Fd;

        /// <summary>The process has closed its end, and all packets were read.</summary>
        internal bool IsClosed { get; set; }

        /// <summary>How many packets are read but still in the socket.</summary>
        internal int Peeked { get; private set; }

        /// <summary>The length of these packets.</summary>
        internal int PeekedBytes { get; private set; }

        internal bool HasPeeked => Peeked > 0 || _empty > 0;

        internal void OnPeeked(int length)
        {
            if (length == 0) _empty++;
            else Peeked++;
            PeekedBytes += length;
        }

        internal void RemovePeeked()
        {
            while (HasPeeked)
            {
                LinuxResult<int> result = UnixSocket.RemovePacket(Fd);
                if (result.IsError)
                {
                    if (result.Error == LinuxError.Interrupted) continue;
                    break;
                }

                // The process before may also have peeked at empty packets. The kernel does not show those again, but they are still there.
                if (result.Value > 0) Peeked--;
                else if (--_empty < -MaxEmptyPackets) break;
            }

            Peeked = PeekedBytes = _empty = 0;
        }

        /// <summary>The kernel gives a length of 0 for an empty packet and for the end.</summary>
        internal bool IsAtEnd()
        {
            Span<PollFd> state = [new PollFd(Fd, ReadHangUp)];
            if (Poll.Wait(state, TimeSpan.Zero).IsError || (state[0].ReturnedEvents & (ReadHangUp | PollEvents.HangUp)) == 0) return false;
            LinuxResult<int> waiting = UnixSocket.GetWaitingBytes(Fd);
            return waiting.IsError || waiting.Value <= PeekedBytes;
        }

        public void Dispose()
        {
            pin.Dispose();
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
