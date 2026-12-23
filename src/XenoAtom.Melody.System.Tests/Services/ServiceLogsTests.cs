// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What System does for the log: it gives the sockets of all processes to the log service, and reads the log for the development channel.</summary>
[TestClass]
public class ServiceLogsTests
{
    private const string LogId = ServiceStopOrder.LogService;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Process_WritesToTheLogService(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.StartLogServiceAsync();
        ServiceLogs.ProcessLog log = await machine.StartProcessAsync(7);
        await machine.UntilAsync(() => machine.Added.Count == 1);

        Assert.AreEqual(new LogSource("test.app", "1.0.0", "Test", 7), machine.Added[0]);
        machine.Sockets.WriteLog(machine.GetWriteEnd(log));
        await machine.UntilAsync(() => machine.Sockets.ReadLog(machine.Received[^1]) == 1);
    }

    [TestMethod]
    public async Task LogService_HasNoSocket()
    {
        await using var machine = new Machine(isReal: false);
        Assert.IsNull(await machine.RunAsync(() => machine.Logs.Open(ManagerHarness.Service(LogId))));
        Assert.IsNotNull(await machine.RunAsync(() => machine.OpenAndDispose()));

        // Nobody would ever read it, so the process does not even begin to format its messages.
        await using var without = new Machine(isReal: false, hasLogService: false);
        Assert.IsNull(await without.RunAsync(() => without.OpenAndDispose()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LogServiceThatStartsAgain_GetsAllSocketsWithTheirMessages(bool isReal)
    {
        await using var machine = new Machine(isReal);
        ServiceLogs.ProcessLog first = await machine.StartProcessAsync(1);
        ServiceLogs.ProcessLog second = await machine.StartProcessAsync(2);
        machine.Sockets.WriteLog(machine.GetWriteEnd(first));
        await machine.StartLogServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 2);

        // It has read nothing, and one of the processes ends while it does not run.
        await machine.CrashLogServiceAsync();
        await machine.EndProcessAsync(first);
        await machine.EndProcessAsync(second);
        await machine.Harness.AdvanceAsync(0.05);
        Assert.AreEqual(1, machine.Logs.Count, "The second one has written nothing.");

        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        Assert.AreEqual(1, machine.Added[2].ProcessId);
        Assert.AreEqual(1, machine.Sockets.ReadLog(machine.Received[2]));
        await machine.Harness.AdvanceAsync(0.25);
        Assert.AreEqual(0, machine.Logs.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndedProcess_IsKeptUntilItsMessagesAreStored(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.StartLogServiceAsync();
        ServiceLogs.ProcessLog log = await machine.StartProcessAsync(1);
        machine.Sockets.WriteLog(machine.GetWriteEnd(log));
        await machine.UntilAsync(() => machine.Added.Count == 1);
        await machine.EndProcessAsync(log);
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual(1, machine.Logs.Count, "The log service can crash before it has stored the message.");

        Assert.AreEqual(1, machine.Sockets.ReadLog(machine.Received[0]));
        await machine.Harness.AdvanceAsync(0.25);
        Assert.AreEqual(0, machine.Logs.Count);
    }

    [TestMethod]
    public async Task EndedProcesses_DoNotFillTheMemoryWithoutALogService()
    {
        await using var machine = new Machine(isReal: false);
        int before = machine.Sockets.OpenCount!.Value;
        for (int i = 1; i <= ServiceLogs.MaxEnded + 3; i++)
        {
            ServiceLogs.ProcessLog log = await machine.StartProcessAsync(i);

            // Only those with messages count.
            if (i % 4 != 0) machine.Sockets.WriteLog(machine.GetWriteEnd(log));
            await machine.EndProcessAsync(log);
        }
        Assert.AreEqual(ServiceLogs.MaxEnded, machine.Logs.Count);
        await machine.StartLogServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == ServiceLogs.MaxEnded);
        CollectionAssert.AreEqual(new[] { 2, 3, 5, 6, 7, 9, 10, 11 }, machine.Added.Select(static source => source.ProcessId).ToArray(), "The oldest message is lost, and no other one.");

        foreach (OwnedFd socket in machine.Received.ToArray())
        {
            machine.Sockets.ReadLog(socket);
            socket.Dispose();
        }
        machine.Received.Clear();
        await machine.Harness.AdvanceAsync(0.25);
        Assert.AreEqual(0, machine.Logs.Count);
        Assert.AreEqual(before + 1, machine.Sockets.OpenCount, "Only the connection to the log service.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LogServiceThatIsSlow_GetsTheOtherSocketsLater(bool isReal)
    {
        await using var machine = new Machine(isReal);
        var answer = new TaskCompletionSource();
        machine.BeforeAnswer = answer.Task;
        await machine.StartLogServiceAsync();
        ServiceLogs.ProcessLog first = await machine.StartProcessAsync(1);
        ServiceLogs.ProcessLog second = await machine.StartProcessAsync(2);
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The socket is closed while the call is open. It must not end the connection.
        await machine.EndProcessAsync(first);
        Assert.AreEqual(1, machine.Logs.Count);

        // No answer to the first call: it is asked again for the sockets that are still there.
        await PassDeadlineAsync(first);
        await machine.UntilAsync(() => machine.Added.Count == 2);
        Assert.AreEqual(2, machine.Added[1].ProcessId);
        await PassDeadlineAsync(second);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        Assert.AreEqual(2, machine.Added[2].ProcessId, "To add a socket twice does nothing.");
        answer.SetResult();
        await machine.StartProcessAsync(3);
        await machine.UntilAsync(() => machine.Added.Count == 4);
        Assert.AreEqual(3, machine.Added[3].ProcessId);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));

        // The call ends on other threads. The clock moves on only when the delay after it has begun.
        async Task PassDeadlineAsync(ServiceLogs.ProcessLog log)
        {
            await machine.Harness.AdvanceAsync(10);
            await machine.UntilAsync(() => log.Reader is null);
            await machine.Harness.AdvanceAsync(1);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientOfTheNextLogService_WaitsUntilItHasAllSockets(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.StartLogServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.StartProcessAsync(2);
        await machine.UntilAsync(() => machine.Added.Count == 2);
        await machine.CrashLogServiceAsync();

        // The messages that the crash has left in the sockets belong to the answer.
        var answer = new TaskCompletionSource();
        machine.BeforeAnswer = answer.Task;
        Task<string> reading = machine.Reader.ReadAsync(0, false, 100, TestContext.CancellationToken);
        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        Assert.AreEqual(1, machine.OpenConnections, "Only System itself.");
        Task<string> later = machine.Reader.ReadAsync(0, false, 100, TestContext.CancellationToken);
        await machine.Harness.SettleAsync();
        Assert.AreEqual(1, machine.OpenConnections, "Also when the log service already runs.");

        answer.SetResult();
        await Task.WhenAll(reading, later).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(4, machine.AddedBeforeQuery);
    }

    [TestMethod]
    public async Task LogServiceThatTakesNoSocket_StillAnswers()
    {
        await using var machine = new Machine(isReal: false);
        machine.BeforeAnswer = new TaskCompletionSource().Task;
        ServiceLogs.ProcessLog log = await machine.StartProcessAsync(1);
        await machine.StartLogServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The clients do not wait longer than the call that adds the socket.
        await machine.Harness.AdvanceAsync(10);
        await machine.UntilAsync(() => log.Reader is null);
        Assert.StartsWith("The boot of", await machine.ReadAsync(0));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionThatEndsAlone_IsOpenedAgain(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.StartLogServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The log service goes on.
        await machine.CloseConnectionsAsync();
        await machine.UntilAsync(() => !machine.Logs.IsConnected);
        await machine.StartProcessAsync(2);
        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        CollectionAssert.AreEqual(new[] { 1, 1, 2 }, machine.Added.Select(static source => source.ProcessId).ToArray());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));

        // Nobody opens it, and so starts it, when it is stopped.
        Task stopping = await machine.Harness.RunAsync(static manager => manager.StopAsync(LogId));
        await stopping.WaitAsync(ManagerHarness.Timeout);
        await machine.CloseConnectionsAsync();
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual(ServiceState.Stopped, await machine.Harness.GetStateAsync(LogId));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LogServiceThatEndsEachConnectionOfSystem_StillAnswersTheOthers(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.BeforeAnswer = new TaskCompletionSource().Task;
        await machine.StartProcessAsync(1);
        await machine.StartLogServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The process goes on and is ready, but System cannot give it the socket.
        await machine.CloseConnectionsAsync();
        await machine.UntilAsync(() => !machine.Logs.IsConnected);
        Task<string> reading = machine.ReadAsync(0);
        await machine.Harness.AdvanceAsync(1);
        Assert.StartsWith("The boot of", await reading);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));
    }

    [TestMethod]
    public async Task SocketThatIsRefused_DoesNotStopTheOthers()
    {
        await using var machine = new Machine(isReal: false) { Refused = 1 };
        await machine.StartLogServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.StartProcessAsync(2);
        await machine.UntilAsync(() => machine.Added.Count == 2);
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual(2, machine.Added.Count, "It is not asked again and again.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Logs_AreText(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Boots = [new(0, new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.Zero), null, "7.1.3"), new(-1, DateTimeOffset.UnixEpoch, null, "7.1\x1b[2J"), new(-2, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "7.0")];
        machine.Entries =
        [
            new(1, DateTimeOffset.UnixEpoch, TimeSpan.FromMilliseconds(1234.9), LogLevel.Info, "test.app", 7, "app", 0, "Two\nlines\x1b[2J", null),
            new(2, DateTimeOffset.UnixEpoch, TimeSpan.FromMilliseconds(2000), LogLevel.Error, "kernel", 0, "", 5, "Failure", "At\nhome"),
        ];

        // The first call also starts the service.
        Task<string> reading = machine.Reader.ReadAsync(0, false, 5000, TestContext.CancellationToken);
        Assert.AreEqual("The boot of 2026-12-23 01:02:03 UTC (kernel 7.1.3) is running.\n[    1234ms] [INF] [test.app] [app] Two lines [2J\n[    2000ms] [ERR] [kernel] #5 Failure\n    At\n    home", await reading.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(new LogQuery(0, LogLevel.Trace, null, 1000), machine.Query);

        machine.Entries = [];
        Assert.AreEqual("The boot of 1970-01-01 00:00:00 UTC (kernel 7.1 [2J) did not end normally.", await machine.ReadAsync(-1, true, 0));
        Assert.AreEqual(new LogQuery(-1, LogLevel.Warn, null, 1), machine.Query);
        Assert.AreEqual("The boot of 1970-01-01 00:00:00 UTC (kernel 7.0) ended normally.", await machine.ReadAsync(-2));
        Assert.AreEqual("The log has no such boot.", await machine.ReadAsync(-3));
        Assert.AreEqual("The log has no such boot.", await machine.ReadAsync(1));

        // Each one closes its connection.
        await machine.UntilAsync(() => machine.OpenConnections == 1);
    }

    [TestMethod]
    public async Task Logs_TellWhyTheyAreMissing()
    {
        await using (var without = new Machine(isReal: false, hasLogService: false))
        {
            StringAssert.StartsWith(await without.ReadAsync(0), "The log service is not available: ");
        }

        await using var machine = new Machine(isReal: false);
        machine.Harness.Launcher.Prepare = static _ => throw new InvalidOperationException("No disk\x1b.");
        string reason = await machine.ReadAsync(0);
        StringAssert.StartsWith(reason, "The log service is not available: No disk");
        Assert.IsFalse(reason.Any(char.IsControl), reason);
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(1);

        // It crashes in the middle.
        var never = new TaskCompletionSource();
        machine.BeforeEntries = never.Task;
        Task<string> reading = machine.Reader.ReadAsync(0, false, 100, TestContext.CancellationToken);
        await machine.UntilAsync(() => machine.Query is not null);
        await machine.CrashLogServiceAsync();
        StringAssert.Contains(await reading.WaitAsync(ManagerHarness.Timeout), " is running.\n(The log service is not available: ");
        await machine.Harness.AdvanceAsync(1);

        // It hangs.
        machine.Query = null;
        reading = machine.Reader.ReadAsync(0, false, 100, TestContext.CancellationToken);
        await machine.UntilAsync(() => machine.Query is not null);
        await machine.Harness.AdvanceAsync(5);
        StringAssert.EndsWith(await reading.WaitAsync(ManagerHarness.Timeout), " is running.\n(The log service did not finish its answer in 5 seconds.)");

        using var cancellation = new CancellationTokenSource();
        reading = machine.Reader.ReadAsync(0, false, 100, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => reading.WaitAsync(ManagerHarness.Timeout));
    }

    [TestMethod]
    public async Task Logs_AreLimited()
    {
        await using var machine = new Machine(isReal: false);
        machine.Entries = [.. Enumerable.Repeat(new LogEntry(1, DateTimeOffset.UnixEpoch, TimeSpan.Zero, LogLevel.Info, "a.b", 1, "x", 0, new string('x', 50_000), null), 200)];
        string text = await machine.ReadAsync(0);
        StringAssert.EndsWith(text, "\n(The rest is too long.)");
        Assert.IsLessThan(5_000_000, text.Length);
    }

    /// <summary>The real manager, broker and logs. The log service is played.</summary>
    private sealed class Machine : IAsyncDisposable, ILog
    {
        private readonly ServiceLoop _service;
        private readonly ConnectionBroker _broker;
        private readonly List<JsonRpcConnection> _connections = [];
        private readonly List<ServiceLogs.ProcessLog> _processes = [];
        private readonly Dictionary<ServiceLogs.ProcessLog, OwnedFd> _writeEnds = [];

        internal Machine(bool isReal, bool hasLogService = true)
        {
            Sockets = TestSockets.Create(isReal);
            _service = ServiceLoop.Start("log");
            ServiceEntry log = ManagerHarness.Service(LogId);
            log = log with { Manifest = log.Manifest with { Provides = [log.Manifest.Provides[0] with { Permissions = new() { ["read"] = PermissionLevel.Sensitive, ["add-source"] = PermissionLevel.Restricted } }] } };
            ServiceEntry[] services = hasLogService ? [log, ManagerHarness.Service("test.app")] : [ManagerHarness.Service("test.app")];
            var plan = new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget() }, Services = services };
            Harness = new ManagerHarness(plan, new FixedRandom(0.5));
            _broker = new ConnectionBroker(plan, Harness.Manager, Sockets, Harness.Time);
            Logs = new ServiceLogs(plan, Harness.Manager, _broker, Sockets, Harness.Time);
            Reader = new LogReader(Harness.Manager, new SystemClient(Harness.Manager, _broker, Sockets, Harness.Time), Harness.Time);
            Harness.Launcher.Created = process => process.OnAccept = Accept;
        }

        internal TestSockets Sockets { get; }

        internal ManagerHarness Harness { get; }

        internal ServiceLogs Logs { get; }

        internal LogReader Reader { get; }

        /// <summary>Gets what System has told the log service, and the sockets.</summary>
        internal List<LogSource> Added { get; } = [];

        internal List<OwnedFd> Received { get; } = [];

        /// <summary>Gets or sets the process whose socket the log service does not take.</summary>
        internal int Refused { get; set; }

        internal Task BeforeAnswer { get; set; } = Task.CompletedTask;

        internal Task BeforeEntries { get; set; } = Task.CompletedTask;

        internal LogBoot[] Boots { get; set; } = [new(0, DateTimeOffset.UnixEpoch, null, "7.1.3")];

        internal LogEntry[] Entries { get; set; } = [];

        internal LogQuery? Query { get; set; }

        internal int AddedBeforeQuery { get; private set; }

        internal int OpenConnections
        {
            get
            {
                lock (_connections) return _connections.Count(static connection => !connection.Completion.IsCompleted);
            }
        }

        internal Task<string> ReadAsync(int boot, bool warningsOnly = false, int count = 100) => Reader.ReadAsync(boot, warningsOnly, count, CancellationToken.None).WaitAsync(ManagerHarness.Timeout);

        internal async Task<T> RunAsync<T>(Func<T> action) => await Harness.RunAsync(_ => action());

        /// <summary>Waits for something that other threads do.</summary>
        internal async Task UntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string text = "")
        {
            for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; !await OnServiceAsync(condition);)
            {
                Assert.IsLessThan(end, Environment.TickCount64, text);
                await Harness.SettleAsync();
                await Task.Delay(1);
            }
        }

        internal async Task StartLogServiceAsync()
        {
            Assert.IsNull(await RunAsync(() => Harness.Manager.Request(LogId, StartReason.Boot, "test")));
            Assert.AreEqual(ServiceState.Ready, await Harness.GetStateAsync(LogId));
        }

        internal async Task CrashLogServiceAsync()
        {
            await Harness.ProcessAsync(LogId, static process => process.End(signal: 11));

            // The kernel closes the sockets of a process.
            await CloseConnectionsAsync();
        }

        internal async Task CloseConnectionsAsync()
        {
            foreach (JsonRpcConnection connection in TakeConnections()) await connection.CloseAsync();
            await Harness.SettleAsync();
        }

        /// <summary>Does what the launcher does.</summary>
        internal Task<ServiceLogs.ProcessLog> StartProcessAsync(int id) => RunAsync(() =>
        {
            ServiceLogs.ProcessLog log = Logs.Open(ManagerHarness.Service("test.app"))!;
            _writeEnds.Add(log, Sockets.Duplicate(log.Write));
            log.Start(id);
            _processes.Add(log);
            return log;
        });

        internal OwnedFd GetWriteEnd(ServiceLogs.ProcessLog log) => _writeEnds[log];

        internal Task EndProcessAsync(ServiceLogs.ProcessLog log) => RunAsync(() =>
        {
            _writeEnds[log].Dispose();
            _processes.Remove(log);
            log.Dispose();
            return true;
        });

        internal ServiceLogs.ProcessLog? OpenAndDispose()
        {
            ServiceLogs.ProcessLog? log = Logs.Open(ManagerHarness.Service("test.app"));
            log?.Dispose();
            return log;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (ServiceLogs.ProcessLog log in _processes.ToArray()) await EndProcessAsync(log);
            await RunAsync(() =>
            {
                Logs.Dispose();
                _broker.Dispose();
                return true;
            });
            foreach (JsonRpcConnection connection in TakeConnections()) await connection.CloseAsync();
            await OnServiceAsync(() =>
            {
                foreach (OwnedFd socket in Received) socket.Dispose();
                return true;
            });
            if (Sockets.OpenCount is not null) await UntilAsync(() => Sockets.OpenCount == 0);
            await Harness.DisposeAsync();
            _service.Stop();
            await _service.Ended;
        }

        private JsonRpcConnection[] TakeConnections()
        {
            lock (_connections)
            {
                JsonRpcConnection[] all = [.. _connections];
                _connections.Clear();
                return all;
            }
        }

        private async Task<T> OnServiceAsync<T>(Func<T> action)
        {
            T result = default!;
            await _service.InvokeAsync(() =>
            {
                result = action();
                return Task.CompletedTask;
            });
            return result;
        }

        private Task Accept(string contract, int version, ServiceCaller caller, OwnedFd end)
        {
            var connection = new JsonRpcConnection(Sockets.Accept(_service, end, ServicePlatform.GetMaxAttachments(JsonRpcContract<ILog>.Info)),
                new JsonRpcOptions { Context = _service, State = caller, Authorize = authorization => caller.HasPermission(authorization.Permission) });
            lock (_connections) _connections.Add(connection);
            connection.Serve<ILog>(this);
            connection.Start();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<LogBoot> ListBootsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (LogBoot boot in Boots) yield return boot;
        }

        public async IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Query = query;
            AddedBeforeQuery = Added.Count;
            await BeforeEntries.WaitAsync(cancellationToken);
            foreach (LogEntry entry in Entries) yield return entry;
        }

        public IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken)
        {
            Added.Add(source);
            Received.Add(socket);
            await BeforeAnswer.WaitAsync(cancellationToken);
            if (source.ProcessId == Refused) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "Too many.");
        }
    }
}
