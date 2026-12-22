// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using XenoAtom.Logging;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>A record of the kernel log, as <c>/dev/kmsg</c> gives it, with its text decoded.</summary>
/// <param name="Sequence">The number of the record. It never decreases within a boot.</param>
/// <param name="Facility">0 for the kernel itself. The kernel gives another one to what a process writes.</param>
/// <param name="Level">The level.</param>
/// <param name="Time">The time since the start of the boot.</param>
/// <param name="Text">The text, without the lines that describe the device.</param>
internal readonly record struct KernelRecord(long Sequence, int Facility, LogLevel Level, TimeSpan Time, string Text)
{
    // 1000 years. A longer time is damaged, and too large for a date.
    private const long MaxMicroseconds = 365_250L * 24 * 60 * 60 * 1_000_000;

    /// <summary>
    /// Parses <c>priority,sequence,microseconds,flags[,...];text</c>. Lines after the first describe the device and are left out.
    /// </summary>
    /// <returns><see langword="false"/> for a record that is not valid.</returns>
    internal static bool TryParse(ReadOnlySpan<byte> data, out KernelRecord record)
    {
        record = default;
        int separator = data.IndexOf((byte)';');
        if (separator < 0) return false;
        ReadOnlySpan<byte> prefix = data[..separator];
        if (!TryReadNumber(ref prefix, out long priority) || !TryReadNumber(ref prefix, out long sequence) || !TryReadNumber(ref prefix, out long microseconds)) return false;
        if (priority is < 0 or > int.MaxValue || sequence < 0 || microseconds is < 0 or > MaxMicroseconds) return false;

        ReadOnlySpan<byte> text = data[(separator + 1)..];
        int end = text.IndexOf((byte)'\n');
        if (end >= 0) text = text[..end];
        // The facility is above the 3 bits of the level.
        LogLevel level = (priority & 7) switch
        {
            <= 2 => LogLevel.Fatal,
            3 => LogLevel.Error,
            4 => LogLevel.Warn,
            <= 6 => LogLevel.Info,
            _ => LogLevel.Debug,
        };
        record = new KernelRecord(sequence, (int)(priority >> 3), level, TimeSpan.FromMicroseconds(microseconds), Decode(text));
        return true;
    }

    /// <summary>Reads only the number of a record.</summary>
    internal static bool TryReadSequence(ReadOnlySpan<byte> data, out long sequence)
    {
        sequence = 0;
        return TryReadNumber(ref data, out _) && TryReadNumber(ref data, out sequence) && sequence >= 0;
    }

    // The device shows each byte below 0x20 or above 0x7e, and the backslash, as \xNN.
    private static string Decode(ReadOnlySpan<byte> text)
    {
        if (!text.Contains((byte)'\\')) return Encoding.UTF8.GetString(text);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(text.Length);
        int length = 0;
        for (int i = 0; i < text.Length; i++)
        {
            byte value = text[i];
            if (value == (byte)'\\' && text.Length - i >= 4 && text[i + 1] == (byte)'x' &&
                Utf8Parser.TryParse(text.Slice(i + 2, 2), out byte escaped, out int read, 'x') && read == 2)
            {
                value = escaped;
                i += 3;
            }

            buffer[length++] = value;
        }

        string decoded = Encoding.UTF8.GetString(buffer, 0, length);
        ArrayPool<byte>.Shared.Return(buffer);
        return decoded;
    }

    private static bool TryReadNumber(ref ReadOnlySpan<byte> data, out long value)
    {
        if (!Utf8Parser.TryParse(data, out value, out int length)) return false;
        data = length < data.Length && data[length] == (byte)',' ? data[(length + 1)..] : [];
        return true;
    }
}

/// <summary>A message of the kernel log: one record of the kernel, or all the lines of one message of PID 1 or System.</summary>
internal sealed class KernelMessage
{
    internal const string KernelComponent = "kernel";
    internal const string InitComponent = "melody.init";
    internal const string SystemComponent = "melody.system";

    // Keep each continuation's sequence: the database can reopen after these records were joined, revealing that a prefix
    // was already committed by an earlier service. The remaining lines must then be stored without repeating that prefix.
    private List<KernelRecord>? _lines;

