// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using static XenoAtom.Interop.sqlite;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService;

/// <summary>How to open a <see cref="LogStore"/>.</summary>
/// <param name="Directory">The directory of the database, which nothing else uses.</param>
/// <param name="MaxBytes">The size to keep. The oldest messages go first.</param>
/// <param name="BootId">The identifier that the kernel gave to this boot.</param>
/// <param name="Kernel">The release of the kernel.</param>
/// <param name="RetryDelayMs">How long to wait after the database could not be opened.</param>
/// <param name="CopyDirectory">Where PID 1 keeps the kernel logs of the last boots, or <see langword="null"/>.</param>
/// <param name="Version">The version of the log service.</param>
/// <param name="OnProblem">Gets why the log does not work. Without it, the error output does.</param>
internal sealed record LogStoreOptions(string Directory, long MaxBytes, string BootId, string Kernel, long RetryDelayMs = 10_000, string? CopyDirectory = null, string Version = "", Action<string>? OnProblem = null)
{
    private const long MaxDiskBytes = 256 * 1024 * 1024;
    private const long MaxMemoryBytes = 16 * 1024 * 1024;

    /// <summary>Gets the size to keep in a directory, which is less when its file system is in memory.</summary>
    internal static long GetMaxBytes(string directory) => LimitToFileSystem(directory, IsInMemory(directory) ? MaxMemoryBytes : MaxDiskBytes);

    // Only a file system on a block device has a major number.
    private static bool IsInMemory(string directory) => LinuxRuntimeInfo.IsSupportedLinuxTarget &&
        LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(directory), StatxAtFlags.None, StatxMask.BasicStats, out StatxBuffer stat).IsSuccess && stat.DevMajor == 0;

    /// <summary>
    /// Limits <paramref name="maxBytes"/> to a tenth of the file system. SQLite needs free space even to delete messages, so a log
    /// that filled the disk by itself could not make room for new ones.
    /// </summary>
    internal static long LimitToFileSystem(string directory, long maxBytes)
    {
        try
        {
            return Math.Min(maxBytes, new DriveInfo(directory).TotalSize / 10);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return maxBytes;
        }
    }
}

/// <summary>A source of this boot in the store.</summary>
internal sealed class StoredSource(LogSource source)
{
    internal LogSource Source { get; } = source;

    internal long Id { get; set; }
}

/// <summary>
/// The messages of all processes in one SQLite database. Any thread can use it, but only one at a time.
/// </summary>
/// <remarks>
/// No failure of the storage reaches the caller. Messages that cannot be written are counted, and the store tells how many once it
/// works again. A damaged database is set aside, and a new one takes its place.
/// </remarks>
internal sealed partial class LogStore : IDisposable
{
    internal const string FileName = "system.db";
    internal const string DamagedSuffix = ".damaged";

    private const int ApplicationId = 0x4D4C4F47; // "MLOG"
    private const int SchemaVersion = 1;
    private const int PageSize = 4096;
    private const long FlushIntervalMs = 10_000;

    internal const string OverwrittenText = "The kernel overwrote unread messages.";

    private const string Schema = """
        CREATE TABLE boot(
            id INTEGER PRIMARY KEY,
            boot_id TEXT NOT NULL UNIQUE,
            started INTEGER NOT NULL,
            kernel TEXT NOT NULL,
            ended INTEGER,
            kernel_sequence INTEGER NOT NULL DEFAULT -1
        ) STRICT;
        CREATE TABLE source(
            id INTEGER PRIMARY KEY,
            boot INTEGER NOT NULL REFERENCES boot(id),
            component TEXT NOT NULL,
            generation TEXT NOT NULL,
            process TEXT NOT NULL,
            pid INTEGER NOT NULL
        ) STRICT;
        CREATE INDEX source_boot ON source(boot);
        CREATE TABLE log(
            id INTEGER PRIMARY KEY,
            source INTEGER NOT NULL REFERENCES source(id),
            time INTEGER NOT NULL,
            monotonic INTEGER NOT NULL,
            level INTEGER NOT NULL,
            logger TEXT NOT NULL,
            event_id INTEGER,
            event TEXT,
            text TEXT NOT NULL,
            exception TEXT,
            properties TEXT
        ) STRICT;
        CREATE INDEX log_source ON log(source, id);
        CREATE INDEX log_warning ON log(source, id) WHERE level >= 4;
        """;

