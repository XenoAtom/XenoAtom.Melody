// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What a process can do with its descriptor 3, with a connection in memory and on Linux with a socket. The process is played by the test, and it does not follow the rules.</summary>
[TestClass]
[DoNotParallelize]
public sealed class ServiceControlTests
{
    private const string Violation = "It has broken the rules of its connection to System: ";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Calls_ReachTheOthersInTheNameOfTheService(bool isReal)
    {
        await using var machine = new Machine(isReal);
        IMelodySystem system = machine.StartProcess();

        // The service c waits for the condition.
        Assert.IsNull(await machine.Harness.ConnectAsync("c"));
        Assert.AreEqual(ServiceState.Waiting, await machine.Harness.GetStateAsync("c"));
        await system.SetConditionAsync("network", true, default);
        await machine.UntilAsync(() => machine.Harness.Launcher.Count("c") == 1);

        ServiceCaller? caller = null;
        machine.Harness.Launcher.Prepare = process => process.OnAccept = (_, _, from, _) =>
        {
            caller = from;
            return Task.CompletedTask;
        };
        using (OwnedFd end = machine.CreateEnd()) await system.OpenAsync("b", 1, end, default);
        await machine.UntilAsync(() => caller is not null);
        Assert.AreEqual(("a", 950u), (caller!.Component, caller.User));

        caller = null;
        using (OwnedFd end = machine.CreateEnd()) await system.OpenForPcAsync("b", 1, new RelayedPc(new string('a', 64), "desk"), end, default);
        await machine.UntilAsync(() => caller is not null);
        Assert.AreEqual(("a", 950u), (caller!.Component, caller.User));
        Assert.IsNull(caller.Pc);

        using (OwnedFd file = machine.Sockets.CreateOther()) await system.KeepAsync("data", file, default);
        NamedDescriptor kept = (await machine.RunAsync(() => machine.Kept.Get("a"))).Single();
        Assert.AreEqual("data", kept.Name);
        Assert.IsFalse(kept.Descriptor.IsClosed);
        Assert.IsFalse(machine.Control.Disconnected.IsCompleted);
    }