    internal KernelMessage(string component, int processId, in KernelRecord record, string logger, int? eventId, string text)
    {
        Component = component;
        ProcessId = processId;
        Level = record.Level;
        Time = record.Time;
        Logger = logger;
        EventId = eventId;
        Text = text;
        FirstSequence = LastSequence = record.Sequence;
    }

    /// <summary>Gets the component: the kernel, PID 1 or System.</summary>
    internal string Component { get; }

    /// <summary>Gets the process, or 0 for the kernel.</summary>
    internal int ProcessId { get; }

    internal LogLevel Level { get; }

    /// <summary>Gets the time since the start of the boot.</summary>
    internal TimeSpan Time { get; }

    /// <summary>Gets the name of the logger. It is empty for the kernel.</summary>
    internal string Logger { get; }

    internal int? EventId { get; }

    internal string Text { get; }

    /// <summary>Gets the lines after the first, which are those of an exception, or the rest of a long text.</summary>
    internal string? Exception => _lines is null ? null : string.Join('\n', _lines.Select(static line => line.Text));

    /// <summary>Gets the number of the first record.</summary>
    internal long FirstSequence { get; }

    /// <summary>Gets the number of the last record.</summary>
    internal long LastSequence { get; private set; }

    /// <summary>Gets or sets when the last line was read, or <see langword="null"/> once no other line can follow.</summary>
    internal long? OpenSince { get; set; }

    internal void AddLine(in KernelRecord record, string line)
    {
        (_lines ??= []).Add(record with { Text = line });
        LastSequence = record.Sequence;
    }

    /// <summary>
    /// Gets the part after a committed sequence, or <see langword="null"/> when every line is already stored. If the first line
    /// was committed, the first remaining continuation becomes a message of its own, just as when reading after that sequence.
    /// </summary>
    internal KernelMessage? After(long sequence)
    {
        if (LastSequence <= sequence) return null;
        if (FirstSequence > sequence) return this;

        KernelMessage? remaining = null;
        // A message whose first and last sequences differ necessarily has continuations.
        foreach (KernelRecord line in _lines!)
        {
            if (line.Sequence <= sequence) continue;
            if (remaining is null) remaining = new KernelMessage(Component, ProcessId, in line, string.Empty, null, line.Text);
            else remaining.AddLine(in line, line.Text);
        }

        return remaining;
    }

    /// <summary>Formats the message as the log service does.</summary>
    internal string Format() => SystemLog.Format((long)Time.TotalMilliseconds, Level, Component, Logger, EventId?.ToString(CultureInfo.InvariantCulture), Text, Exception);
}

/// <summary>
/// Makes messages from the records of the kernel log. The lines of one message are separate records, and those of the kernel or of
/// another process can come between them.
/// </summary>
/// <remarks>It gets records and a clock, and makes no call to Linux.</remarks>
internal sealed class KernelLogReader
{
    /// <summary>A message is complete when no line followed for this time.</summary>
    internal const int JoinDelayMs = 200;

    // Messages wait for an older one that is not complete. No writer can make them wait without end.
    private const int MaxHeld = 4096;
    private const string Continuation = "    ";

    // In the order of their first record. Few processes write to the kernel log, so few messages are open.
    private readonly List<KernelMessage> _held = [];
    private readonly Dictionary<(string Component, int ProcessId), KernelMessage> _open = [];
    private long _last = -1;

    /// <summary>Gets when <see cref="Take"/> has more messages, although no record follows.</summary>
    internal long DueAt
    {
        get
        {
            long due = long.MaxValue;
            foreach (KernelMessage message in _open.Values) due = Math.Min(due, message.OpenSince!.Value + JoinDelayMs);
            return due;
        }
    }

