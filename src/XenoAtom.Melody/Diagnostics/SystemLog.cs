// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Logging.Writers;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Configures XenoAtom.Logging for the processes of the system: the console, the latest messages in memory, the log service and,
/// for PID 1, the kernel log.
/// </summary>
/// <remarks>
/// Logging is synchronous: a message is on the console and in the kernel log when the log call returns, so a crash that follows
/// does not lose it. The system must work without logging: a failure to start it is reported, never thrown.
/// </remarks>
public static class SystemLog
{
    // A few thousand messages.
    private const int MemoryCapacity = 512 * 1024;

    private static MemoryLogWriter? _memory;
    private static LogManagerConfig? _config;

    /// <summary>Starts logging. Loggers obtained before this call work after it.</summary>
    /// <param name="console">Receives one line for each message.</param>
    /// <param name="kernelLog">Receives the messages from <see cref="LogLevel.Info"/>, or <see langword="null"/>.</param>
    /// <param name="service">Sends the messages to the log service, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> if logging cannot start. Log calls then do nothing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="console"/> is null.</exception>
    public static bool Start(TextWriter console, KernelLog? kernelLog = null, LogServiceWriter? service = null)
    {
        ArgumentNullException.ThrowIfNull(console);
        try
        {
            var memory = new MemoryLogWriter(MemoryCapacity);
            var config = new LogManagerConfig
            {
                IncludeMonotonicTime = true,
                ErrorHandler = error => kernelLog?.Write(LogLevel.Error, $"A log writer failed: {error.Exception.Message}"),
            };
            config.RootLogger.MinimumLevel = LogLevel.Debug;
            // The console last: it can block.
            config.RootLogger.Writers.Add(memory);
            if (kernelLog is not null) config.RootLogger.Writers.Add(new KernelLogWriter(kernelLog));
            if (service is not null) config.RootLogger.Writers.Add(service);
            config.RootLogger.Writers.Add(new ConsoleLogWriter(console));
            LogManager.Initialize(config);
            _memory = memory;
            _config = config;
            return true;
        }
        catch (Exception ex)
        {
            string message = $"Logging cannot start: {ex}";
            if (kernelLog is not null) kernelLog.Write(LogLevel.Error, message);
            else TryWriteLine(console, message);
            return false;
        }
    }

