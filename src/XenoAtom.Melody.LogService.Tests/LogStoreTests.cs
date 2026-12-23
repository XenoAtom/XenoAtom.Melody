// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Text;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Tests;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService.Tests;

[TestClass]
public sealed class LogStoreTests
{
    private static readonly LogSource Init = new("melody.init", "", "init", 1);
    private readonly string _directory = Directory.CreateTempSubdirectory("melody-log-").FullName;

    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        // Windows and macOS have a SQLite library of their own.
        if (OperatingSystem.IsWindows()) Database.LibraryName = "winsqlite3.dll";
        else if (OperatingSystem.IsMacOS()) Database.LibraryName = "/usr/lib/libsqlite3.dylib";
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public void AMessageKeepsAllItsParts()
    {
        using var log = new TestLog();
        LogManager.GetLogger("network").Error(new LogEventId(42, "LinkLost"), new InvalidOperationException("no carrier"),
            new LogProperties { { "Attempts", 3 }, { "Final", true } }, "The link eth0 is down.");
        using LogStore store = Open("boot-1");
        StoredSource source = store.AddSource(Init);
        Assert.AreEqual(OperationStatus.Done, LogRecord.Read(SystemLog.GetRecentRecords(), out LogRecord record, out _));

        store.Add(source, in record);
        store.Dispose();

        using var database = new Database(FilePath);
        using Statement row = database.Prepare("SELECT level, logger, event_id, event, text, exception, properties, abs(time - unixepoch() * 1000000) < 60000000 FROM log");
        Assert.IsTrue(row.Step());
        Assert.AreEqual((long)LogLevel.Error, row.GetInt64(0));
        Assert.AreEqual("network", row.GetText(1));
        Assert.AreEqual(42, row.GetInt64(2));
        Assert.AreEqual("LinkLost", row.GetText(3));
        Assert.AreEqual("The link eth0 is down.", row.GetText(4));
        StringAssert.Contains(row.GetText(5), "no carrier");
        Assert.AreEqual("""{"Attempts":3,"Final":true}""", row.GetText(6));
        Assert.AreEqual(1, row.GetInt64(7), "The time is the one of the message.");
    }

    [TestMethod]
    public void ADelayedSourceCannotHideLaterMessages()
    {
        using LogStore store = Open("boot-1");
        StoredSource init = store.AddSource(Init);
        StoredSource other = store.AddSource(new LogSource("other", "", "other", 2));
        Add(store, init, 6000, LogLevel.Error, "latest");
        for (int i = 0; i < 5000; i++) Add(store, other, i, LogLevel.Info, "older");

        string[] lines = store.QueryLines(0, 2);
        StringAssert.EndsWith(lines[^1], "latest");
    }

    [TestMethod]
    public void AQueryShowsTheLatestMessagesInTheOrderOfTheirTime()
    {
        using LogStore store = Open("boot-1");
        StoredSource init = store.AddSource(Init);
        StoredSource kernel = store.AddSource(new LogSource("kernel", "", "kernel", 0));
        Add(store, init, 5, LogLevel.Info, "five");
        Add(store, init, 6, LogLevel.Warn, "six");
        // The kernel log arrives later, in one block.
        Add(store, kernel, 4, LogLevel.Error, "four");
        Add(store, kernel, 1, LogLevel.Info, "one");

        string[] all = store.QueryLines(0, 3);
        string[] warnings = store.QueryLines(0, 100, LogLevel.Warn);

        StringAssert.EndsWith(all[0], "is running.");
        CollectionAssert.AreEqual(new[] { "four", "five", "six" }, all.Skip(1).Select(static line => line.Split(' ')[^1]).ToArray());
        CollectionAssert.AreEqual(new[] { "four", "six" }, warnings.Skip(1).Select(static line => line.Split(' ')[^1]).ToArray());
        StringAssert.Contains(all[1], "[ERR] [kernel]");
    }

    [TestMethod]
    [DataRow(true, "ended normally.")]
    [DataRow(false, "did not end normally.")]
    public void TheBootBeforeTellsHowItEnded(bool stopped, string expected)
    {
        using (LogStore first = Open("boot-1"))
        {
            Add(first, first.AddSource(Init), 1, LogLevel.Info, "from-before");
            if (stopped) first.End();
        }

        using LogStore second = Open("boot-2");
        Add(second, second.AddSource(Init), 1, LogLevel.Info, "from-now");

        string[] lines = second.QueryLines(-1, 100);
        StringAssert.EndsWith(lines[0], expected);
        Assert.HasCount(2, lines);
        StringAssert.EndsWith(lines[1], "from-before");
        CollectionAssert.AreEqual(new[] { "The log has no such boot." }, second.QueryLines(-2, 100));
    }

