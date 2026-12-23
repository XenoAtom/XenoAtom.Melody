// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What System does for the log: it gives the sockets of all processes to the log service.</summary>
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
        await machine.StartServiceAsync();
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
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 2);

        // It has read nothing, and one of the processes ends while it does not run.
        await machine.CrashServiceAsync();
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
        await machine.StartServiceAsync();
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
        await machine.StartServiceAsync();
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
        await machine.StartServiceAsync();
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
        await machine.StartServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.StartProcessAsync(2);
        await machine.UntilAsync(() => machine.Added.Count == 2);
        await machine.CrashServiceAsync();

        // The messages that the crash has left in the sockets belong to the answer.
        var answer = new TaskCompletionSource();
        machine.BeforeAnswer = answer.Task;
        Task<LogEntry[]> reading = machine.ReadAsync();
        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        Assert.AreEqual(1, machine.OpenConnections, "Only System itself.");
        Task<LogEntry[]> later = machine.ReadAsync();
        await machine.Harness.SettleAsync();
        Assert.AreEqual(1, machine.OpenConnections, "Also when the log service already runs.");

        answer.SetResult();
        await Task.WhenAll(reading, later);
        Assert.AreEqual(4, machine.AddedBeforeQuery);
    }

    [TestMethod]
    public async Task LogServiceThatTakesNoSocket_StillAnswers()
    {
        await using var machine = new Machine(isReal: false);
        machine.BeforeAnswer = new TaskCompletionSource().Task;
        ServiceLogs.ProcessLog log = await machine.StartProcessAsync(1);
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The clients do not wait longer than the call that adds the socket.
        await machine.Harness.AdvanceAsync(10);
        await machine.UntilAsync(() => log.Reader is null);
        Assert.HasCount(1, await machine.ReadAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionThatEndsAlone_IsOpenedAgain(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.StartServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The log service goes on.
        await machine.CloseConnectionsAsync();
        await machine.UntilAsync(machine.WaitsForNextConnection);
        await machine.StartProcessAsync(2);
        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(() => machine.Added.Count == 3);
        CollectionAssert.AreEqual(new[] { 1, 1, 2 }, machine.Added.Select(static source => source.ProcessId).ToArray());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));

        // Nobody opens it, and so starts it, when it is stopped.
        await machine.StopServiceAsync();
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
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Added.Count == 1);

        // The process goes on and is ready, but System cannot give it the socket.
        await machine.CloseConnectionsAsync();
        await machine.UntilAsync(machine.WaitsForNextConnection);
        Task<LogEntry[]> reading = machine.ReadAsync();
        await machine.Harness.AdvanceAsync(1);
        Assert.HasCount(1, await reading);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));
    }

    [TestMethod]
    public async Task SocketThatIsRefused_DoesNotStopTheOthers()
    {
        await using var machine = new Machine(isReal: false) { Refused = 1 };
        await machine.StartServiceAsync();
        await machine.StartProcessAsync(1);
        await machine.StartProcessAsync(2);
        await machine.UntilAsync(() => machine.Added.Count == 2);
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual(2, machine.Added.Count, "It is not asked again and again.");
    }

    /// <summary>The real manager, broker and logs. The log service is played.</summary>
    private sealed class Machine : ServiceMachine<ILog>, ILog
    {
        private readonly List<ServiceLogs.ProcessLog> _processes = [];
        private readonly Dictionary<ServiceLogs.ProcessLog, OwnedFd> _writeEnds = [];
        private readonly SystemClient _client;

        internal Machine(bool isReal, bool hasLogService = true) : base(isReal, hasLogService, new() { ["read"] = PermissionLevel.Sensitive, ["add-source"] = PermissionLevel.Restricted })
        {
            Logs = new ServiceLogs(Plan, Harness.Manager, Broker, Sockets, Harness.Time);
            _client = new SystemClient(Harness.Manager, Broker, Sockets, Harness.Time);
        }

        internal ServiceLogs Logs { get; }

        /// <summary>Whether System has seen the end of its connection, and opens the next one in a second.</summary>
        internal bool WaitsForNextConnection() => !Logs.IsConnected && Harness.Time.HasTimer(TimeSpan.FromSeconds(1));

        /// <summary>Gets what System has told the log service, and the sockets.</summary>
        internal List<LogSource> Added { get; } = [];

        internal List<OwnedFd> Received { get; } = [];

        /// <summary>Gets or sets the process whose socket the log service does not take.</summary>
        internal int Refused { get; set; }

        internal Task BeforeAnswer { get; set; } = Task.CompletedTask;

        internal int AddedBeforeQuery { get; private set; }

        /// <summary>Asks the log service, as any client does.</summary>
        internal async Task<LogEntry[]> ReadAsync()
        {
            LogEntry[] entries = [];
            await Harness.Manager.Loop.InvokeAsync(async () =>
            {
                JsonRpcConnection connection = _client.Open<ILog>();
                entries = await connection.GetClient<ILog>().QueryAsync(new LogQuery()).ToArrayAsync();
                await connection.CloseAsync();
            }).WaitAsync(ManagerHarness.Timeout);
            return entries;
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

        internal Task EndProcessAsync(ServiceLogs.ProcessLog log) => RunAsync(() => EndProcess(log));

        internal ServiceLogs.ProcessLog? OpenAndDispose()
        {
            ServiceLogs.ProcessLog? log = Logs.Open(ManagerHarness.Service("test.app"));
            log?.Dispose();
            return log;
        }

        protected override void CloseSystem()
        {
            foreach (ServiceLogs.ProcessLog log in _processes.ToArray()) EndProcess(log);
            Logs.Dispose();
        }

        protected override void CloseService()
        {
            foreach (OwnedFd socket in Received) socket.Dispose();
        }

        private void EndProcess(ServiceLogs.ProcessLog log)
        {
            _writeEnds[log].Dispose();
            _processes.Remove(log);
            log.Dispose();
        }

        public IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public async IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            AddedBeforeQuery = Added.Count;
            await Task.Yield();
            yield return new LogEntry(1, DateTimeOffset.UnixEpoch, TimeSpan.Zero, LogLevel.Info, "test.app", 1, "app", 0, "a message", null);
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
