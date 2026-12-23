// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>A place in the log, to see later what is new.</summary>
/// <param name="Boot">When the boot started. The numbers of the messages of two boots cannot be compared: a log in memory begins again.</param>
/// <param name="Id">The highest <see cref="LogEntry.Id"/> of this boot, or 0.</param>
public sealed record LogPosition(DateTimeOffset Boot, long Id);

public sealed partial class MelodyDevice
{
    /// <summary>The largest <see cref="LogQuery.Count"/>.</summary>
    private const int MaxLogCount = 1000;

    /// <summary>How long the log can need to store what a process has written before its end.</summary>
    private static readonly TimeSpan s_lastMessages = TimeSpan.FromMilliseconds(500);

    /// <summary>Reads the latest messages of the log that match.</summary>
    /// <param name="query">Which messages.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The messages, in the order of their time.</returns>
    /// <exception cref="JsonRpcException">The log does not know the boot, or the machine does not answer.</exception>
    public Task<LogEntry[]> ReadLogAsync(LogQuery query, CancellationToken cancellationToken = default) => ReadAllAsync(Open<ILog>().QueryAsync(query, cancellationToken));

    /// <summary>
    /// Gives the latest messages that match, and then each new one. It goes on when the connection breaks or the machine starts again: with the end of the boot before, when the log still has it, and
    /// then with the new boot. After a pause it gives 1000 messages of each boot at most.
    /// </summary>
    /// <param name="query">Which messages. <see cref="LogQuery.Boot"/> has to be 0.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    public async IAsyncEnumerable<LogEntry> FollowLogAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach ((_, LogEntry entry) in FollowBootsAsync(query, cancellationToken).ConfigureAwait(false)) yield return entry;
    }

    /// <summary>Gives what a service writes and what System writes about it, and goes on as <see cref="FollowLogAsync"/> does.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="after">Only messages that were stored after this place, such as the one that <see cref="GetLogPositionAsync"/> has given before a change.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    public async IAsyncEnumerable<LogEntry> FollowServiceAsync(string service, LogPosition after, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        ArgumentNullException.ThrowIfNull(after);
        await foreach ((DateTimeOffset boot, LogEntry entry) in FollowBootsAsync(new LogQuery(Count: MaxLogCount), cancellationToken).ConfigureAwait(false))
        {
            if ((boot != after.Boot || entry.Id > after.Id) && IsAbout(entry, service)) yield return entry;
        }
    }

    /// <summary>Gives what an app writes and what System writes about it, as <see cref="FollowServiceAsync"/> does, until the app has ended and System does not start it again.</summary>
    /// <param name="app">The id of the app.</param>
    /// <param name="after">Only messages that were stored after this place.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages. After them, <see cref="IServices.ExplainAsync"/> tells whether the app has failed.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    public async IAsyncEnumerable<LogEntry> FollowAppAsync(string app, LogPosition after, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task end = StopAfterTheEndAsync();
        try
        {
            await using IAsyncEnumerator<LogEntry> entries = FollowServiceAsync(app, after, stopping.Token).GetAsyncEnumerator(CancellationToken.None);
            while (true)
            {
                try
                {
                    if (!await entries.MoveNextAsync().ConfigureAwait(false)) break;
                }
                catch (Exception exception) when (stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested && exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.Cancelled })
                {
                    break;
                }
                yield return entries.Current;
            }
            await end.ConfigureAwait(false);
        }
        finally
        {
            await stopping.CancelAsync().ConfigureAwait(false);
            await end.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task StopAfterTheEndAsync()
        {
            try
            {
                await WaitUntilStoppedAsync(app, stopping.Token).ConfigureAwait(false);
                await Task.Delay(s_lastMessages, stopping.Token).ConfigureAwait(false);
            }
            finally
            {
                await stopping.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Gets the end of the log.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The place after which everything is new. Without a log this is all of it.</returns>
    public async Task<LogPosition> GetLogPositionAsync(CancellationToken cancellationToken = default)
    {
        (DateTimeOffset boot, LogEntry[] entries) = await TryReadBootAsync(cancellationToken).ConfigureAwait(false);
        return new LogPosition(boot, entries.Length == 0 ? 0 : entries.Max(static entry => entry.Id)); // The latest one can have been stored before others.
    }

    /// <summary>Gets what a service, and System about it, have written after a place in the log.</summary>
    private async Task<LogEntry[]> ReadNewMessagesAsync(string service, LogPosition after, CancellationToken cancellationToken)
    {
        (DateTimeOffset boot, LogEntry[] messages) = await TryReadBootAsync(cancellationToken).ConfigureAwait(false);
        return [.. messages.Where(entry => (boot != after.Boot || entry.Id > after.Id) && IsAbout(entry, service)).TakeLast(MaxChangeMessages)];
    }

    private static bool IsAbout(LogEntry entry, string service) => entry.Component == service || (entry.Component == SystemComponent && entry.Text.Contains(service, StringComparison.Ordinal));

    private static bool IsLost(JsonRpcException exception) => exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Exhausted;

    private static async Task<T[]> ReadAllAsync<T>(IAsyncEnumerable<T> items)
    {
        var list = new List<T>();
        await foreach (T item in items.ConfigureAwait(false)) list.Add(item);
        return [.. list];
    }

    /// <summary>
    /// Follows the log with the boot of each message. The log gives the messages that it has in the order of their time, but it numbers them in the order in which it stores them. So this remembers
    /// which ones it has given, and not the highest number.
    /// </summary>
    private async IAsyncEnumerable<(DateTimeOffset Boot, LogEntry Entry)> FollowBootsAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        LogQuery all = query with { Count = MaxLogCount };
        LogBoot[] boots = await ReadBootsAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset boot = boots[0].Started; // The one whose messages were given.
        var given = new GivenEntries();
        if (await TryReadBootAsync(all, boot, cancellationToken).ConfigureAwait(false) is { } known)
        {
            // Those before the latest ones, which nobody has asked for.
            foreach (LogEntry entry in known.SkipLast(query.Count)) given.Add(entry);
        }

        while (true)
        {
            int index = Array.FindIndex(boots, candidate => candidate.Started == boot);
            if (index < 0)
            {
                // The log has forgotten it.
                (boot, index) = (boots[0].Started, 0);
                given.Clear();
            }
            // The end of a boot tells why the machine has started again.
            for (; index > 0; index--)
            {
                if (await TryReadBootAsync(all with { Boot = -index }, boots[0].Started, cancellationToken).ConfigureAwait(false) is not { } rest) break;
                foreach (LogEntry entry in rest) if (given.Add(entry)) yield return (boot, entry);
                boot = boots[index - 1].Started;
                given.Clear();
            }

            if (index == 0)
            {
                await using IAsyncEnumerator<LogEntry> entries = Open<ILog>().FollowAsync(all, cancellationToken).GetAsyncEnumerator(cancellationToken);
                bool isSameBoot = false;
                while (true)
                {
                    try
                    {
                        if (!await entries.MoveNextAsync().ConfigureAwait(false)) yield break;
                        // A stream has one connection. So it belongs to this boot when it is still the same one after the first message.
                        if (!isSameBoot && (await ReadBootsAsync(cancellationToken).ConfigureAwait(false))[0].Started != boot) break;
                        isSameBoot = true;
                    }
                    catch (JsonRpcException exception) when (IsLost(exception))
                    {
                        break;
                    }
                    if (given.Add(entries.Current)) yield return (boot, entries.Current);
                }
            }
            boots = await WaitForLogAsync(s_maxAbsenceOfSystem, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gets the boots that the log knows, the current one first.</summary>
    private Task<LogBoot[]> ReadBootsAsync(CancellationToken cancellationToken) => ReadAllAsync(Open<ILog>().ListBootsAsync(cancellationToken));

    private async Task<LogBoot[]> WaitForLogAsync(TimeSpan maxTime, CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            try
            {
                return await ReadBootsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException exception) when (IsLost(exception) && TimeProvider.System.GetElapsedTime(start) < maxTime)
            {
            }
        }
    }

    /// <summary>Reads messages, whose <see cref="LogQuery.Boot"/> counts from the boot that started at a time.</summary>
    /// <returns>The messages, or <see langword="null"/> when the machine has started again meanwhile.</returns>
    private async Task<LogEntry[]?> TryReadBootAsync(LogQuery query, DateTimeOffset current, CancellationToken cancellationToken)
    {
        try
        {
            LogEntry[] entries = await ReadLogAsync(query, cancellationToken).ConfigureAwait(false);
            return (await ReadBootsAsync(cancellationToken).ConfigureAwait(false))[0].Started == current ? entries : null;
        }
        catch (JsonRpcException exception) when (IsLost(exception) || exception.Code == JsonRpcErrorCodes.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads the current boot for an answer that is also useful without it, as when the log itself was stopped.</summary>
    private async Task<(DateTimeOffset Boot, LogEntry[] Entries)> TryReadBootAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (int i = 0; i < MaxAttempts; i++)
            {
                DateTimeOffset boot = (await ReadBootsAsync(cancellationToken).ConfigureAwait(false))[0].Started;
                if (await TryReadBootAsync(new LogQuery(Count: MaxLogCount), boot, cancellationToken).ConfigureAwait(false) is { } entries) return (boot, entries);
            }
        }
        catch (JsonRpcException)
        {
            // There is no log.
        }
        return (default, []);
    }

    /// <summary>The messages of one boot that were given: twice as many as the log gives at once.</summary>
    private sealed class GivenEntries
    {
        private readonly HashSet<long> _ids = [];
        private readonly Queue<long> _order = new();

        public bool Add(LogEntry entry)
        {
            if (!_ids.Add(entry.Id)) return false;
            _order.Enqueue(entry.Id);
            if (_order.Count > 2 * MaxLogCount) _ids.Remove(_order.Dequeue());
            return true;
        }

        public void Clear()
        {
            _ids.Clear();
            _order.Clear();
        }
    }
}
