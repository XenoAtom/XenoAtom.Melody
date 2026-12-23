// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Tests;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>The service in a process of its own, which the test starts and ends as System does.</summary>
[TestClass]
[DoNotParallelize] // The time of the start is measured.
public sealed class LogServiceProcessTests
{
    private const string Boot = "boot-1";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly LogSource s_demo = new("demo", "1.0.0", "Demo", 7);

    private readonly string _directory = Directory.CreateTempSubdirectory("melody-log-process-").FullName;

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public async Task KilledAgainAndAgain_ItLosesNoneOf10000Messages()
    {
        const int Count = RateLimit.MaxMessages, Kills = 6;
        using var source = new TestSource();
        int sent = 0;
        Task sender = Task.Factory.StartNew(() =>
        {
            for (; Volatile.Read(ref sent) < Count; Interlocked.Increment(ref sent))
            {
                // The process of a source would lose the message here. This test is about those that the socket took.
                while (!source.TrySend(sent)) Thread.Sleep(1);
            }
        }, TaskCreationOptions.LongRunning);

        for (int i = 0; i < Kills; i++)
        {
            await using ServiceProcess process = await StartAsync(source);
            int before = Volatile.Read(ref sent);
            long start = Environment.TickCount64;
            // In the middle of its work, at another moment each time.
            while (Volatile.Read(ref sent) < Math.Min(before + 300 + (i * 211), Count) && Environment.TickCount64 - start < 5000) await Task.Delay(1);
            process.Kill();
            Assert.AreEqual(128 + 9, await process.WaitForExitAsync());
        }

        await using (ServiceProcess process = await StartAsync(source))
        {
            await sender.WaitAsync(s_timeout);
            await process.Process.StopAsync(default).WaitAsync(s_timeout);
            Assert.AreEqual(0, await process.WaitForExitAsync());
        }

        Assert.AreEqual(0, source.WaitingBytes);
        using var database = new Database(Path.Combine(_directory, LogStore.FileName));
        Assert.AreEqual(Count, database.GetInt64("SELECT count(DISTINCT text) FROM log WHERE text LIKE 'number-%'"));
        long twice = database.GetInt64("SELECT count(*) FROM log WHERE text LIKE 'number-%'") - Count;
        TestContext.WriteLine($"{twice} of {Count} messages are there twice after {Kills} kills.");
        Assert.IsLessThanOrEqualTo(Kills * LogServer.MaxMessagesPerTurn, twice);
    }