    /// <summary>The same problem is not reported again for ten minutes.</summary>
    private const long ReportIntervalMs = 10 * 60 * 1000;

    private const int MaxReported = 32;

    private readonly LogStoreOptions _options;
    private readonly string _path;
    private readonly long _maxPages;
    private readonly List<StoredSource> _sources = [];
    // The boots that have a copy of their kernel log. Their identifiers are valid GUIDs.
    private readonly List<string> _copiedBoots = [];
    private readonly Queue<KernelLogCopyFile> _imports = [];
    private IEnumerator<long>? _import;
    private readonly ArrayBufferWriter<byte> _json = new();
    private readonly Utf8JsonWriter _jsonWriter;
    private Database? _database;
    private Statement? _insert, _pageCount, _freeCount, _deleteOldest, _lastId;
    private long _boot;
    private long _retryAt;
    private long _lost;
    private int _pending;
    private long _pendingKernelSequence = -1;
    private bool _durable, _pendingError;
    private long? _flushedAt;
    // When each problem was reported.
    private readonly Dictionary<string, long> _reported = [];

    /// <summary>Opens the store. It also works, without storing anything, while the database cannot be opened. The copies of PID 1 are not read yet: see <see cref="ImportNext"/>.</summary>
    internal LogStore(LogStoreOptions options)
    {
        _options = options;
        _jsonWriter = new Utf8JsonWriter(_json, new JsonWriterOptions { SkipValidation = true });
        _path = Path.Combine(options.Directory, FileName);
        _maxPages = Math.Max(options.MaxBytes / PageSize, 64);
        Self = new StoredSource(new LogSource("melody.log", options.Version, "XenoAtom.Melody.LogService", Environment.ProcessId));
        _sources.Add(Self);
        TryOpen(importLater: true);
    }

    /// <summary>The log service as a source.</summary>
    internal StoredSource Self { get; }

    /// <summary>The number of the last message that is stored for good.</summary>
    internal long LastId { get; private set; }

    /// <summary>Messages wait for <see cref="Commit"/>.</summary>
    internal bool HasPending => _pending > 0 || _lost > 0;

    internal long FlushAt { get; private set; } = long.MaxValue;

    // NORMAL commits can be followed by silence. A checkpoint syncs the WAL without
    // manufacturing a log message just to force a FULL commit.
    internal void FlushIfDue(long now)
    {
        if (now < FlushAt) return;
        Commit();
        if (now < FlushAt) return;
        FlushAt = now + _options.RetryDelayMs;
        Run(() =>
        {
            if (_database!.GetInt64("PRAGMA wal_checkpoint(PASSIVE)") != 0) return;
            _flushedAt = Environment.TickCount64;
            FlushAt = long.MaxValue;
        });
    }

    /// <summary>An error waits for <see cref="Commit"/>, which should not be delayed: the machine may be about to fail.</summary>
    internal bool HasPendingError => _pending > 0 && _pendingError;

    /// <summary>Adds a source, or finds it again after a restart of the service.</summary>
    internal StoredSource AddSource(LogSource source)
    {
        var stored = new StoredSource(source);
        _sources.Add(stored);
        Run(() => Register(stored));
        return stored;
    }

    internal void RemoveSource(StoredSource source) => _sources.Remove(source);

    /// <summary>Gets the source of a message of the kernel log. The kernel log does not tell the generation of System.</summary>
    internal static LogSource GetKernelSource(KernelMessage message) => new(message.Component, string.Empty, message.Component switch
    {
        KernelMessage.InitComponent => "init",
        KernelMessage.SystemComponent => "XenoAtom.Melody.System",
        _ => "kernel",
    }, message.ProcessId);

    /// <summary>The number of the kernel log up to which the store has all messages. It stays when they are removed.</summary>
    internal long KernelSequence { get; private set; } = -1;

