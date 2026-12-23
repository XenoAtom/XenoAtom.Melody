// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Contracts;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;

namespace XenoAtom.Melody.LogService;

// What clients ask for. Each method reads only a small part of the store and leaves nothing open behind, so that messages can be stored between two of them.
internal sealed partial class LogStore
{
    /// <summary>The largest number of messages that a query gives.</summary>
    internal const int MaxCount = 1000;

    /// <summary>How many messages one step looks at.</summary>
    private const int RowsPerStep = 512;

    /// <summary>One step gives no further message after so many characters. A client that reads slowly keeps them in memory.</summary>
    private const int CharsPerStep = 32 * 1024;

    /// <summary>The numbers of the messages begin again with each new database.</summary>
    private int _epoch;

    /// <summary>Begins to look for the latest messages of a query.</summary>
    /// <exception cref="JsonRpcException">The log does not know the boot, or cannot be read.</exception>
    internal LogSearch BeginSearch(LogQuery query)
    {
        Commit();
        LogSearch? search = null;
        Read(() =>
        {
            // The copy of an earlier boot can be stored after the start of this one.
            using Statement boots = _database!.Prepare("SELECT id FROM boot ORDER BY id = ? DESC, id DESC LIMIT 1 OFFSET ?").Bind(1, _boot).Bind(2, -(long)query.Boot);
            if (query.Boot > 0 || !boots.StepOnce(out long boot)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The log has no boot {query.Boot.ToString(CultureInfo.InvariantCulture)}.");
            var sources = new List<long>();
            using Statement find = _database.Prepare("SELECT id FROM source WHERE boot = ?1 AND (?2 IS NULL OR component = ?2)").Bind(1, boot).Bind(2, query.Component);
            while (find.Step()) sources.Add(find.GetInt64(0));
            search = new LogSearch(query, boot, _epoch, LastId, [.. sources]);
        });
        return search!;
    }

    /// <summary>Goes on with a search.</summary>
    /// <returns><see langword="false"/> when it has ended.</returns>
    /// <remarks>
    /// The messages of one source are stored in the order of their time, but a whole backlog of the kernel can arrive after the newest error of another source. So the search takes the latest
    /// ones of each source: an index gives them without reading the others.
    /// </remarks>
    /// <exception cref="JsonRpcException">The log cannot be read.</exception>
    internal bool Search(LogSearch search)
    {
        Read(() =>
        {
            VerifyEpoch(search.Epoch);
            // The words "level >= 4" let SQLite use the index of the warnings.
            using Statement find = _database!.Prepare($"SELECT id, monotonic, level FROM log WHERE source = ? AND id < ?{(search.Query.Level >= LogLevel.Warn ? " AND level >= 4" : "")} ORDER BY id DESC LIMIT ?");
            // A source without messages costs something too.
            for (int rows = 0; rows < RowsPerStep && search.Source is { } source; rows++)
            {
                int limit = RowsPerStep - rows, found = 0;
                find.Bind(1, source).Bind(2, search.Before).Bind(3, limit);
                while (find.Step())
                {
                    found++;
                    if (search.Add(find.GetInt64(0), find.GetInt64(1), (LogLevel)find.GetInt64(2))) continue;
                    find.Reset();
                    found = 0;
                    break;
                }

                rows += found;
                if (found < limit) search.GoToNextSource();
            }
        });
        return search.Source is not null;
    }

    /// <summary>Reads some of the messages that a search has found. Those that were removed since are left out.</summary>
    /// <param name="search">The search.</param>
    /// <param name="ids">The numbers of the messages. Those that this call has read are taken out.</param>
    /// <exception cref="JsonRpcException">The log cannot be read.</exception>
    internal List<LogEntry> ReadEntries(LogSearch search, Queue<long> ids)
    {
        var entries = new List<LogEntry>();
        Read(() =>
        {
            VerifyEpoch(search.Epoch);
            using Statement read = _database!.Prepare($"{SelectEntries} WHERE l.id = ?");
            for (int chars = 0; chars < CharsPerStep && ids.TryPeek(out long id); ids.Dequeue())
            {
                read.Bind(1, id);
                if (read.Step()) entries.Add(ReadEntry(read, ref chars));
                read.Reset();
            }
        });
        return entries;
    }

    /// <summary>Reads some of the messages that were stored after a search.</summary>
    /// <param name="search">The search.</param>
    /// <param name="last">The number up to which all messages were read. It is not above <see cref="LastId"/>, and changes to the new one.</param>
    /// <exception cref="JsonRpcException">The log cannot be read, or has removed messages after <paramref name="last"/>.</exception>
    internal List<LogEntry> ReadNewEntries(LogSearch search, ref long last)
    {
        var entries = new List<LogEntry>();
        long current = last;
        Read(() =>
        {
            VerifyEpoch(search.Epoch);
            // The last message of an empty store has the number 0.
            if (LastId < current) throw CreateRestarted();
            if (LastId > current && _database!.GetInt64("SELECT min(id) FROM log") > current + 1)
                throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "The log has removed old messages before they were read. Ask for them faster, or for fewer.");

            long end = Math.Min(current + RowsPerStep, LastId);
            using Statement read = _database!.Prepare($"{SelectEntries} WHERE l.id > ?1 AND l.id <= ?2 AND s.boot = ?3 AND l.level >= ?4 AND (?5 IS NULL OR s.component = ?5) ORDER BY l.id")
                .Bind(1, current).Bind(2, end).Bind(3, search.Boot).Bind(4, (long)search.Query.Level).Bind(5, search.Query.Component);
            for (int chars = 0; chars < CharsPerStep;)
            {
                if (!read.Step())
                {
                    current = end;
                    break;
                }

                entries.Add(ReadEntry(read, ref chars));
                current = entries[^1].Id;
            }
        });
        last = current;
        return entries;
    }