    /// <summary>Adds a record. Debug messages of the kernel, and other processes, are left out.</summary>
    /// <param name="record">The record, with a higher number than the one before.</param>
    /// <param name="now">The time in milliseconds, of any clock that never goes back.</param>
    internal void Add(in KernelRecord record, long now)
    {
        if (_last >= 0 && record.Sequence > _last + 1)
        {
            // The missing records can contain the start of another message. A continuation after the gap cannot be attributed
            // to any message that was open before it.
            foreach (KernelMessage earlier in _open.Values) earlier.OpenSince = null;
            _open.Clear();
        }

        _last = record.Sequence;
        if (record.Level < LogLevel.Info) return;
        if (record.Facility == 0)
        {
            _held.Add(new KernelMessage(KernelMessage.KernelComponent, 0, in record, string.Empty, null, record.Text));
            return;
        }

        if (!TryReadSource(record.Text, out string? component, out int processId, out string text)) return;
        var key = (component, processId);
        _open.TryGetValue(key, out KernelMessage? open);
        bool isContinuation = text.StartsWith(Continuation, StringComparison.Ordinal);
        if (isContinuation && open is not null)
        {
            open.AddLine(in record, text[Continuation.Length..]);
            open.OpenSince = now;
            return;
        }

        if (open is not null) open.OpenSince = null;
        KernelMessage message;
        if (isContinuation)
        {
            // The kernel overwrote the first line, or the message was taken before all its lines were here.
            message = new KernelMessage(component, processId, in record, string.Empty, null, text[Continuation.Length..]);
        }
        else
        {
            string logger = ReadLogger(ref text);
            int? eventId = ReadEventId(ref text);
            message = new KernelMessage(component, processId, in record, logger, eventId, text);
        }

        message.OpenSince = now;
        _open[key] = message;
        _held.Add(message);
    }

    /// <summary>Takes the messages that are complete, in the order of the log.</summary>
    /// <param name="now">The time, of the same clock as in <see cref="Add"/>.</param>
    /// <param name="all">Also takes the messages that may not be complete.</param>
    /// <param name="sequence">
    /// No message has records on both sides of this number, and all those up to it were taken. So who stores the messages and this
    /// number together can continue after it, and neither loses nor repeats a line.
    /// </param>
    internal IReadOnlyList<KernelMessage> Take(long now, bool all, out long sequence)
    {
        foreach ((var key, KernelMessage message) in _open)
        {
            if (!all && _held.Count < MaxHeld && now - message.OpenSince < JoinDelayMs) continue;
            message.OpenSince = null;
            _open.Remove(key);
        }

        int count = 0;
        long last = -1;
        for (int i = 0; i < _held.Count && _held[i].OpenSince is null; i++)
        {
            last = Math.Max(last, _held[i].LastSequence);
            if (i + 1 == _held.Count || _held[i + 1].FirstSequence > last) count = i + 1;
        }

        sequence = count == _held.Count ? _last : _held[count].FirstSequence - 1;
        if (count == 0) return [];
        List<KernelMessage> messages = _held.GetRange(0, count);
        _held.RemoveRange(0, count);
        return messages;
    }

    // "melody-init: text" or "melody-system[604]: text". Only a process of the system can write there, and no other one does.
    private static bool TryReadSource(string line, [NotNullWhen(true)] out string? component, out int processId, out string text)
    {
        component = null;
        processId = 0;
        text = string.Empty;
        int end = line.IndexOf(": ", StringComparison.Ordinal);
        if (end < 0) return false;
        ReadOnlySpan<char> name = line.AsSpan(0, end);
        text = line[(end + 2)..];
        if (name.SequenceEqual(KernelLog.InitSource))
        {
            component = KernelMessage.InitComponent;
            processId = 1;
            return true;
        }

        if (!name.StartsWith(KernelLog.SystemSource, StringComparison.Ordinal)) return false;
        name = name[KernelLog.SystemSource.Length..];
        if (name.Length < 3 || name[0] != '[' || name[^1] != ']' ||
            !int.TryParse(name[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out processId)) return false;
        component = KernelMessage.SystemComponent;
        return true;
    }

    // "[logger] text". A fatal error is written without XenoAtom.Logging, and has no logger.
    private static string ReadLogger(ref string text)
    {
        if (!text.StartsWith('[')) return string.Empty;
        int end = text.IndexOf(']');
        if (end < 0 || (end + 1 < text.Length && text[end + 1] != ' ')) return string.Empty;
        string logger = text[1..end];
        text = end + 2 < text.Length ? text[(end + 2)..] : string.Empty;
        return logger;
    }

    // "#7 text"
    private static int? ReadEventId(ref string text)
    {
        if (!text.StartsWith('#')) return null;
        int end = text.IndexOf(' ');
        if (end < 0) end = text.Length;
        if (!int.TryParse(text.AsSpan(1, end - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int eventId)) return null;
        text = end + 1 < text.Length ? text[(end + 1)..] : string.Empty;
        return eventId;
    }
}