    [TestMethod]
    public async Task SystemThatEnds_DoesNotTakeTheLastMessagesWithIt()
    {
        using var source = new TestSource();
        await using ServiceProcess process = await StartAsync(source);
        Assert.IsTrue(source.TrySend(1));
        long start = Environment.TickCount64;
        await process.CloseAsync();
        for (int i = 2; i < 12; i++)
        {
            await Task.Delay(30, TestContext.CancellationToken);
            Assert.IsTrue(source.TrySend(i));
        }

        // The other processes end a little later than System, and the service after them.
        source.Close();
        await process.WaitForExitAsync();
        Assert.IsLessThan(1500, Environment.TickCount64 - start);
        string[] lines = ReadLines();
        StringAssert.EndsWith(lines[0], "did not end normally.");
        CollectionAssert.AreEqual(Enumerable.Range(1, 11).Select(static i => $"number-{i:D6}").ToArray(),
            lines.Where(static line => line.Contains("number-", StringComparison.Ordinal)).Select(static line => line.Split(' ')[^1]).ToArray());
        Assert.IsFalse(lines.Any(static line => line.Contains("ran out of time", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SystemThatEnds_EndsTheServiceAlsoWithASourceThatStaysOpen()
    {
        using var source = new TestSource();
        await using ServiceProcess process = await StartAsync(source);
        long start = Environment.TickCount64;
        await process.CloseAsync();
        await process.WaitForExitAsync();
        Assert.IsLessThan(2000, Environment.TickCount64 - start);
        Assert.IsTrue(ReadLines().Any(static line => line.Contains("ran out of time while stopping", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Stop_MarksTheBoot_AndASecondProcessRemovesTheMark()
    {
        using var source = new TestSource();
        await using (ServiceProcess process = await StartAsync(source))
        {
            for (int i = 0; i < 100; i++) Assert.IsTrue(source.TrySend(i));
            await process.Process.StopAsync(default).WaitAsync(s_timeout);
            Assert.AreEqual(0, await process.WaitForExitAsync());
        }

        using (var database = new Database(Path.Combine(_directory, LogStore.FileName)))
        {
            Assert.AreEqual(1, database.GetInt64("SELECT count(*) FROM boot WHERE ended IS NOT NULL"));
            Assert.AreEqual(100, database.GetInt64("SELECT count(*) FROM log WHERE text LIKE 'number-%'"));
        }

        await using (ServiceProcess process = await StartAsync(source))
        {
            ILog log = await OpenAsync(process);
            Assert.HasCount(100, await log.QueryAsync(new LogQuery(Component: "demo"), TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken));
            process.Kill();
            await process.WaitForExitAsync();
        }

        StringAssert.EndsWith(ReadLines()[0], "did not end normally.");
    }

    [TestMethod]
    public async Task FullDisk_IsToldInTheKernelLog()
    {
        string? groups = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT");
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || string.IsNullOrEmpty(groups) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");

        // In the sandbox of System, with a state directory on a full disk.
        string name = $"full-{Guid.NewGuid():N}", state = $"/{name}";
        string folder = Path.GetDirectoryName(typeof(LogService).Assembly.Location)!, library = Path.Combine(folder, "libxenoatom_melody_linux.so");
        if (!File.Exists(library)) File.Copy(Environment.GetEnvironmentVariable("XENOATOM_MELODY_LINUX_SHIM_PATH")!, library);
        var manifest = new ServiceManifest { Id = "melody.log", Version = "1.0.0", Entry = Path.GetFileName(typeof(LogService).Assembly.Location), Start = ServiceStart.Boot, Use = new() { State = true } };
        Run("mkdir", state);
        Run("mount", "-t", "tmpfs", "-o", "size=16k,mode=755", "tmpfs", state);
        try
        {
            await using var system = new TestSystem();
            using OwnedFd control = system.TakeOther();
            var supervisor = new ComponentSupervisor(new CgroupManager($"{groups}/{name}")) { StateRoot = state };
            using SupervisedProcess process = supervisor.StartService(new()
            {
                Id = manifest.Id, Folder = folder, Entry = manifest.Entry, Group = "system/melody.log", Control = control, WritesErrorsToKernelLog = true,
                Environment = new Dictionary<string, string> { [LogService.BootIdEnvironmentVariable] = Boot },
                Rights = ServiceRights.Compute(new BootPlan { DefaultTarget = "test", Targets = [], Services = [] }, manifest, new ServiceRule { Id = manifest.Id, Uid = 901 }),
            });
            await system.Process.StartAsync(new StartInfo("melody.log", "1.0.0", false, $"{state}/melody.log", [], []), default).WaitAsync(s_timeout);

            // It answers all the same.
            (ILog log, OwnedFd other) = system.CreateClient<ILog>(maxAttachments: 1);
            using (other) await system.Process.AcceptAsync("melody.log", 1, new ServiceCaller("melody.system", 0, ["melody.log/read"]), other, default).WaitAsync(s_timeout);
            JsonRpcException answer = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await log.QueryAsync(new LogQuery(), TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken));
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, answer.Code);
            string[] problems = ReadKernelLog("melody.log: ");
            TestContext.WriteLine(string.Join('\n', problems));
            CollectionAssert.Contains(problems, "melody.log: SQLite error 13: database or disk is full");
        }
        finally
        {
            new CgroupManager($"{groups}/{name}").KillAndRemoveAllCgroups();
            Run("umount", state);
            Run("rmdir", state);
        }

        static void Run(string program, params string[] arguments)
        {
            using Process process = Process.Start(program, arguments);
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, $"{program} {string.Join(' ', arguments)}");
        }

        static string[] ReadKernelLog(string start)
        {
            var lines = new List<string>();
            using OwnedFd kernelLog = KernelLog.OpenReader();
            using FdLease lease = kernelLog.Borrow();
            KernelLog.Read(lease.Fd, data =>
            {
                if (KernelRecord.TryParse(data, out KernelRecord record) && record.Text.StartsWith(start, StringComparison.Ordinal)) lines.Add(record.Text);
            });
            return [.. lines];
        }
    }

    [TestMethod]
    public async Task LongMessages_FitIntoTheConnection()
    {
        using (LogStore store = OpenStore("boot-0"))
        {
            StoredSource source = store.AddSource(s_demo);
            for (int i = 0; i < 20; i++) store.Add(source, DateTime.UtcNow, TimeSpan.FromSeconds(i), LogLevel.Info, "test", new string('\u0001', 100_000));
        }

        await using ServiceProcess process = await StartAsync();
        ILog log = await OpenAsync(process);
        List<LogEntry> entries = await log.QueryAsync(new LogQuery(-1), TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken);
        Assert.HasCount(20, entries);
        StringAssert.EndsWith(entries[0].Text, "100000 characters in all]");
    }

    [TestMethod]
    public async Task Start_IsMeasured()
    {
        using (LogStore store = OpenStore("boot-0"))
        {
            StoredSource source = store.AddSource(s_demo);
            for (int i = 0; i < 100_000; i++) store.Add(source, DateTime.UtcNow, TimeSpan.FromSeconds(i), LogLevel.Info, "test", "A message of the usual length, which tells what the service does.");
        }

        var ready = new List<double>();
        var answered = new List<double>();
        for (int i = 0; i < 7; i++)
        {
            using var source = new TestSource();
            Assert.IsTrue(source.TrySend(i));
            long start = Stopwatch.GetTimestamp();
            await using ServiceProcess process = Spawn();
            await process.StartAsync("melody.log", [], stateDirectory: _directory);
            ready.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            ILog log = await OpenAsync(process);
            await log.AddSourceAsync(s_demo, source.Receiver, TestContext.CancellationToken);
            List<LogEntry> entries = await log.QueryAsync(new LogQuery(Component: "demo", Count: 1), TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken);
            answered.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Assert.AreEqual($"number-{i:D6}", entries[0].Text);
            List<LogEntry> own = await log.QueryAsync(new LogQuery(Component: "melody.log", Level: LogLevel.Warn), TestContext.CancellationToken).ToListAsync(TestContext.CancellationToken);
            foreach (LogEntry entry in own) TestContext.WriteLine(entry.Text);
            await process.Process.StopAsync(default).WaitAsync(s_timeout);
        }

        TestContext.WriteLine($"The log was ready after {Describe(ready)}, and had answered the first query after {Describe(answered)}.");

        static string Describe(List<double> times)
        {
            times.Sort();
            return $"{times[times.Count / 2]:0} ms ({times[0]:0} to {times[^1]:0} ms)";
        }
    }

    private static ServiceProcess Spawn()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        return new ServiceProcess(typeof(LogService).Assembly.Location, $"{LogService.BootIdEnvironmentVariable}={Boot}");
    }

    private async Task<ServiceProcess> StartAsync(TestSource? source = null)
    {
        ServiceProcess process = Spawn();
        try
        {
            await process.StartAsync("melody.log", [], stateDirectory: _directory);
            if (source is not null) await (await OpenAsync(process)).AddSourceAsync(s_demo, source.Receiver).WaitAsync(s_timeout);
            return process;
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
    }

    private static async Task<ILog> OpenAsync(ServiceProcess process)
    {
        (ILog log, OwnedFd other) = process.CreateClient<ILog>(maxAttachments: 1);
        using (other) await process.Process.AcceptAsync("melody.log", 1, new ServiceCaller("melody.system", 0, ["melody.log/read", "melody.log/add-source"]), other, default).WaitAsync(s_timeout);
        return log;
    }

    private LogStore OpenStore(string bootId) => new(new LogStoreOptions(_directory, 64 * 1024 * 1024, bootId, "6.0"));

    private string[] ReadLines()
    {
        using LogStore store = OpenStore("boot-2");
        return store.QueryLines(-1, 1000);
    }
}
