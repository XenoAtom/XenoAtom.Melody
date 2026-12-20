// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Severity level for <see cref="BoundedRingLogger"/> entries.
/// </summary>
public enum MelodyLogLevel
{
    /// <summary>Verbose diagnostic trace message.</summary>
    Debug = 0,

    /// <summary>Informational operational event.</summary>
    Info = 1,

    /// <summary>Recoverable warning condition.</summary>
    Warn = 2,

    /// <summary>Error or component failure.</summary>
    Error = 3,
}

/// <summary>
/// Single immutable diagnostic log entry stored in <see cref="BoundedRingLogger"/>.
/// </summary>
/// <param name="Sequence">Monotonic sequence number starting at 1.</param>
/// <param name="MonotonicMilliseconds">Monotonic timestamp (<see cref="Environment.TickCount64"/>) when logged.</param>
/// <param name="Level">Severity level.</param>
/// <param name="Category">Logical subsystem category (for example <c>bootstrap</c>, <c>build</c>, <c>broker</c>).</param>
/// <param name="Message">Bounded log message text.</param>
public readonly record struct MelodyLogEntry(
    long Sequence,
    long MonotonicMilliseconds,
    MelodyLogLevel Level,
    string Category,
    string Message);

/// <summary>
/// Thread-safe, fixed-capacity circular diagnostic logger that writes to an optional serial/console
/// <see cref="TextWriter"/> while retaining the most recent entries in bounded memory for recovery
/// commands (<c>logs</c>) and telemetry inspection.
/// </summary>
public sealed class BoundedRingLogger
{
    /// <summary>Default ring capacity in entries.</summary>
    public const int DefaultCapacity = 512;

    /// <summary>Default maximum characters per individual log message.</summary>
    public const int DefaultMaxMessageLength = 1024;

    private readonly object _lock = new();
    private readonly MelodyLogEntry[] _ring;
    private readonly TextWriter? _serialWriter;
    private readonly int _maxMessageLength;
    private long _sequence;
    private int _writeIndex;
    private int _count;

    /// <summary>
    /// Initializes a new <see cref="BoundedRingLogger"/>.
    /// </summary>
    /// <param name="capacity">Maximum retained entries before oldest entries are overwritten.</param>
    /// <param name="serialWriter">Optional serial console or stdout writer echoed synchronously on each log call.</param>
    /// <param name="maxMessageLength">Maximum character length retained per message.</param>
    public BoundedRingLogger(
        int capacity = DefaultCapacity,
        TextWriter? serialWriter = null,
        int maxMessageLength = DefaultMaxMessageLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageLength);

        _ring = new MelodyLogEntry[capacity];
        _serialWriter = serialWriter;
        _maxMessageLength = maxMessageLength;
    }

    /// <summary>Gets the maximum number of retained entries in the ring buffer.</summary>
    public int Capacity => _ring.Length;

    /// <summary>Gets the current number of entries stored in the ring buffer.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    /// <summary>Gets the total number of entries ever logged (including overwritten entries).</summary>
    public long TotalLogged
    {
        get
        {
            lock (_lock)
            {
                return _sequence;
            }
        }
    }

    /// <summary>Logs an entry at the specified <paramref name="level"/>.</summary>
    public void Log(MelodyLogLevel level, string category, string message)
    {
        string safeCategory = Sanitize(string.IsNullOrWhiteSpace(category) ? "melody" : category, 64);
        string safeMessage = Sanitize(message ?? string.Empty, _maxMessageLength);

        MelodyLogEntry entry;
        lock (_lock)
        {
            long seq = ++_sequence;
            entry = new MelodyLogEntry(seq, Environment.TickCount64, level, safeCategory, safeMessage);
            _ring[_writeIndex] = entry;
            _writeIndex = (_writeIndex + 1) % _ring.Length;
            if (_count < _ring.Length)
            {
                _count++;
            }

            if (_serialWriter is not null)
            {
                try
                {
                    _serialWriter.WriteLine(FormatEntry(entry));
                    _serialWriter.Flush();
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private static string Sanitize(string text, int limit)
    {
        string bounded = text.Length > limit ? text[..limit] : text;
        if (!bounded.Any(char.IsControl)) return bounded;
        return string.Create(bounded.Length, bounded, static (span, value) =>
        {
            for (int i = 0; i < value.Length; i++) span[i] = char.IsControl(value[i]) ? ' ' : value[i];
        });
    }

    /// <summary>Logs an informational message.</summary>
    public void Info(string category, string message) => Log(MelodyLogLevel.Info, category, message);

    /// <summary>Logs a warning message.</summary>
    public void Warn(string category, string message) => Log(MelodyLogLevel.Warn, category, message);

    /// <summary>Logs an error message.</summary>
    public void Error(string category, string message) => Log(MelodyLogLevel.Error, category, message);

    /// <summary>Logs a debug message.</summary>
    public void Debug(string category, string message) => Log(MelodyLogLevel.Debug, category, message);

    /// <summary>
    /// Returns up to <paramref name="maxCount"/> most recent entries in chronological order.
    /// </summary>
    public IReadOnlyList<MelodyLogEntry> GetRecentEntries(int maxCount = 100)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        lock (_lock)
        {
            int take = Math.Min(maxCount, _count);
            if (take == 0)
            {
                return [];
            }

            var result = new MelodyLogEntry[take];
            int oldestIndex = (_writeIndex - _count + _ring.Length) % _ring.Length;
            int startIndex = (oldestIndex + (_count - take)) % _ring.Length;

            for (int i = 0; i < take; i++)
            {
                result[i] = _ring[(startIndex + i) % _ring.Length];
            }

            return result;
        }
    }

    /// <summary>
    /// Formats up to <paramref name="maxCount"/> most recent entries into newline-separated text
    /// suitable for serial recovery console output.
    /// </summary>
    public string FormatRecentLogs(int maxCount = 100)
    {
        IReadOnlyList<MelodyLogEntry> entries = GetRecentEntries(maxCount);
        if (entries.Count == 0)
        {
            return "(no logs)";
        }

        var sb = new StringBuilder(entries.Count * 80);
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(FormatEntry(entries[i]));
        }

        return sb.ToString();
    }

    /// <summary>Formats a single <see cref="MelodyLogEntry"/> as a compact serial console line.</summary>
    public static string FormatEntry(in MelodyLogEntry entry)
    {
        string levelTag = entry.Level switch
        {
            MelodyLogLevel.Debug => "DBG",
            MelodyLogLevel.Info => "INF",
            MelodyLogLevel.Warn => "WRN",
            MelodyLogLevel.Error => "ERR",
            _ => "LOG",
        };

        return string.Create(
            CultureInfo.InvariantCulture,
            $"[{entry.MonotonicMilliseconds,8}ms] [{levelTag}] [{entry.Category}] {entry.Message}");
    }
}