    /// <summary>Another service could end the questions of a PC otherwise, or its connections.</summary>
    [TestMethod]
    public async Task OnlyTheServiceOfThePcs_CanRemoveOne()
    {
        string key = new('a', 64);
        foreach ((BrokerClient client, bool isBelieved) in new[] { (new BrokerClient("a", 950, null), false), (new BrokerClient("melody.devlink", 950, []), false), (new BrokerClient("melody.devlink", 950, null), true) })
        {
            await using var machine = new Machine(isReal: false, client);
            string? removed = null;
            machine.Broker.PcRemoved += pc => removed = pc;
            IMelodySystem system = machine.StartProcess();
            if (isBelieved) await system.RemovePcAsync(key, default);
            else Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => system.RemovePcAsync(key, default))).Code);
            Assert.AreEqual(isBelieved ? key : null, removed);
            Assert.IsFalse(machine.Control.Disconnected.IsCompleted);
        }
    }

    /// <summary>System takes the service from the connection. The tests of the settings have everything after that.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Service_ReachesOnlyItsOwnSettings(bool isReal)
    {
        await using var machine = new Machine(isReal);
        IMelodySystem system = machine.StartProcess();
        foreach (string group in new[] { "a", "b", "melody.machine", "" })
        {
            JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => system.ChangeSettingsAsync(new ServiceSettingsRequest(group, [SettingEdit.Set("name", "text")]), default));
            Assert.AreEqual((JsonRpcErrorCodes.NotFound, $"a has no settings '{group}'. A service can change only its own ones."), (refusal.Code, refusal.Message));
        }
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => system.UseSettingsAsync(null, default));
        Assert.AreEqual((JsonRpcErrorCodes.WrongState, "System does not wait for a to use other settings. It has 10 seconds for that, and then the old ones come back."), (exception.Code, exception.Message));
        Assert.IsFalse(machine.Control.Disconnected.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WrongArguments_AreRefused_AndTheConnectionGoesOn(bool isReal)
    {
        await using var machine = new Machine(isReal);
        IMelodySystem system = machine.StartProcess();
        foreach (string name in new[] { "synced", "NETWORK", "", "\0" })
        {
            // It is a condition of another service, or of none.
            await AssertFailsAsync(() => system.SetConditionAsync(name, true, default));
        }
        foreach (string name in new[] { "Data", "", "kernel-log", "a\0b" })
        {
            await AssertFailsAsync(async () =>
            {
                using OwnedFd file = machine.Sockets.CreateOther();
                await system.KeepAsync(name, file, default);
            });
        }
        for (int i = 1; i < KeptDescriptors.MaxOfService; i++)
        {
            using OwnedFd file = machine.Sockets.CreateOther();
            await system.KeepAsync($"file{i}", file, default);
        }
        await AssertFailsAsync(async () =>
        {
            using OwnedFd file = machine.Sockets.CreateOther();
            await system.KeepAsync("other", file, default);
        });

        await system.SetConditionAsync("network", true, default);
        Assert.IsFalse(machine.Control.Disconnected.IsCompleted);
        Assert.AreEqual(KeptDescriptors.MaxOfService - 1, (await machine.RunAsync(() => machine.Kept.Get("a"))).Length);
        if (machine.Sockets.OpenCount is not null) await machine.UntilAsync(() => machine.Sockets.OpenCount == KeptDescriptors.MaxOfService - 1);

        static async Task AssertFailsAsync(Func<Task> call)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(call);
            Assert.IsTrue(exception.Code is JsonRpcErrorCodes.InvalidParams or JsonRpcErrorCodes.Denied or JsonRpcErrorCodes.Exhausted, $"{exception.Code}: {exception.Message}");
        }
    }

    [TestMethod]
    [DataRow("", 0, "not JSON")]
    [DataRow("\0\0\0\0", 0, "not JSON")]
    [DataRow("{", 0, "not JSON")]
    [DataRow("SSH-2.0-OpenSSH", 0, "not JSON")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open"}""", 0, "'contract'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{}}""", 0, "'contract'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1}}""", 1, "'connection'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1,"connection":{"$fd":0}}}""", 0, "'connection'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1,"connection":{"$fd":1}}}""", 1, "'connection'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1,"connection":{"$fd":-1}}}""", 1, "'connection'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1,"connection":7}}""", 1, "'connection'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1e99,"connection":{"$fd":0}}}""", 1, "'version'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":null,"version":1,"connection":{"$fd":0}}}""", 1, "'contract'")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/open","params":{"contract":"b","version":1,"connection":{"$fd":0}}}""", 1, "SOCK_SEQPACKET")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/power-off","params":{}}""", 16, "not served")]
    [DataRow("""{"jsonrpc":"2.0","method":"melody.system/setCondition","params":{"name":"synced","value":true}}""", 0, "does not declare")]
    public async Task Nonsense_EndsTheConnection_AndNothingElse(string text, int descriptors, string expected)
    {
        foreach (bool isReal in LinuxRuntimeInfo.IsSupportedLinuxTarget ? new[] { false, true } : [false])
        {
            // A packet without bytes is the end of a connection for the kernel.
            if (isReal && text.Length == 0) continue;
            await using var machine = new Machine(isReal);
            OwnedFd[] sent = [.. Enumerable.Range(0, descriptors).Select(_ => machine.Sockets.CreateOther())];
            await machine.Process.SendAsync(new JsonRpcMessage(Encoding.UTF8.GetBytes(text), sent), default);
            await machine.ReadToEndAsync();
            string? reason = await machine.GetEndAsync();
            Assert.IsNotNull(reason);
            Assert.StartsWith(Violation, reason);
            Assert.Contains(expected, reason);
            foreach (OwnedFd descriptor in sent) descriptor.Dispose();
            await machine.VerifyNothingHasHappenedAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MessageThatIsTooLarge_EndsTheConnection(bool isReal)
    {
        await using var machine = new Machine(isReal);
        _ = machine.Process.SendAsync(new JsonRpcMessage(Encoding.UTF8.GetBytes(new string(' ', 70_000) + "{}")), default).AsTask();
        Assert.StartsWith(Violation, (await machine.GetEndAsync())!);
        await machine.VerifyNothingHasHappenedAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManyConnectionsAtOnce_AreNoViolation(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process => process.OnAccept = static (_, _, _, _) => Task.CompletedTask;
        IMelodySystem system = machine.StartProcess();

        // The broker has limits of its own, and they end single connections.
        for (int i = 0; i < 200; i++)
        {
            using OwnedFd end = machine.CreateEnd();
            await system.OpenAsync("b", 1, end, default);
        }
        await system.SetConditionAsync("network", true, default);
        Assert.IsFalse(machine.Control.Disconnected.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndOfTheConnection_TellsWhatTheServiceHasSaid(bool isReal)
    {
        foreach ((JsonRpcException? reason, string? expected) in new (JsonRpcException?, string?)[]
        {
            (null, null),
            (new JsonRpcException(ServiceErrorCodes.Failed, "The disk is full."), "The disk is full."),
            (new JsonRpcException(ServiceErrorCodes.StartFailed, "No network."), "No network."),
            (new JsonRpcException(JsonRpcErrorCodes.ParseError, "What?"), $"{Violation}What?"),
        })
        {
            await using var machine = new Machine(isReal);
            machine.StartProcess();
            await machine.CloseProcessAsync(reason);
            Assert.AreEqual(expected, await machine.GetEndAsync());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProcessThatEnds_LeavesNoReason(bool isReal)
    {
        await using var machine = new Machine(isReal);
        await machine.Process.DisposeAsync();
        Assert.IsNull(await machine.GetEndAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallsOfAnOldProcess_HaveNoEffect(bool isReal)
    {
        await using var machine = new Machine(isReal);
        IMelodySystem system = machine.StartProcess();
        Assert.IsNull(await machine.Harness.ConnectAsync("c"));
        using OwnedFd end = machine.CreateEnd();
        using OwnedFd file = machine.Sockets.CreateOther();

        // The messages are already on their way when System closes its side. The next process has the same id, so they would count for it.
        await machine.Harness.Manager.Loop.InvokeAsync(() =>
        {
            Task.Run(() =>
            {
                _ = system.OpenAsync("b", 1, end, default);
                _ = IgnoreAsync(system.SetConditionAsync("network", true, default));
                _ = IgnoreAsync(system.KeepAsync("data", file, default));
            }).Wait();
            machine.Control.Dispose();
            return Task.CompletedTask;
        });
        Assert.IsNull(await machine.GetEndAsync());
        await machine.Harness.SettleAsync();
        Assert.AreEqual(ServiceState.Waiting, await machine.Harness.GetStateAsync("c"));
        end.Dispose();
        file.Dispose();
        await machine.VerifyNothingHasHappenedAsync();
        await machine.Harness.RunAsync(static manager => { _ = IgnoreAsync(manager.StopAsync("c")); });

        static async Task IgnoreAsync(Task call)
        {
            try
            {
                await call;
            }
            catch (JsonRpcException)
            {
            }
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ProcessThatEnds_LosesItsConnections(bool isReal, bool isStarted)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = process =>
        {
            process.OnAccept = static (_, _, _, _) => Task.CompletedTask;
            if (!isStarted) process.OnStart = FakeProcess.Never;
        };
        IMelodySystem system = machine.StartProcess();
        for (int i = 0; i < ConnectionBroker.MaxWaitingOfClient; i++)
        {
            using OwnedFd end = machine.CreateEnd();
            await system.OpenAsync("b", 1, end, default);
        }
        await machine.UntilAsync(() => machine.Client.ConnectionCount == ConnectionBroker.MaxWaitingOfClient);

        // The other ends stay open: a process can hide them in a socket that System keeps for the service. Its next process begins at 0, so it could take all places in a few starts.
        await machine.RunAsync(() =>
        {
            machine.Control.Dispose();
            return 0;
        });
        await machine.UntilAsync(() => machine.Client.ConnectionCount == 0);
        Assert.IsEmpty(await machine.RunAsync(() => machine.Broker.GetPairs()));
        Assert.AreEqual(0, await machine.RunAsync(() => machine.Broker.GetWaitingCount("b")));
        await machine.VerifyClientsHaveEndedAsync();
    }

    /// <summary>System with the service <c>a</c>, whose process is the test. It may call <c>b</c>, and <c>c</c> waits for its condition.</summary>
    private sealed class Machine : IAsyncDisposable, IMelodyProcess
    {
        private readonly ServiceLoop _processLoop;
        private readonly ConnectionBroker _broker;
        private readonly string _folder = Directory.CreateTempSubdirectory("melody-control-").FullName;
        private readonly List<IJsonRpcTransport> _clients = [];
        private JsonRpcConnection? _process;

        internal Machine(bool isReal, BrokerClient? client = null)
        {
            Client = client ?? new("a", 950, [new ContractRight("b", 1, [])]);
            Sockets = TestSockets.Create(isReal);
            _processLoop = ServiceLoop.Start("process");
            ServiceEntry[] services = [ManagerHarness.Service("a", uses: ["b"], sets: ["network"]), ManagerHarness.Service("b", sets: ["synced"]), ManagerHarness.Service("c", waitFor: ["network"])];
            Harness = new ManagerHarness(services);
            _broker = new ConnectionBroker(Harness.Manager, Sockets, Harness.Time);
            Harness.ConnectAsync("a").GetAwaiter().GetResult();
            (IJsonRpcTransport system, Process) = Sockets.CreateControlPair(Harness.Manager.Loop, _processLoop, ServicePlatform.GetMaxAttachments(JsonRpcContract<IMelodySystem>.Info));
            Settings = new SettingsManager(Harness.Manager, new ChangeGate(Harness.Manager.Loop), static _ => new SettingsOwner(ServiceRule.ImageSigner, IsTemporary: false), [], new SettingsStore(Path.Combine(_folder, "state", "settings"), Harness.Time),
                Path.Combine(_folder, "state", "settings.json"), Harness.Time);
            Control = RunAsync(() => new ServiceControl(Client, ["kernel-log"], system, Harness.Manager, _broker, Kept, Settings)).GetAwaiter().GetResult();
        }

        internal TestSockets Sockets { get; }

        internal ManagerHarness Harness { get; }

        internal KeptDescriptors Kept { get; } = new();

        internal SettingsManager Settings { get; }

        internal ServiceControl Control { get; }

        internal BrokerClient Client { get; }

        internal ConnectionBroker Broker => _broker;

        /// <summary>Gets the side of the process, for a test that sends its own messages.</summary>
        internal IJsonRpcTransport Process { get; }

        /// <summary>Starts a process that uses the types of the SDK.</summary>
        internal IMelodySystem StartProcess()
        {
            _process = new JsonRpcConnection(Process, new JsonRpcOptions { Context = _processLoop });
            _process.Serve<IMelodyProcess>(this);
            _process.Start();
            return _process.GetClient<IMelodySystem>();
        }

        /// <summary>Reads what System tells the process, until the end of the connection.</summary>
        internal Task ReadToEndAsync() => Task.Run(async () =>
        {
            // A receive goes on on the loop of the process. The test must not: it waits for the end of this loop.
            while (await Process.ReceiveAsync(100_000, default) is not null)
            {
            }
        });

        internal async Task CloseProcessAsync(JsonRpcException? reason) => await _process!.CloseAsync(reason);

        internal OwnedFd CreateEnd()
        {
            (IJsonRpcTransport own, OwnedFd end) = Sockets.CreatePair(_processLoop);
            _clients.Add(own);
            return end;
        }

        /// <summary>Waits until all connections of the process have ended.</summary>
        internal async Task VerifyClientsHaveEndedAsync()
        {
            foreach (IJsonRpcTransport client in _clients)
            {
                Task<bool> hasEnded = Task.Run(async () => await client.ReceiveAsync(1000, default) is null);
                Assert.IsTrue(await hasEnded.WaitAsync(ManagerHarness.Timeout));
            }
        }

        internal Task<string?> GetEndAsync() => Control.Disconnected.WaitAsync(ManagerHarness.Timeout);

        internal Task<T> RunAsync<T>(Func<T> action) => Harness.RunAsync(_ => action());

        internal async Task UntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string text = "")
        {
            for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; !await RunAsync(condition);)
            {
                Assert.IsLessThan(end, Environment.TickCount64, text);
                await Task.Delay(1);
            }
        }

        /// <summary>Checks that the messages have started nothing, that nothing is kept, and that no descriptor is left.</summary>
        internal async Task VerifyNothingHasHappenedAsync()
        {
            Assert.AreEqual(0, Harness.Launcher.Count("b"));
            Assert.IsEmpty(await RunAsync(() => Kept.Get("a")));
            if (Sockets.OpenCount is not null) await UntilAsync(() => Sockets.OpenCount == 0);
        }

        public async ValueTask DisposeAsync()
        {
            await RunAsync(() =>
            {
                Control.Dispose();
                Kept.Dispose();
                _broker.Dispose();
                return 0;
            });
            await GetEndAsync();
            if (_process is not null) await _process.CloseAsync();
            await Process.DisposeAsync();
            foreach (IJsonRpcTransport client in _clients) await client.DisposeAsync();
            if (Sockets.OpenCount is not null) await UntilAsync(() => Sockets.OpenCount == 0);
            await Harness.DisposeAsync();
            _processLoop.Stop();
            await _processLoop.Ended;
            Directory.Delete(_folder, recursive: true);
        }

        public Task StartAsync(StartInfo info, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task KeepSettingsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