    [TestMethod]
    public void ARestartInTheSameBootContinuesTheSameSources()
    {
        using (LogStore first = Open("boot-1")) Add(first, first.AddSource(Init), 7, LogLevel.Info, "first");

        using LogStore second = Open("boot-1");
        StoredSource source = second.AddSource(Init);
        Add(second, source, 8, LogLevel.Info, "second");
        Assert.HasCount(3, second.QueryLines(0, 100));
        second.Dispose();

        using var database = new Database(FilePath);
        Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM boot"));
        Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM source WHERE component='melody.init'"));
    }

    [TestMethod]
    public void ARestartContinuesTheKernelLogAfterTheLastCommit()
    {
        var reader = new KernelLogReader();
        using (LogStore first = Open("boot-1"))
        {
            Read(reader, "14,0,1,-;melody-init: [boot] #1 stored", "14,1,1,-;melody-init: open");
            AddKernel(first, reader, all: false);
            // An error commits what waits. The message that is still open must not be before the number of this commit.
            Add(first, first.AddSource(Init), 1, LogLevel.Info, "ordinary");
            Read(reader, "3,2,1,-;an error of the kernel");
            AddKernel(first, reader, all: false);
            first.AddOwn(LogLevel.Error, "an error");
            first.Commit();
            Assert.AreEqual(0, first.KernelSequence);
        }

        // The service was killed: a new reader gets everything after this number again.
        using LogStore second = Open("boot-1");
        Assert.AreEqual(0, second.KernelSequence);
        reader = new KernelLogReader();
        Read(reader, "14,1,1,-;melody-init: open", "3,2,1,-;an error of the kernel", "14,3,1,-;melody-init:     its line");
        AddKernel(second, reader, all: true);
        second.Commit();
        Assert.AreEqual(3, second.KernelSequence);
        string text = string.Join('\n', second.QueryLines(0, 100));
        foreach (string expected in (string[])["[melody.init] [boot] #1 stored", "[melody.init] open\n    its line", "[kernel] an error of the kernel"])
            Assert.HasCount(2, text.Split(expected), expected);
    }

    [TestMethod]
    public void MessagesOfTheKernelLogAreNotStoredTwiceWhenTheDatabaseOpensLate()
    {
        using (LogStore first = Open("boot-1"))
        {
            var reader = new KernelLogReader();
            Read(reader, "6,0,1,-;zero", "6,1,1,-;one");
            AddKernel(first, reader, all: true);
        }

        string moved = _directory + "-moved";
        Directory.Move(_directory, moved);
        using var second = new LogStore(new LogStoreOptions(_directory, 1024 * 1024, "boot-1", "6.0", RetryDelayMs: 0));
        Assert.AreEqual(-1, second.KernelSequence);
        var again = new KernelLogReader();
        Read(again, "6,0,1,-;zero", "6,1,1,-;one", "6,2,1,-;two");
        Directory.Move(moved, _directory);
        AddKernel(second, again, all: true);
        second.Commit();
        Assert.AreEqual(2, second.KernelSequence);
        CollectionAssert.AreEqual(new[] { "zero", "one", "two" },
            second.QueryLines(0, 100).Where(static line => line.Contains("[kernel]", StringComparison.Ordinal)).Select(static line => line.Split(' ')[^1]).ToArray());
    }

    [TestMethod]
    public void AProblemThatStaysIsReportedOnce()
    {
        var problems = new List<string>();
        using var store = new LogStore(new LogStoreOptions(Path.Combine(_directory, "missing"), 1024 * 1024, "boot-1", "6.0", RetryDelayMs: 0, OnProblem: problems.Add));
        for (int i = 0; i < 100; i++)
        {
            store.AddOwn(LogLevel.Error, "not stored");
            store.Commit();
        }

        Assert.AreEqual("melody.log: SQLite error 14: unable to open database file", problems.Single());
    }

