// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Reads the messages of a boot as text, for the operation <c>logs</c> of the development channel.</summary>
internal sealed class LogReader(ServiceManager manager, SystemClient system, TimeProvider time)
{
    /// <summary>Also when the log service has to start first.</summary>
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    /// <summary>What a frame of the development channel can carry.</summary>
    private const int MaxLength = 4 * 1024 * 1024;

    /// <summary>Asks the log service. From any thread.</summary>
    /// <param name="boot">0 for this boot, -1 for the one before.</param>
    /// <param name="warningsOnly">Leaves out the messages below a warning.</param>
    /// <param name="count">The maximum number of messages.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A line about the boot, and then the messages, the oldest first. When the log service does not answer, or not in time, the text says so.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal async Task<string> ReadAsync(int boot, bool warningsOnly, int count, CancellationToken cancellationToken)
    {
        string text = string.Empty;
        await manager.Loop.InvokeAsync(async () => text = await ReadOnLoopAsync(boot, warningsOnly, count, cancellationToken)).WaitAsync(cancellationToken).ConfigureAwait(false);
        return text;
    }

    private async Task<string> ReadOnLoopAsync(int boot, bool warningsOnly, int count, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        using var timeout = new CancellationTokenSource(s_timeout, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        JsonRpcConnection? connection = null;
        try
        {
            connection = system.Open<ILog>();
            ILog log = connection.GetClient<ILog>();
            if (await DescribeBootAsync(log, boot, both.Token) is not { } description) return "The log has no such boot.";
            text.Append(description);
            await foreach (LogEntry entry in log.QueryAsync(new LogQuery(boot, warningsOnly ? LogLevel.Warn : LogLevel.Trace, Count: Math.Clamp(count, 1, 1000)), both.Token))
            {
                if (text.Length > MaxLength) return text.Append("\n(The rest is too long.)").ToString();
                text.Append('\n').Append(Format(entry));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AppendNote(text, $"The log service did not finish its answer in {s_timeout.TotalSeconds:0} seconds.");
        }
        catch (Exception exception) when (exception is JsonRpcException or LinuxException)
        {
            // The reason of the other side is inside: why the service cannot start, for example.
            return AppendNote(text, $"The log service is not available: {SystemLog.CleanLines(exception.InnerException?.Message ?? exception.Message)}");
        }
        finally
        {
            if (connection is not null) _ = connection.CloseAsync();
        }
        return text.ToString();
    }

    private static async Task<string?> DescribeBootAsync(ILog log, int boot, CancellationToken cancellationToken)
    {
        await foreach (LogBoot found in log.ListBootsAsync(cancellationToken))
        {
            if (found.Boot != boot) continue;
            string state = boot == 0 ? "is running" : found.Ended is null ? "did not end normally" : "ended normally";
            return SystemLog.CleanLines(string.Create(CultureInfo.InvariantCulture, $"The boot of {found.Started.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC (kernel {found.Kernel}) {state}."));
        }
        return null;
    }

    private static string Format(LogEntry entry) => SystemLog.Format((long)entry.Uptime.TotalMilliseconds, entry.Level, entry.Component, entry.Logger,
        entry.EventId == 0 ? null : entry.EventId.ToString(CultureInfo.InvariantCulture), entry.Text, entry.Exception);

    private static string AppendNote(StringBuilder text, string note) => (text.Length == 0 ? text.Append(note) : text.Append($"\n({note})")).ToString();
}