    internal void Add(StoredSource source, scoped in LogRecord record)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!Begin(record.Level)) break;
                Statement insert = _insert!;
                insert.Bind(1, source.Id);
                insert.Bind(2, ToMicroseconds(record.Timestamp));
                insert.Bind(3, (long)(record.MonotonicTime ?? TimeSpan.Zero).TotalMicroseconds);
                insert.Bind(4, (int)record.Level);
                insert.Bind(5, record.LoggerName);
                bool hasEvent = record.EventId != 0 || record.HasEventName;
                if (hasEvent) insert.Bind(6, record.EventId);
                else insert.BindNull(6);
                if (record.HasEventName) insert.Bind(7, record.EventName);
                else insert.BindNull(7);
                insert.Bind(8, record.Text);
                if (record.HasExceptionText) insert.Bind(9, record.ExceptionText);
                else insert.BindNull(9);
                if (TryFormatProperties(record.Properties)) insert.Bind(10, _json.WrittenSpan);
                else insert.BindNull(10);
                insert.Step();
                _pending++;
                return;
            }
            catch (DatabaseException ex)
            {
                Recover(ex);
            }
        }

        _lost++;
    }

    /// <summary>Adds a message that is not a record.</summary>
    internal void Add(StoredSource source, DateTime time, TimeSpan monotonicTime, LogLevel level, string logger, string text)
    {
        bool added = false;
        Run(() =>
        {
            if (!Begin(level)) return;
            Insert(source, time, monotonicTime, level, logger, text);
            _pending++;
            added = true;
        });
        if (!added) _lost++;
    }

    /// <summary>
    /// Adds messages of the kernel log and the number up to which they are complete, in one transaction. Whatever commits it, a
    /// service that starts again neither loses nor repeats one.
    /// </summary>
    /// <param name="messages">The messages, each with its source.</param>
    /// <param name="bootStart">The time that the messages count from.</param>
    /// <param name="sequence">The number that <see cref="KernelLogReader.Take"/> gave with the messages.</param>
    internal void AddKernel(IReadOnlyList<(StoredSource Source, KernelMessage Message)> messages, DateTime bootStart, long sequence)
    {
        bool added = false;
        Run(() =>
        {
            LogLevel level = LogLevel.Trace;
            int count = 0;
            foreach ((_, KernelMessage message) in messages)
            {
                if (IsStored(message)) continue;
                count++;
                if (message.Level > level) level = message.Level;
            }

            if (count == 0)
            {
                // The rate limit refused them all. The next service must not store them after all: the next commit has their number.
                if (sequence > KernelSequence) _pendingKernelSequence = Math.Max(_pendingKernelSequence, sequence);
            }
            else
            {
                if (!Begin(level)) return;
                foreach ((StoredSource source, KernelMessage message) in messages)
                {
                    // The database may have opened after the reader joined an already committed first line to new continuations.
                    if (message.After(KernelSequence) is { } remaining)
                        Insert(source, bootStart + remaining.Time, remaining.Time, remaining.Level, remaining.Logger, remaining.Text, remaining.EventId, remaining.Exception);
                }

                _pendingKernelSequence = sequence;
                _pending += count;
            }

            added = true;
        });
        if (!added) _lost += messages.Count;

        // The database may only just have reopened, after the server compared the numbers.
        bool IsStored(KernelMessage message) => message.LastSequence <= KernelSequence;
    }

    /// <summary>Adds a message of the service itself.</summary>
    internal void AddOwn(LogLevel level, string text) =>
        Add(Self, DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64), level, "log", text);

    /// <summary>Stores the messages added so far, then removes the oldest ones when there are too many.</summary>
    internal void Commit()
    {
        if (!HasPending) return;
        Run(() =>
        {
            // The final batch may have rolled back. Do not rely on another source writing a message
            // to open a transaction for the loss report.
            if (!_database!.InTransaction && (_lost == 0 || !Begin(LogLevel.Warn))) return;
            if (_lost > 0)
            {
                Insert(Self, DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64), LogLevel.Warn, "log",
                    string.Create(CultureInfo.InvariantCulture, $"{_lost} messages were lost: the log could not be written."));
            }

            if (_pendingKernelSequence >= 0)
            {
                using Statement update = _database.Prepare("UPDATE boot SET kernel_sequence=? WHERE id=?").Bind(1, _pendingKernelSequence).Bind(2, _boot);
                update.Step();
            }

            _database.Execute("COMMIT");
            if (_pendingKernelSequence >= 0) KernelSequence = _pendingKernelSequence;
            _pendingKernelSequence = -1;
            if (_durable)
            {
                _flushedAt = Environment.TickCount64;
                FlushAt = long.MaxValue;
            }
            _lost = 0;
            _pending = 0;
            _pendingError = false;
            ReadLastId();
            RemoveOldest();
        });
    }

    /// <summary>Records that the machine stops as it should, then closes the store.</summary>
    internal void End()
    {
        Commit();
        Run(() =>
        {
            SetDurable(true);
            using (Statement statement = _database!.Prepare("UPDATE boot SET ended=? WHERE id=?").Bind(1, ToMicroseconds(DateTime.UtcNow)).Bind(2, _boot))
            {
                statement.Step();
            }

            _database.Execute("PRAGMA optimize");
        });
        Dispose();
    }

    /// <summary>Closes the store without recording the end of the boot.</summary>
    public void Dispose()
    {
        Commit();
        Close();
    }

    /// <summary>Runs an operation on the database, once more after a failure that could be repaired.</summary>
    private bool Run(Action operation)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!TryOpen()) return false;
            try
            {
                operation();
                return true;
            }
            catch (DatabaseException ex)
            {
                Recover(ex);
            }
        }

        return false;
    }

    // Everything of one transaction is lost with it.
    private void Recover(DatabaseException error)
    {
        Report(error.Message);
        _lost += _pending;
        _pendingKernelSequence = -1;
        _pending = 0;
        _pendingError = false;
        try
        {
            if (error.Code == SQLITE_FULL && _database is not null)
            {
                if (_database.InTransaction) _database.Execute("ROLLBACK");
                DeleteOldest();
                // Registration can have been part of the rolled-back batch. Its rowid could now be
                // reused for a different process, so resolve every live source again before retrying.
                foreach (StoredSource source in _sources) Register(source);
                return;
            }
        }
        catch (DatabaseException ex)
        {
            error = ex;
        }

        Close();
        if (error.Code is SQLITE_CORRUPT or SQLITE_NOTADB) SetAside();
    }

    private bool TryOpen(bool importLater = false)
    {
        if (_database is not null) return true;
        if (Environment.TickCount64 < _retryAt) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                Open();
                // Messages can already wait for a database that opens late. Those of the copies come first, because the store only has one number for all it has of the kernel log.
                while (!importLater && HasImports) ImportCore();
                return true;
            }
            catch (DatabaseException ex)
            {
                Report(ex.Message);
                Close();
                // SQLITE_ERROR is an error of the SQL, which is fixed: a table or a column is missing.
                if (ex.Code is not (SQLITE_CORRUPT or SQLITE_NOTADB or SQLITE_ERROR)) break;
                SetAside();
            }
        }

        _retryAt = Environment.TickCount64 + _options.RetryDelayMs;
        return false;
    }

    private void Open()
    {
        var database = _database = new Database(_path);
        // The exclusive lock must come before WAL: SQLite then needs no shared memory, and no other process can open the file.
        database.Execute(string.Create(CultureInfo.InvariantCulture, $"""
            PRAGMA locking_mode=EXCLUSIVE;
            PRAGMA page_size={PageSize};
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA journal_size_limit=4194304;
            PRAGMA foreign_keys=ON;
            PRAGMA trusted_schema=OFF;
            PRAGMA cell_size_check=ON;
            PRAGMA temp_store=MEMORY;
            PRAGMA max_page_count={_maxPages + _maxPages / 8 + 256};
            """));
        // The default synchronous setting varies between SQLite builds.
        _durable = true;
        _flushedAt = null;
        FlushAt = long.MaxValue;

        if (database.GetInt64("SELECT count(*) FROM sqlite_schema") == 0)
        {
            database.Execute(string.Create(CultureInfo.InvariantCulture, $"BEGIN; {Schema} PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion}; COMMIT"));
        }
        else if (database.GetInt64("PRAGMA application_id") != ApplicationId || database.GetInt64("PRAGMA user_version") != SchemaVersion)
        {
            throw new DatabaseException(SQLITE_NOTADB, "not a log of this version");
        }

        database.Execute("PRAGMA optimize=0x10002");
        _insert = database.Prepare("""
            INSERT INTO log(source, time, monotonic, level, logger, event_id, event, text, exception, properties)
            VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """);
        _pageCount = database.Prepare("PRAGMA page_count");
        _freeCount = database.Prepare("PRAGMA freelist_count");
        _deleteOldest = database.Prepare("DELETE FROM log WHERE id <= (SELECT min(id) + (max(id) - min(id)) / 20 FROM log)");

        _lastId = database.Prepare("SELECT max(id) FROM log");
        ReadLastId();

        // Before the row of a new boot: a query for an earlier boot counts the rows.
        FindCopies();

        // The service can start more than once in a boot.
        using (Statement boot = database.Prepare("""
            INSERT INTO boot(boot_id, started, kernel) VALUES(?, ?, ?)
            ON CONFLICT(boot_id) DO UPDATE SET ended=NULL RETURNING id, kernel_sequence
            """).Bind(1, _options.BootId).Bind(2, ToMicroseconds(DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64))).Bind(3, _options.Kernel))
        {
            while (boot.Step())
            {
                _boot = boot.GetInt64(0);
                KernelSequence = boot.GetInt64(1);
            }
        }

        foreach (StoredSource source in _sources) Register(source);
    }

    /// <summary>Copies of PID 1 wait for <see cref="ImportNext"/>. Until then, the messages of the kernel log must wait too.</summary>
    internal bool HasImports => _imports.Count > 0;

    /// <summary>
    /// Adds a part of what PID 1 copied while no service stored it: a System that never started, or the last messages before a reboot. The copy of this boot has what the kernel may have
    /// overwritten since.
    /// </summary>
    internal void ImportNext()
    {
        Commit();
        try
        {
            if (TryOpen() && HasImports) ImportCore();
        }
        catch (DatabaseException ex)
        {
            Recover(ex);
        }
    }

    private void FindCopies()
    {
        ForgetCopies();
        if (_options.CopyDirectory is null) return;
        List<KernelLogCopyFile> copies = KernelLogCopyFile.List(_options.CopyDirectory, Report);
        foreach (KernelLogCopyFile copy in copies.OrderBy(copy => copy.Header.BootId == _options.BootId))
        {
            KernelLogCopyHeader header = copy.Header;
            _copiedBoots.Add(header.BootId);
            _imports.Enqueue(copy);
            if (header.BootId == _options.BootId) continue;
            using Statement add = _database!.Prepare("INSERT INTO boot(boot_id, started, kernel) VALUES(?, ?, ?) ON CONFLICT DO NOTHING")
                .Bind(1, header.BootId).Bind(2, ToMicroseconds(header.Started)).Bind(3, header.Kernel);
            add.Step();
        }
    }

    private void ForgetCopies()
    {
        _copiedBoots.Clear();
        _imports.Clear();
        _import?.Dispose();
        _import = null;
    }

    private void ImportCore()
    {
        try
        {
            _import ??= Import(_imports.Peek()).GetEnumerator();
            if (_import.MoveNext()) return;
        }
        catch (Exception ex) when (ex is not DatabaseException { Code: SQLITE_CORRUPT or SQLITE_NOTADB })
        {
            // An old message must not prevent the new ones. The next start continues with this copy.
            Report(ex.Message);
            if (_database!.InTransaction) _database.Execute("ROLLBACK");
        }

        _import?.Dispose();
        _import = null;
        _imports.Dequeue();
    }

    /// <returns>After each part, the number up to which the messages are stored. Between two parts, no transaction is open.</returns>
    private IEnumerable<long> Import(KernelLogCopyFile copy)
    {
        // The limit can be lower than before, or the service ended after a commit.
        RemoveOldest();
        KernelLogCopyHeader header = copy.Header;
        long boot = 0, last = -1;
        using (Statement find = _database!.Prepare("SELECT id, kernel_sequence FROM boot WHERE boot_id=?").Bind(1, header.BootId))
        {
            while (find.Step()) (boot, last) = (find.GetInt64(0), find.GetInt64(1));
        }

        foreach ((IReadOnlyList<KernelMessage> messages, long sequence, bool hasGap) in copy.Read(last))
        {
            // Everything of this copy is stored.
            if (sequence <= last) yield break;
            _database.Execute("BEGIN IMMEDIATE");
            // Only for this transaction: RemoveOldest also removes sources without messages.
            var sources = new Dictionary<LogSource, StoredSource>();
            if (hasGap)
            {
                TimeSpan time = messages.Count > 0 ? messages[0].Time : TimeSpan.Zero;
                Insert(GetSource(Self.Source), header.Started + time, time, LogLevel.Warn, "log", OverwrittenText);
            }

            foreach (KernelMessage message in messages)
            {
                Insert(GetSource(GetKernelSource(message)), header.Started + message.Time, message.Time, message.Level, message.Logger, message.Text, message.EventId, message.Exception);
            }

            using (Statement update = _database.Prepare("UPDATE boot SET kernel_sequence=? WHERE id=?").Bind(1, sequence).Bind(2, boot)) update.Step();
            _database.Execute("COMMIT");
            last = sequence;
            if (boot == _boot) KernelSequence = sequence;
            ReadLastId();
            RemoveOldest();
            yield return last;

            StoredSource GetSource(LogSource source)
            {
                if (!sources.TryGetValue(source, out StoredSource? stored)) sources.Add(source, stored = new StoredSource(source) { Id = FindOrAddSource(boot, source) });
                return stored;
            }
        }
    }

    private void Register(StoredSource stored) => stored.Id = FindOrAddSource(_boot, stored.Source);

    private long FindOrAddSource(long boot, LogSource source)
    {
        using Statement find = _database!.Prepare("SELECT id FROM source WHERE boot=? AND component=? AND generation=? AND process=? AND pid=?")
            .Bind(1, boot).Bind(2, source.Component).Bind(3, source.Version).Bind(4, source.Process).Bind(5, source.ProcessId);
        if (find.StepOnce(out long id)) return id;

        using Statement add = _database.Prepare("INSERT INTO source(boot, component, generation, process, pid) VALUES(?, ?, ?, ?, ?)")
            .Bind(1, boot).Bind(2, source.Component).Bind(3, source.Version).Bind(4, source.Process).Bind(5, source.ProcessId);
        add.Step();
        return _database.LastInsertedId;
    }

    /// <summary>Starts a transaction, or continues the current one.</summary>
    private bool Begin(LogLevel level)
    {
        if (!TryOpen()) return false;
        // How a commit reaches the disk cannot change within a transaction.
        bool isError = level >= LogLevel.Error;
        if (isError && !_durable && _database!.InTransaction) Commit();
        if (_database is null) return false;
        if (!_database.InTransaction)
        {
            SetDurable(isError || _flushedAt is null || Environment.TickCount64 - _flushedAt >= FlushIntervalMs);
            _database.Execute("BEGIN IMMEDIATE");
            if (!_durable && _flushedAt is long last) FlushAt = last + FlushIntervalMs;
        }

        _pendingError |= isError;
        return true;
    }

    // NORMAL never damages the database, but a power failure or a panic of the kernel can undo the last commits, those of about 30
    // seconds with the defaults of Linux. FULL waits for the disk.
    private void SetDurable(bool durable)
    {
        if (_durable == durable) return;
        _database!.Execute(durable ? "PRAGMA synchronous=FULL" : "PRAGMA synchronous=NORMAL");
        _durable = durable;
    }

    private void Insert(StoredSource source, DateTime time, TimeSpan monotonicTime, LogLevel level, string logger, string text, int? eventId = null, string? exception = null)
    {
        Statement insert = _insert!;
        insert.Bind(1, source.Id).Bind(2, ToMicroseconds(time)).Bind(3, (long)monotonicTime.TotalMicroseconds).Bind(4, (int)level).Bind(5, logger);
        if (eventId is int id) insert.Bind(6, id);
        else insert.BindNull(6);
        insert.BindNull(7).Bind(8, text).Bind(9, exception).BindNull(10).Step();
    }

    // SQLite uses the freed pages again, so the file keeps its size without a vacuum.
    private void RemoveOldest()
    {
        bool removed = false;
        for (int i = 0; i < 20 && UsedPages() > _maxPages; i++)
        {
            DeleteOldest();
            removed = true;
        }

        if (!removed) return;
        string live = string.Join(',', _sources.Select(static source => source.Id));
        // Without its row, the copy of a boot would be read again, as a new boot.
        string copied = string.Join(',', _copiedBoots.Select(static boot => $"'{boot}'"));
        _database!.Execute(string.Create(CultureInfo.InvariantCulture, $"""
            BEGIN IMMEDIATE;
            DELETE FROM source WHERE id NOT IN ({live}) AND NOT EXISTS (SELECT 1 FROM log WHERE log.source = source.id);
            DELETE FROM boot WHERE id <> {_boot} AND boot_id NOT IN ({copied}) AND NOT EXISTS (SELECT 1 FROM source WHERE source.boot = boot.id);
            COMMIT
            """));
    }

    // A share of the store and not a number of messages, whose size varies: the latest ones must stay.
    private void DeleteOldest() => _deleteOldest!.Step();

    private void ReadLastId()
    {
        _lastId!.StepOnce(out long id);
        LastId = id;
    }

    private long UsedPages()
    {
        _pageCount!.StepOnce(out long pages);
        _freeCount!.StepOnce(out long free);
        return pages - free;
    }

    private bool TryFormatProperties(LogRecordProperties properties)
    {
        _json.ResetWrittenCount();
        Utf8JsonWriter json = _jsonWriter;
        json.Reset();
        bool any = false;
        foreach (LogRecordProperty property in properties)
        {
            if (!any) json.WriteStartObject();
            any = true;
            json.WritePropertyName(property.Name);
            switch (property.Kind)
            {
                case LogPropertyKind.Null: json.WriteNullValue(); break;
                case LogPropertyKind.Boolean when property.TryGetValue(out bool value): json.WriteBooleanValue(value); break;
                case LogPropertyKind.Integer when property.TryGetValue(out long value): json.WriteNumberValue(value); break;
                case LogPropertyKind.FloatingPoint when property.TryGetValue(out double value) && double.IsFinite(value): json.WriteNumberValue(value); break;
                default: json.WriteStringValue(property.Value); break;
            }
        }

        if (any) json.WriteEndObject();
        json.Flush();
        return any;
    }

    private void Close()
    {
        _insert?.Dispose();
        _pageCount?.Dispose();
        _freeCount?.Dispose();
        _deleteOldest?.Dispose();
        _lastId?.Dispose();
        _insert = _pageCount = _freeCount = _deleteOldest = _lastId = null;
        ForgetCopies();
        _database?.Dispose();
        _database = null;
    }

    // Only after the connection is closed. The write-ahead log belongs to the database: one without the other is damaged.
    private void SetAside()
    {
        _epoch++;
        try
        {
            foreach (string suffix in (ReadOnlySpan<string>)["", "-wal"])
            {
                File.Delete(_path + DamagedSuffix + suffix);
                if (File.Exists(_path + suffix)) File.Move(_path + suffix, _path + DamagedSuffix + suffix);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(ex.Message);
        }
    }

    /// <summary>Tells why the log does not work, or not well. System connects the error output to the kernel log.</summary>
    private void Report(string problem)
    {
        // Its line in the kernel log is a message that the log stores too. When this fails, the problem would report itself again and again.
        long now = Environment.TickCount64;
        if (_reported.TryGetValue(problem, out long reported) && now - reported < ReportIntervalMs) return;
        if (_reported.Count >= MaxReported) _reported.Clear();
        _reported[problem] = now;
        (_options.OnProblem ?? Console.Error.WriteLine)($"melody.log: {problem}");
    }

    private static long ToMicroseconds(DateTime time) => (long)(time - DateTime.UnixEpoch).TotalMicroseconds;
}