    /// <summary>Reads some of the boots.</summary>
    /// <param name="last">The boot after which to go on, or <see langword="null"/> for the first ones. It changes to the last one that was read.</param>
    /// <returns>The boots, the current one first. They are empty at the end.</returns>
    /// <exception cref="JsonRpcException">The log cannot be read.</exception>
    internal List<LogBoot> ReadBoots(ref (long Id, int Boot)? last)
    {
        const int BootsPerStep = 64;
        var boots = new List<LogBoot>();
        (long Id, int Boot)? current = last;
        Read(() =>
        {
            // The current boot can be anywhere, so it is not a part of the order.
            using Statement read = current is null
                ? _database!.Prepare("SELECT id, started, ended, kernel FROM boot WHERE id = ?").Bind(1, _boot)
                : _database!.Prepare("SELECT id, started, ended, kernel FROM boot WHERE id <> ?1 AND id < ?2 ORDER BY id DESC LIMIT ?3")
                    .Bind(1, _boot).Bind(2, current.Value.Boot == 0 ? long.MaxValue : current.Value.Id).Bind(3, BootsPerStep);
            while (read.Step())
            {
                current = (read.GetInt64(0), current is { } previous ? previous.Boot - 1 : 0);
                boots.Add(new LogBoot(current.Value.Boot, ToTime(read.GetInt64(1)), read.GetText(2) is null ? null : ToTime(read.GetInt64(2)), read.GetText(3) ?? string.Empty));
            }
        });
        last = current;
        return boots;
    }

    private const string SelectEntries = """
        SELECT l.id, l.time, l.monotonic, l.level, s.component, s.pid, l.logger, l.event_id, l.text, l.exception
        FROM log l CROSS JOIN source s ON s.id = l.source
        """;

    private static LogEntry ReadEntry(Statement row, ref int chars)
    {
        LogEntry entry = LogEntryLimits.Apply(new LogEntry(row.GetInt64(0), ToTime(row.GetInt64(1)), ToTimeSpan(row.GetInt64(2)), (LogLevel)row.GetInt64(3), row.GetText(4) ?? string.Empty,
            (int)row.GetInt64(5), row.GetText(6) ?? string.Empty, (int)row.GetInt64(7), row.GetText(8) ?? string.Empty, row.GetText(9)));
        // The rest of an entry is small. It counts too, because there can be many.
        chars += 128 + entry.Logger.Length + entry.Text.Length + (entry.Exception?.Length ?? 0);
        return entry;
    }

    private void Read(Action read)
    {
        if (!Run(read)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The log cannot be read at the moment.");
    }

    private void VerifyEpoch(int epoch)
    {
        if (epoch != _epoch) throw CreateRestarted();
    }

    private static JsonRpcException CreateRestarted() => new(JsonRpcErrorCodes.WrongState, "The log was damaged and has started again. Ask again for its messages.");

    // A source can claim any time, and a damaged database can have any.
    private static DateTimeOffset ToTime(long microseconds) => DateTimeOffset.UnixEpoch.AddTicks(TimeSpan.TicksPerMicrosecond *
        Math.Clamp(microseconds, -DateTime.UnixEpoch.Ticks / TimeSpan.TicksPerMicrosecond, (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond));

    private static TimeSpan ToTimeSpan(long microseconds) =>
        new(TimeSpan.TicksPerMicrosecond * Math.Clamp(microseconds, long.MinValue / TimeSpan.TicksPerMicrosecond, long.MaxValue / TimeSpan.TicksPerMicrosecond));
}

/// <summary>A search for the latest messages of a query. It keeps only their numbers.</summary>
internal sealed class LogSearch(LogQuery query, long boot, int epoch, long lastId, long[] sources)
{
    private readonly int _count = Math.Min(query.Count, LogStore.MaxCount);

    // The one to drop first comes first.
    private readonly PriorityQueue<long, (long Time, long Id)> _latest = new();
    private int _source;
    private int _countOfSource;

    internal LogQuery Query { get; } = query;

    /// <summary>The boot in the database.</summary>
    internal long Boot { get; } = boot;

    internal int Epoch { get; } = epoch;

    /// <summary>The number of the last message when the search began. It finds none after it.</summary>
    internal long LastId { get; } = lastId;

    /// <summary>The source to look at, or <see langword="null"/> at the end.</summary>
    internal long? Source => _source < sources.Length ? sources[_source] : null;

    /// <summary>The messages of <see cref="Source"/> from this number on were looked at.</summary>
    internal long Before { get; private set; } = lastId + 1;

    /// <summary>Looks at a message of <see cref="Source"/>.</summary>
    /// <returns><see langword="false"/> if the source needs no other one.</returns>
    internal bool Add(long id, long time, LogLevel level)
    {
        Before = id;
        if (level < Query.Level) return true;
        if (_latest.Count < _count) _latest.Enqueue(id, (time, id));
        else _latest.EnqueueDequeue(id, (time, id));
        return ++_countOfSource < _count;
    }

    internal void GoToNextSource()
    {
        _source++;
        _countOfSource = 0;
        Before = LastId + 1;
    }

    /// <summary>Takes the numbers of the messages, in the order of their time.</summary>
    internal Queue<long> TakeIds()
    {
        var ids = new Queue<long>(_latest.Count);
        while (_latest.TryDequeue(out long id, out _)) ids.Enqueue(id);
        return ids;
    }
}