    [TestMethod]
    public void ImportTrimmingKeepsTheRunningBootSequenceWithoutItsCopy()
    {
        const string oldBoot = "3f0c2a5e-8d1b-4c60-9a57-0b7e4d1c2f33";
        using (LogStore old = Open(oldBoot)) old.AddOwn(LogLevel.Info, "previous boot");
        using (LogStore first = Open("current-boot"))
        {
            var reader = new KernelLogReader();
            Read(reader, "6,99,1,-;already-stored");
            AddKernel(first, reader, all: true);
        }

        // The current copy may be absent after a full disk or a failed mount. An older copy still needs importing.
        string copies = Directory.CreateDirectory(Path.Combine(_directory, "copies")).FullName;
        string text = new('x', 150);
        File.WriteAllText(Path.Combine(copies, oldBoot + KernelLogCopyHeader.Extension),
            new KernelLogCopyHeader(oldBoot, "test", 1797969600000).Format() +
            string.Concat(Enumerable.Range(0, 6000).Select(i => $"6,{i},{i},-;record-{i} {text}\n")));
        using LogStore next = LogStoreText.OpenWithImports(new LogStoreOptions(_directory, 256 * 1024, "current-boot", "6.0", CopyDirectory: copies));
        Assert.AreEqual(99, next.KernelSequence, "Import must not remove the running boot when its last messages are trimmed.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void ADelayedDatabaseOpenDoesNotRepeatCommittedMessageLines(int lastCommitted)
    {
        string[] records =
        [
            "11,0,1,-;melody-system[604]: first-line",
            "11,1,2,-;melody-system[604]:     second-line",
            "11,2,3,-;melody-system[604]:     third-line",
        ];
        using (LogStore first = Open("boot-1"))
        {
            var reader = new KernelLogReader();
            Read(reader, records[..(lastCommitted + 1)]);
            AddKernel(first, reader, all: true);
        }

        string moved = _directory + "-moved";
        Directory.Move(_directory, moved);
        using var delayed = new LogStore(new LogStoreOptions(_directory, 1024 * 1024, "boot-1", "6.0", RetryDelayMs: 0));
        Assert.AreEqual(-1, delayed.KernelSequence);
        var again = new KernelLogReader();
        Read(again, records);
        Directory.Move(moved, _directory);
        AddKernel(delayed, again, all: true);

        string log = string.Join('\n', delayed.QueryLines(0, 100));
        foreach (string line in new[] { "first-line", "second-line", "third-line" })
            Assert.AreEqual(1, log.Split(line).Length - 1, log);
        Assert.AreEqual(2, delayed.KernelSequence);
    }

    [TestMethod]
    public void MessagesOverTheLimitAreNotStoredByTheNextService()
    {
        using (LogStore first = Open("boot"))
        {
            var reader = new KernelLogReader();
            Read(reader, "6,0,1,-;stored");
            AddKernel(first, reader, all: true);

            // The rate limit refused all messages up to this one, and the service says so.
            first.AddKernel([], DateTime.UtcNow, 12_000);
            first.AddOwn(LogLevel.Warn, "messages were left out");
        }

        using LogStore second = Open("boot");
        Assert.AreEqual(12_000, second.KernelSequence);
    }

    [TestMethod]
    public void AKernelBatchThatDoesNotFitIsStoredAfterOldMessagesWereRemoved()
    {
        using LogStore store = Open("boot-1", 256 * 1024);
        StoredSource source = store.AddSource(Init);
        string text = new('x', 1000);
        for (int i = 0; i < 1500; i++)
        {
            Add(store, source, i, LogLevel.Info, text);
            if (i % 50 == 0) store.Commit();
        }

        store.Commit();
        for (int i = 0; i < 1000; i++) Add(store, source, i, LogLevel.Info, text);
        var reader = new KernelLogReader();
        for (int i = 0; i < 100; i++) Read(reader, $"6,{i},9000000000,-;{i:D3}-{text}");
        AddKernel(store, reader, all: true);
        store.Commit();
        Assert.AreEqual(99, store.KernelSequence);
        string[] lines = store.QueryLines(0, 1000);
        Assert.HasCount(100, lines.Where(static line => line.Contains("[kernel]", StringComparison.Ordinal)).ToArray());
        Assert.HasCount(1, lines.Where(static line => line.Contains("messages were lost", StringComparison.Ordinal)).ToArray(), "This test needs a full store.");
    }

    [TestMethod]
    public void AnErrorAsksForACommitAtOnce()
    {
        using LogStore store = Open("boot-1");
        StoredSource source = store.AddSource(Init);
        Add(store, source, 1, LogLevel.Info, "info");
        Assert.IsTrue(store.HasPending);
        Assert.IsFalse(store.HasPendingError);
        Add(store, source, 2, LogLevel.Error, "error");
        Assert.IsTrue(store.HasPendingError);
        store.Commit();
        Assert.IsFalse(store.HasPending);
    }

    [TestMethod]
    public void AnIdleLogStillFlushesTheLastNormalCommit()
    {
        using LogStore store = Open("boot-1");
        long start = Environment.TickCount64;
        store.AddOwn(LogLevel.Info, "first");
        store.Commit();
        Assert.AreEqual(long.MaxValue, store.FlushAt);
        store.AddOwn(LogLevel.Info, new string('x', 64 * 1024));
        store.Commit();

        long deadline = store.FlushAt;
        Assert.IsGreaterThanOrEqualTo(start + 10_000, deadline);
        Assert.IsLessThanOrEqualTo(Environment.TickCount64 + 10_000, deadline);
        long before = new FileInfo(FilePath).Length;
        store.FlushIfDue(deadline - 1);
        Assert.AreEqual(before, new FileInfo(FilePath).Length);
        store.FlushIfDue(deadline);
        Assert.AreEqual(long.MaxValue, store.FlushAt);
        Assert.IsGreaterThan(before, new FileInfo(FilePath).Length, "The checkpoint reached the database file.");

        store.AddOwn(LogLevel.Info, "ordinary");
        store.Commit();
        store.AddOwn(LogLevel.Error, "urgent");
        store.Commit();
        Assert.AreEqual(long.MaxValue, store.FlushAt, "A FULL error commit also flushed the preceding messages.");
    }

    [TestMethod]
    public void TheOldestMessagesGoFirst()
    {
        const long MaxBytes = 1024 * 1024;
        string text = new('x', 1000);
        using (LogStore first = Open("boot-1", MaxBytes)) Add(first, first.AddSource(Init), 1, LogLevel.Info, "the-oldest");
        using (LogStore store = Open("boot-2", MaxBytes))
        {
            StoredSource source = store.AddSource(Init);
            for (int i = 0; i < 5000; i++)
            {
                Add(store, source, i, LogLevel.Info, text);
                if (i % 100 == 0) store.Commit();
            }

            Add(store, source, 5000, LogLevel.Info, "the-newest");
        }

        Assert.IsLessThan(MaxBytes * 2, new FileInfo(FilePath).Length);
        using var database = new Database(FilePath);
        Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM boot"), "A boot without messages goes with them.");
        Assert.IsGreaterThan(100, database.GetInt64("SELECT count(*) FROM log"));
        Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM log WHERE text='the-newest'"));
        Assert.AreEqual("ok", GetText(database, "PRAGMA integrity_check"));
    }

    [TestMethod]
    public void AFollowerThatIsTooSlowLearnsThatItMissedMessages()
    {
        using LogStore store = Open("boot-1", 256 * 1024);
        StoredSource source = store.AddSource(Init);
        Add(store, source, 0, LogLevel.Info, "first");
        LogSearch search = store.BeginSearch(new LogQuery());
        long last = search.LastId;
        Add(store, source, 1, LogLevel.Info, "second");
        store.Commit();
        Assert.AreEqual("second", store.ReadNewEntries(search, ref last).Single().Text);
        Assert.IsEmpty(store.ReadNewEntries(search, ref last));

        string text = new('x', 1000);
        for (int i = 0; i < 1500; i++)
        {
            Add(store, source, i, LogLevel.Info, text);
            if (i % 50 == 0) store.Commit();
        }

        store.Commit();
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, Assert.ThrowsExactly<JsonRpcException>(() => store.ReadNewEntries(search, ref last)).Code);
    }

    [TestMethod]
    public void AFullTransactionCannotReassignASource()
    {
        using LogStore store = Open("boot-1", 256 * 1024);
        store.AddOwn(LogLevel.Info, "service started");
        StoredSource init = store.AddSource(Init);
        // Force SQLITE_FULL after the source row has been inserted into the current batch.
        store.AddOwn(LogLevel.Info, new string('x', 2 * 1024 * 1024));
        StoredSource other = store.AddSource(new LogSource("other", "", "other", 2));
        Add(store, init, 1, LogLevel.Info, "from-init");
        Add(store, other, 2, LogLevel.Info, "from-other");

        string[] lines = store.QueryLines(0, 10);
        Assert.IsTrue(lines.Any(static line => line.EndsWith("[melody.init] [test] from-init", StringComparison.Ordinal)));
        Assert.IsTrue(lines.Any(static line => line.EndsWith("[other] [test] from-other", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void AFailedLastWriteStillLeavesALossReport()
    {
        using (LogStore store = Open("boot-1", 256 * 1024))
        {
            store.AddOwn(LogLevel.Info, new string('x', 2 * 1024 * 1024));
            Assert.IsTrue(store.HasPending, "The service needs to wake even if no more messages arrive.");
            store.End();
        }

        using var database = new Database(FilePath);
        Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM log WHERE text LIKE '1 messages were lost:%'"));
    }

    [TestMethod]
    public void ABatchLargerThanTheStoreLosesMessagesButNotTheStore()
    {
        using LogStore store = Open("boot-1", 256 * 1024);
        StoredSource source = store.AddSource(Init);
        string text = new('x', 10_000);
        for (int i = 0; i < 1000; i++) Add(store, source, i, LogLevel.Info, text);
        Add(store, source, 1000, LogLevel.Info, "the-newest");

        string[] lines = store.QueryLines(0, 1000);
        Assert.IsTrue(lines.Any(static line => line.EndsWith("the-newest", StringComparison.Ordinal)));
        Assert.IsTrue(lines.Any(static line => line.Contains("messages were lost", StringComparison.Ordinal)));
        Assert.IsFalse(File.Exists(FilePath + LogStore.DamagedSuffix));
    }

    [TestMethod]
    [DataRow("this is not a database, but it is longer than the header of one: xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [DataRow(null)]
    public void AForeignOrDamagedDatabaseIsSetAside(string? content)
    {
        if (content is not null)
        {
            File.WriteAllText(FilePath, content);
        }
        else
        {
            using var other = new Database(FilePath);
            other.Execute("CREATE TABLE other(id INTEGER)");
        }

        using LogStore store = Open("boot-1");
        Add(store, store.AddSource(Init), 1, LogLevel.Info, "stored");
        StringAssert.EndsWith(store.QueryLines(0, 100).Last(), "stored");
        Assert.IsTrue(File.Exists(FilePath + LogStore.DamagedSuffix));
    }

    [TestMethod]
    [DataRow("DROP TABLE log")]
    [DataRow("ALTER TABLE boot DROP COLUMN kernel_sequence")]
    public void AMissingTableOrColumnDoesNotDisableLoggingForever(string change)
    {
        using (LogStore store = Open("boot-1")) store.AddOwn(LogLevel.Info, "old");
        using (var database = new Database(FilePath)) database.Execute(change);
        using LogStore next = Open("boot-2");
        next.AddOwn(LogLevel.Info, "new");
        StringAssert.EndsWith(next.QueryLines(0, 10).Last(), "new");
        Assert.IsTrue(File.Exists(FilePath + LogStore.DamagedSuffix));
    }

    [TestMethod]
    public void AFailedBindDoesNotKeepTheDatabaseLocked()
    {
        using (var database = new Database(FilePath))
        {
            database.Execute("CREATE TABLE sample(id INTEGER); BEGIN EXCLUSIVE");
            Assert.Throws<DatabaseException>(() =>
            {
                using Statement insert = database.Prepare("INSERT INTO sample VALUES(?)").Bind(2, 1);
            });
        }

        using var reopened = new Database(FilePath);
        Assert.AreEqual(0, reopened.GetInt64("SELECT count(*) FROM sample"));
    }

    [TestMethod]
    public void ADatabaseSymlinkCannotRedirectTheLog()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Needs Linux.");
        string target = Path.Combine(_directory, "other");
        File.CreateSymbolicLink(FilePath, target);
        using (LogStore store = Open("boot-1")) store.AddOwn(LogLevel.Info, "private");
        Assert.IsFalse(File.Exists(target));
    }

    [TestMethod]
    public void ACorruptBootTimeDoesNotCrashAQuery()
    {
        using (LogStore store = Open("boot-1")) store.AddOwn(LogLevel.Info, "from-before");
        using (var database = new Database(FilePath)) database.Execute("UPDATE boot SET started=9223372036854775807");
        using LogStore next = Open("boot-2");
        StringAssert.EndsWith(next.QueryLines(-1, 10).Last(), "from-before");
    }

    [TestMethod]
    public void DamageFoundWhileRunningStartsANewDatabase()
    {
        string text = new('x', 1000);
        using (LogStore first = Open("boot-1"))
        {
            StoredSource source = first.AddSource(Init);
            for (int i = 0; i < 2000; i++) Add(first, source, i, LogLevel.Info, text);
        }

        // Everything but the first page, which opening the database reads.
        using (FileStream file = File.OpenWrite(FilePath))
        {
            file.Position = 4096;
            file.Write(Enumerable.Repeat((byte)0xA5, (int)file.Length - 4096).ToArray());
        }

        using LogStore store = Open("boot-2");
        Add(store, store.AddSource(Init), 1, LogLevel.Info, "stored");
        StringAssert.EndsWith(store.QueryLines(0, 100).Last(), "stored");
        Assert.IsTrue(File.Exists(FilePath + LogStore.DamagedSuffix));
    }

    [TestMethod]
    public void WithoutADirectoryNothingFails()
    {
        using var store = new LogStore(new LogStoreOptions(Path.Combine(_directory, "missing"), 1024 * 1024, "boot-1", "6.0"));
        Add(store, store.AddSource(Init), 1, LogLevel.Error, "lost");
        store.Commit();
        CollectionAssert.AreEqual(new[] { "The log cannot be read." }, store.QueryLines(0, 100));
        store.End();
    }

    [TestMethod]
    public void ALogContinuesOnceAFullDiskHasSpaceAgain()
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess) Assert.Inconclusive("Needs Linux and root, to mount a small file system.");
        const long MaxBytes = 16 * 1024 * 1024;
        Run("mount", "-t", "tmpfs", "-o", "size=8m", "tmpfs", _directory);
        try
        {
            Assert.AreEqual(8 * 1024 * 1024 / 10, LogStoreOptions.LimitToFileSystem(_directory, MaxBytes));
            using var store = new LogStore(new LogStoreOptions(_directory, MaxBytes, "boot-1", "6.0", RetryDelayMs: 0));
            StoredSource source = store.AddSource(Init);
            Add(store, source, 1, LogLevel.Info, "before");
            store.Commit();

            string other = Path.Combine(_directory, "other");
            Assert.ThrowsExactly<IOException>(() =>
            {
                using FileStream file = File.Create(other, bufferSize: 0);
                while (true) file.Write(new byte[4096]);
            });
            string text = new('x', 1000);
            for (int i = 0; i < 1000; i++) Add(store, source, 2, LogLevel.Info, text);
            store.Commit();
            Assert.IsTrue(store.HasPending, "The loss is not reported yet.");

            File.Delete(other);
            Add(store, source, 3, LogLevel.Info, "after");
            string[] lines = store.QueryLines(0, 1000);
            foreach (string expected in (string[])["before", "after", "messages were lost: the log could not be written."])
                Assert.IsTrue(lines.Any(line => line.EndsWith(expected, StringComparison.Ordinal)), expected);
            Assert.IsFalse(File.Exists(FilePath + LogStore.DamagedSuffix));
        }
        finally
        {
            Run("umount", _directory);
        }

        static void Run(string program, params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(program, arguments);
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, program);
        }
    }

    private string FilePath => Path.Combine(_directory, LogStore.FileName);

    private LogStore Open(string bootId, long maxBytes = 16 * 1024 * 1024) => new(new LogStoreOptions(_directory, maxBytes, bootId, "6.0"));

    private static void Add(LogStore store, StoredSource source, int seconds, LogLevel level, string text) =>
        store.Add(source, DateTime.UtcNow, TimeSpan.FromSeconds(seconds), level, "test", text);

    private static void Read(KernelLogReader reader, params string[] records)
    {
        foreach (string data in records)
        {
            Assert.IsTrue(KernelRecord.TryParse(Encoding.UTF8.GetBytes(data), out KernelRecord record));
            reader.Add(in record, now: 0);
        }
    }

    private static void AddKernel(LogStore store, KernelLogReader reader, bool all)
    {
        IReadOnlyList<KernelMessage> messages = reader.Take(now: 0, all, out long sequence);
        if (messages.Count == 0) return;
        store.AddKernel([.. messages.Select(message => (store.AddSource(LogStore.GetKernelSource(message)), message))], DateTime.UnixEpoch, sequence);
    }

    private static string? GetText(Database database, string sql)
    {
        using Statement statement = database.Prepare(sql);
        return statement.Step() ? statement.GetText(0) : null;
    }
}
