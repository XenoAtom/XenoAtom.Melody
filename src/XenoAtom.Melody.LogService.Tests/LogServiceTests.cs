// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Services.Testing;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>The service with its loop and its clients. Without sockets, its own messages are the ones to store, so most of this also runs on Windows.</summary>
[TestClass]
public sealed class LogServiceTests
{
    private const string Boot = "boot-2";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly string _directory = Directory.CreateTempSubdirectory("melody-log-service-").FullName;

    [TestInitialize]
    public void Initialize()
    {
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(TextWriter.Null));
    }

    [TestCleanup]
    public void Cleanup()
    {
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task OwnMessages_AreInTheLog_AndAQueryDoesNotMissThem()
    {
        await using TestMachine machine = await StartAsync();
        ILog log = machine.Open<ILog>();
        for (int i = 0; i < 20; i++)
        {
            LogManager.GetLogger("library").Info($"message {i}");
            LogEntry last = (await ReadAsync(log.QueryAsync(new LogQuery(Count: 1))))[0];
            Assert.AreEqual($"message {i}", last.Text);
            Assert.AreEqual("library", last.Logger);
            Assert.AreEqual("melody.log", last.Component);
            Assert.AreEqual(Environment.ProcessId, last.ProcessId);
        }

        List<LogEntry> all = await ReadAsync(log.QueryAsync(new LogQuery()));
        Assert.AreEqual("The log service started.", all[0].Text);
        // What the service does for a message must not write another one.
        Assert.HasCount(21, all);
    }

    [TestMethod]
    public async Task OwnMessages_FromManyThreads_HaveALimit()
    {
        await using TestMachine machine = await StartAsync();
        Parallel.For(0, 20_000, static i => LogManager.GetLogger("flood").Info($"message {i}"));
        ILog log = machine.Open<ILog>();
        // This one can be lost too, as long as others wait.
        string text;
        do
        {
            LogManager.GetLogger("after").Info("last");
            text = (await ReadAsync(log.QueryAsync(new LogQuery(Count: 1))))[0].Text;
        }
        while (text != "last");
    }

    [TestMethod]
    public async Task Query_GivesTheLatestOfAllSources_InTheOrderOfTheirTime()
    {
        FillStore(static store =>
        {
            StoredSource one = store.AddSource(new LogSource("one", "", "one", 1)), other = store.AddSource(new LogSource("other", "", "other", 2));
            for (int i = 0; i < 3000; i++) Add(store, one, 2 * i, i % 100 == 0 ? LogLevel.Warn : LogLevel.Info, $"{2 * i}");
            // They arrive later, and are older.
            for (int i = 0; i < 3000; i++) Add(store, other, (2 * i) + 1, LogLevel.Info, $"{(2 * i) + 1}");
        });
        await using TestMachine machine = await StartAsync();
        ILog log = machine.Open<ILog>();

        List<LogEntry> latest = await ReadAsync(log.QueryAsync(new LogQuery(Boot: -1, Count: 500)));
        CollectionAssert.AreEqual(Enumerable.Range(5500, 500).Select(static i => $"{i}").ToArray(), latest.Select(static entry => entry.Text).ToArray());
        List<LogEntry> warnings = await ReadAsync(log.QueryAsync(new LogQuery(Boot: -1, LogLevel.Warn, Count: 3)));
        CollectionAssert.AreEqual(new[] { "5400", "5600", "5800" }, warnings.Select(static entry => entry.Text).ToArray());
        List<LogEntry> others = await ReadAsync(log.QueryAsync(new LogQuery(Boot: -1, Component: "other", Count: int.MaxValue)));
        Assert.HasCount(LogStore.MaxCount, others);
        Assert.IsTrue(others.All(static entry => entry.Component == "other"));
    }

    [TestMethod]
    public async Task Query_ThatIsWrong_FailsAndHarmsNothing()
    {
        await using TestMachine machine = await StartAsync();
        ILog log = machine.Open<ILog>();
        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, log.QueryAsync(new LogQuery(Count: 0)));
        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, log.QueryAsync(new LogQuery(Count: int.MinValue)));
        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, log.FollowAsync(new LogQuery(Boot: -1)));
        foreach (int boot in new[] { 1, -1, int.MinValue, int.MaxValue }) await AssertFailsAsync(JsonRpcErrorCodes.NotFound, log.QueryAsync(new LogQuery(boot)));
        foreach (string component in new[] { "", "' OR 1=1 --", "\0", new string('%', 10_000) }) Assert.IsEmpty(await ReadAsync(log.QueryAsync(new LogQuery(Component: component))));
        Assert.IsEmpty(await ReadAsync(log.QueryAsync(new LogQuery(Level: LogLevel.None))));
        Assert.HasCount(1, await ReadAsync(log.QueryAsync(new LogQuery())));
    }

    [TestMethod]
    public async Task Follow_GivesNewMessages_AlsoToASlowClient()
    {
        await using TestMachine machine = await StartAsync();
        ILog log = machine.Open<ILog>();
        Logger logger = LogManager.GetLogger("test");
        using var cancellation = new CancellationTokenSource(s_timeout);
        await using IAsyncEnumerator<LogEntry> slow = log.FollowAsync(new LogQuery(Level: LogLevel.Warn), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        logger.Warn("0");
        Assert.IsTrue(await slow.MoveNextAsync());
        Assert.AreEqual("0", slow.Current.Text);

        // More than its connection holds, while it asks for nothing. Others do not notice it.
        for (int i = 1; i <= 2000; i++)
        {
            logger.Warn($"{i}");
            logger.Info("another");
            if (i % 100 == 0) Assert.AreEqual($"{i}", (await ReadAsync(log.QueryAsync(new LogQuery(Level: LogLevel.Warn, Count: 1))))[0].Text);
        }

        long last = slow.Current.Id;
        for (int i = 1; i <= 2000; i++)
        {
            Assert.IsTrue(await slow.MoveNextAsync());
            Assert.AreEqual($"{i}", slow.Current.Text);
            Assert.IsGreaterThan(last, slow.Current.Id);
            last = slow.Current.Id;
        }

        Task<bool> next = slow.MoveNextAsync().AsTask();
        await Task.Delay(100, cancellation.Token);
        Assert.IsFalse(next.IsCompleted);
        logger.Warn("new");
        Assert.IsTrue(await next);
        Assert.AreEqual("new", slow.Current.Text);
    }

    [TestMethod]
    public async Task Follow_GivesAMessageSoon()
    {
        await using TestMachine machine = await StartAsync();
        Logger logger = LogManager.GetLogger("test");
        using var cancellation = new CancellationTokenSource(s_timeout);
        await using IAsyncEnumerator<LogEntry> entries = machine.Open<ILog>().FollowAsync(new LogQuery(Level: LogLevel.Warn), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var fastest = TimeSpan.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            Task<bool> next = entries.MoveNextAsync().AsTask();
            long start = Stopwatch.GetTimestamp();
            logger.Warn($"{i}");
            Assert.IsTrue(await next);
            TimeSpan time = Stopwatch.GetElapsedTime(start);
            if (i > 0 && time < fastest) fastest = time; // The first one can also come with those that were there before.
        }

        Assert.IsLessThan(TimeSpan.FromMilliseconds(500), fastest);
    }

    [TestMethod]
    public async Task Follow_HasALimitForEachClient()
    {
        await using TestMachine machine = await StartAsync();
        ILog log = machine.Open<ILog>();
        using var cancellation = new CancellationTokenSource(s_timeout);
        var streams = new List<IAsyncEnumerator<LogEntry>>();
        for (int i = 0; i < LogService.MaxReadersOfClient; i++)
        {
            streams.Add(log.FollowAsync(new LogQuery(), cancellation.Token).GetAsyncEnumerator(cancellation.Token));
            Assert.IsTrue(await streams[^1].MoveNextAsync());
        }

        await AssertFailsAsync(JsonRpcErrorCodes.Exhausted, log.QueryAsync(new LogQuery()));
        ILog other = machine.Open<ILog>(new ServiceCaller("other", 1001, ["melody.log/read"]));
        Assert.HasCount(1, await ReadAsync(other.QueryAsync(new LogQuery())));
        foreach (IAsyncEnumerator<LogEntry> stream in streams) await stream.DisposeAsync();

        // The service hears of the end a moment later.
        while (true)
        {
            try
            {
                Assert.HasCount(1, await ReadAsync(log.QueryAsync(new LogQuery())));
                break;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Exhausted)
            {
                await Task.Delay(10, cancellation.Token);
            }
        }
    }

    [TestMethod]
    public async Task ListBoots_GivesTheCurrentOneFirst()
    {
        FillStore(static store => store.AddOwn(LogLevel.Info, "before"));
        await using TestMachine machine = await StartAsync();
        List<LogBoot> boots = await ReadAsync(machine.Open<ILog>().ListBootsAsync());
        CollectionAssert.AreEqual(new[] { 0, -1 }, boots.Select(static boot => boot.Boot).ToArray());
        Assert.IsNull(boots[0].Ended);
        Assert.IsNull(boots[1].Ended);
        Assert.AreEqual("6.0", boots[0].Kernel);
        Assert.IsLessThan(TimeSpan.FromMinutes(1), (DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64) - boots[0].Started).Duration());
    }

    [TestMethod]
    public async Task Stop_StoresTheLastMessageAndMarksTheBoot()
    {
        await using (TestMachine machine = await StartAsync())
        {
            LogManager.GetLogger("test").Info("the last one");
            await machine.StopAsync();
        }

        using LogStore store = OpenStore("boot-3");
        string[] lines = store.QueryLines(-1, 100);
        StringAssert.EndsWith(lines[0], " ended normally.");
        StringAssert.EndsWith(lines[^1], "the last one");
    }

    [TestMethod]
    public async Task Start_WithoutTheBoot_Fails()
    {
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => TestMachine.StartAsync<LogService>(new TestMachineOptions { StateDirectory = _directory }));
        StringAssert.Contains(exception.Message, LogService.BootIdEnvironmentVariable);
    }

    [TestMethod]
    public async Task AddSource_NeedsItsPermission_AndStoresWhatSystemSays()
    {
        using var source = new TestSource();
        await using TestMachine machine = await StartAsync();
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<ILog>(["melody.log/read"]).AddSourceAsync(new LogSource("x", "", "x", 1), source.Receiver));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, refused.Code);

        ILog log = machine.Open<ILog>();
        Assert.IsTrue(source.TrySend(1));
        await log.AddSourceAsync(new LogSource("sample.demo", "1.2.3", "Demo", 77), source.Receiver);
        await log.AddSourceAsync(new LogSource("sample.demo", "1.2.3", "Demo", 77), source.Receiver);
        Assert.IsTrue(source.TrySend(2));
        List<LogEntry> entries = await ReadAsync(log.QueryAsync(new LogQuery(Component: "sample.demo")));
        CollectionAssert.AreEqual(new[] { "number-000001", "number-000002" }, entries.Select(static entry => entry.Text).ToArray());
        Assert.IsTrue(entries.All(static entry => entry is { ProcessId: 77, Logger: "test", Level: LogLevel.Info }));
    }

    private Task<TestMachine> StartAsync() =>
        TestMachine.StartAsync(new TestMachineOptions { StateDirectory = _directory }, static context => new LogService(context) { Machine = new LogMachine(Boot, "6.0", CopyDirectory: null) });

    private LogStore OpenStore(string bootId) => new(new LogStoreOptions(_directory, 16 * 1024 * 1024, bootId, "6.0"));

    private void FillStore(Action<LogStore> fill)
    {
        using LogStore store = OpenStore("boot-1");
        fill(store);
    }

    private static void Add(LogStore store, StoredSource source, int seconds, LogLevel level, string text) =>
        store.Add(source, DateTime.UtcNow, TimeSpan.FromSeconds(seconds), level, "test", text);

    private static async Task<List<T>> ReadAsync<T>(IAsyncEnumerable<T> stream)
    {
        using var cancellation = new CancellationTokenSource(s_timeout);
        return await stream.ToListAsync(cancellation.Token);
    }

    private static async Task AssertFailsAsync<T>(int code, IAsyncEnumerable<T> stream)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ReadAsync(stream));
        Assert.AreEqual(code, exception.Code, exception.Message);
    }
}