    /// <summary>Changes which messages are logged. It does nothing before <see cref="Start"/>.</summary>
    /// <param name="logger">The name of a logger, which also applies to those whose names begin with it and a dot, or an empty text for all others.</param>
    /// <param name="level">The lowest level that is logged. The log service still gets only messages from <see cref="LogLevel.Info"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is null.</exception>
    public static void SetLevel(string logger, LogLevel level)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (_config is not { } config) return;
        lock (config)
        {
            (logger.Length == 0 ? config.RootLogger : config.GetLoggerConfig(logger)).MinimumLevel = level;
            config.ApplyChanges();
        }
    }

    /// <summary>Adds a writer after <see cref="Start"/>, for a process that only finds out later where its messages go. It gets those that are logged from now on.</summary>
    /// <param name="writer">The writer. <see cref="Stop"/> disposes it.</param>
    /// <returns><see langword="false"/> if logging has not started.</returns>
    internal static bool AddWriter(LogWriter writer)
    {
        if (_config is not { } config) return false;
        lock (config)
        {
            config.RootLogger.Writers.Add(writer);
            config.ApplyChanges();
        }
        return true;
    }

    /// <summary>Stops logging. The latest messages stay available.</summary>
    /// <param name="timeout">The maximum time to wait for the writers.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative or too long.</exception>
    public static void Stop(TimeSpan timeout)
    {
        _config = null;
        LogManager.Shutdown(timeout);
    }

    /// <summary>Gets the latest messages, from the oldest to the newest, as consecutive <see cref="LogRecord"/> values.</summary>
    public static byte[] GetRecentRecords() => _memory?.ToArray() ?? [];

    /// <summary>Formats the latest messages as they appear on the console.</summary>
    /// <param name="maxCount">The maximum number of messages.</param>
    public static string FormatRecent(int maxCount = 100)
    {
        ReadOnlySpan<byte> records = GetRecentRecords();
        int count = 0;
        for (ReadOnlySpan<byte> rest = records; LogRecord.Read(rest, out _, out int size) == OperationStatus.Done; rest = rest[size..]) count++;

        var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var writer = new ConsoleLogWriter(text);
        for (; LogRecord.Read(records, out LogRecord record, out int size) == OperationStatus.Done; records = records[size..])
        {
            if (count-- <= maxCount) writer.Dispatch(record);
        }

        string result = text.ToString().TrimEnd('\n');
        return result.Length == 0 ? "(no logs)" : result;
    }

    /// <summary>
    /// Formats a message. An exception follows on lines of its own, indented, so that no text of a message can pass for another
    /// message.
    /// </summary>
    internal static string Format(LogMessage message, bool includeTime)
    {
        const int MaxCategoryLength = 64, MaxTextLength = 1024, MaxExceptionLength = 16 * 1024;
        var line = new StringBuilder(160);
        if (includeTime)
        {
            line.Append(CultureInfo.InvariantCulture, $"[{(long)(message.MonotonicTime ?? TimeSpan.Zero).TotalMilliseconds,8}ms] [{Tag(message.Level)}] ");
        }

        AppendClean(line.Append('['), message.LoggerName[..Math.Min(message.LoggerName.Length, MaxCategoryLength)]);
        line.Append("] ");
        if (!message.EventId.IsEmpty) line.Append(CultureInfo.InvariantCulture, $"#{message.EventId.Id} ");
        AppendClean(line, message.Text[..Math.Min(message.Text.Length, MaxTextLength)]);
        if (message.ExceptionText is { Length: > 0 } exception)
        {
            foreach (ReadOnlySpan<char> part in exception.AsSpan(0, Math.Min(exception.Length, MaxExceptionLength)).EnumerateLines())
            {
                if (part.IsWhiteSpace()) continue;
                // KernelLog indents every continuation record itself.
                AppendClean(line.Append(includeTime ? "\n    " : "\n"), part.TrimEnd());
            }
        }

        return line.ToString();
    }

    /// <summary>Formats a message of any component as the log service shows it.</summary>
    internal static string Format(long milliseconds, LogLevel level, string component, string logger, string? eventId, string text, string? exception)
    {
        var line = new StringBuilder(160);
        line.Append(CultureInfo.InvariantCulture, $"[{milliseconds,8}ms] [{Tag(level)}] [{component}] ");
        // The kernel has no loggers.
        if (logger.Length > 0) line.Append('[').Append(logger.Replace('\n', ' ')).Append("] ");
        if (eventId is not null) line.Append('#').Append(eventId).Append(' ');
        line.Append(text.Replace('\n', ' '));
        if (exception is not null) line.Append("\n    ").Append(exception.TrimEnd().ReplaceLineEndings("\n    "));
        return CleanLines(line.ToString());
    }

    internal static string Tag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warn => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Fatal => "FTL",
        _ => "LOG",
    };

    private static void AppendClean(StringBuilder builder, ReadOnlySpan<char> text)
    {
        foreach (char c in text) builder.Append(CleanChar(c));
    }

    internal static char CleanChar(char c) => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c;

    internal static string CleanLines(string text)
    {
        foreach (char c in text)
        {
            if (c == '\n' || CleanChar(c) == c) continue;
            return string.Create(text.Length, text, static (span, value) =>
            {
                for (int i = 0; i < span.Length; i++) span[i] = value[i] == '\n' ? '\n' : CleanChar(value[i]);
            });
        }
        return text;
    }

    private static void TryWriteLine(TextWriter console, string text)
    {
        try
        {
            console.WriteLine(text);
        }
        catch (Exception)
        {
            // This is the last fallback, outside the protection of XenoAtom.Logging.
        }
    }

    /// <summary>Writes the messages as text. XenoAtom.Logging isolates and counts its failures.</summary>
    private sealed class ConsoleLogWriter(TextWriter console) : LogWriter
    {
        private readonly Lock _lock = new();

        protected override void Log(LogMessage logMessage)
        {
            string text = Format(logMessage, includeTime: true);
            lock (_lock)
            {
                console.WriteLine(text);
                console.Flush();
            }
        }
    }

    private sealed class KernelLogWriter : LogWriter
    {
        private readonly KernelLog _kernelLog;

        internal KernelLogWriter(KernelLog kernelLog)
        {
            _kernelLog = kernelLog;
            MinimumLevel = LogLevel.Info;
        }

        protected override void Log(LogMessage logMessage) => _kernelLog.Write(logMessage.Level, Format(logMessage, includeTime: false));
    }
}
