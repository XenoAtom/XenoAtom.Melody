// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Generated;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Each test runs with connections in memory, and on Linux with sockets.</summary>
[TestClass]
[DoNotParallelize]
public sealed class ConnectionBrokerTests
{
    private const string Log = "melody.log";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirstCall_StartsTheProviderAndWaitsForIt(bool isReal)
    {
        await using var machine = new Machine(isReal);
        BrokerClient client = CreateClient(new ContractRight(Log, 1, ["read"]));
        var isReady = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => isReady.Task;

        Task<LogBoot[]> boots = ReadAsync(machine.Open<ILog>(client).ListBootsAsync());
        await machine.UntilAsync(() => machine.Harness.Launcher.Processes.Count == 1);
        Assert.AreEqual(1, await machine.RunAsync(broker => broker.GetWaitingCount(Log)));
        Assert.IsFalse(boots.IsCompleted);

        isReady.SetResult();
        Assert.HasCount(1, await boots.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(0, await machine.RunAsync(broker => broker.GetWaitingCount(Log)));
        Assert.AreEqual((client.Id, Log), (await machine.RunAsync(broker => broker.GetPairs())).Single());

        // The provider learns who calls, and only what the image has granted for this contract.
        Assert.AreEqual("a.client", machine.Caller!.Component);
        Assert.AreEqual(950u, machine.Caller.User);
        CollectionAssert.AreEqual(new[] { "melody.log/read" }, machine.Caller.Permissions);
        ServiceExplanation explanation = await machine.Harness.RunAsync(manager => manager.Explain(Log, 0));
        Assert.AreEqual("demand", explanation.Reason);
        Assert.AreEqual("a.client", explanation.RequestedBy);
    }

    [TestMethod]
    [DataRow(false, "melody.log", 1)]
    [DataRow(true, "melody.log", 1)]
    [DataRow(false, "melody.services", 2)]
    [DataRow(false, "melody.nothing", 1)]
    [DataRow(false, "", int.MinValue)]
    [DataRow(true, "\0\n../é", 0)]
    public async Task ContractWithoutAGrant_IsDenied(bool isReal, string contract, int version)
    {
        await using var machine = new Machine(isReal);
        BrokerClient client = CreateClient(new ContractRight("melody.services", 1, []), new ContractRight("other.log", 1, ["read"]));
        JsonRpcException exception = await machine.GetEndAsync(client, contract, version);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.IsEmpty(machine.Harness.Launcher.Processes, "Somebody without a grant can start nothing.");
        await machine.UntilAsync(() => client.ConnectionCount == 0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContractThatNobodyOffers_IsNotFound(bool isReal)
    {
        await using var machine = new Machine(isReal);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await machine.GetEndAsync(new BrokerClient("melody.devlink", 0, null), "melody.nothing", 1)).Code);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await machine.GetEndAsync(new BrokerClient("melody.devlink", 0, null), Log, 2)).Code);
    }

    /// <summary>Whoever offers a contract to the PCs sees <c>melody.devlink</c>. Only System knows more.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderDoesNotLearnThePc(bool isReal)
    {
        await using var machine = new Machine(isReal);
        ILog log = machine.Connect(new BrokerClient("melody.devlink", 908, null), Log, 1, pc: new RelayedPc(new string('a', 64), "desk")).GetClient<ILog>();
        await ReadAsync(log.ListBootsAsync()).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("melody.devlink", machine.Caller!.Component);
        Assert.IsNull(machine.Caller.Pc);
    }

    /// <summary>System serves its own contracts on the loop that also starts and watches the services.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionsOfOneClientToSystem_HaveOneShare(bool isReal)
    {
        await using var machine = new Machine(isReal);
        BrokerClient one = CreateClient(new ContractRight("melody.services", 1, [])), other = CreateClient(new ContractRight("melody.services", 1, []));
        foreach (BrokerClient client in new[] { one, one, other }) await machine.Open<IServices>(client).ListAsync().WaitAsync(ManagerHarness.Timeout);

        LoopShare[] shares = await machine.RunAsync(_ => machine.Sockets.Shares.ToArray());
        Assert.HasCount(3, shares);
        Assert.AreSame(shares[0], shares[1]);
        Assert.AreNotSame(shares[0], shares[2]);
    }

    /// <summary>The PC calls the service that it has just deployed, through a process that started before.</summary>
    [TestMethod]
    public async Task AllContracts_AreThoseOfTheMachineThen()
    {
        await using var machine = new Machine(isReal: false);
        BootPlan plan = machine.Harness.Manager.Plan with { IsDevelopment = true };
        ServiceManifest link = ManagerHarness.Service("a.link").Manifest with { Use = new() { AllContracts = true } };
        var client = new BrokerClient("a.link", ServiceRights.Compute(plan, link, new ServiceRule { Id = "a.link", Uid = 950, Contracts = ["*"] }));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await machine.GetEndAsync(client, "a.new", 1)).Code);

        ServiceEntry added = ManagerHarness.Service("a.new");
        added = added with { Manifest = added.Manifest with { Provides = [added.Manifest.Provides[0] with { Permissions = new() { ["set"] = PermissionLevel.Restricted } }] } };
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan with { Services = [.. plan.Services, added] }, manager.Policy));
        machine.Connect(client, "a.new", 1);
        await machine.UntilAsync(() => machine.Caller is not null);
        Assert.AreEqual("a.link", machine.Caller!.Component);
        CollectionAssert.AreEqual(new[] { "a.new/set" }, machine.Caller.Permissions);
    }

    /// <summary>The plan, the rights, the broker and the generated code of the provider together.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientsOfTwoMajorVersions_ReachTheSameProcess(bool isReal)
    {
        await using var machine = new Machine(isReal);
        ServiceEntry provider = ManagerHarness.Service(TwoVersions.Id);
        ProvidedContract offered = provider.Manifest.Provides[0] with { Permissions = new() { ["set"] = PermissionLevel.Restricted } };
        provider = provider with { Manifest = provider.Manifest with { Provides = [offered, offered with { Version = new(2, 0) }] } };
        BootPlan plan = machine.Harness.Manager.Plan;
        plan = plan with { Services = [.. plan.Services, provider] };
        await machine.Harness.RunAsync(manager => manager.ChangePlan(plan, manager.Policy));
        var names = new TwoVersions();
        machine.Serve = (connection, contract, version) => Assert.IsTrue(MelodyServiceInfo<TwoVersions>.Info.Serve(connection, names, contract, version));

        // Both have the same grant, which does not name a version.
        BrokerClient oldClient = CreateNameClient("a.old", 1), newClient = CreateNameClient("a.new", 2);
        IName first = machine.Open<IName>(oldClient);
        IName2 second = machine.Open<IName2>(newClient);
        await first.SetAsync("one").WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("one, set by a.old", await second.GetAsync(withOwner: true).WaitAsync(ManagerHarness.Timeout));
        await second.SetAsync("two").WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("two", await first.GetAsync().WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(1, machine.Harness.Launcher.Processes);

        // A client opens only the version that it asks for, also when the provider has the other one.
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await machine.GetEndAsync(oldClient, TwoVersions.Id, 2)).Code);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await machine.GetEndAsync(newClient, TwoVersions.Id, 1)).Code);

        // A permission in one version is none in the other one.
        BrokerClient both = CreateClient(new ContractRight(TwoVersions.Id, 1, ["set"]), new ContractRight(TwoVersions.Id, 2, []));
        await machine.Open<IName>(both).SetAsync("three").WaitAsync(ManagerHarness.Timeout);
        JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<IName2>(both).SetAsync("four").WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual((JsonRpcErrorCodes.Denied, "test.name/set"), (refusal.Code, refusal.Permission));

        BrokerClient CreateNameClient(string id, int major)
        {
            ServiceManifest manifest = ManagerHarness.Service(id).Manifest with { Use = new() { Contracts = [new() { Contract = TwoVersions.Id, Version = new(major, 0), Permissions = ["set"] }] } };
            return new BrokerClient(id, ServiceRights.Compute(plan, manifest, new ServiceRule { Id = id, Uid = 950, Contracts = ["test.name/set"] }));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedStart_EndsTheClientsThatWait(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("The disk is full.");
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        JsonRpcException exception = await machine.GetEndAsync(client, Log, 1);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.Contains("The disk is full.", exception.Message);
        await machine.UntilAsync(() => client.ConnectionCount == 0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServiceThatHasFailed_IsRefusedAtOnce(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static _ => throw new InvalidOperationException("No memory.");
        for (int i = 0; i < 5; i++)
        {
            Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await machine.GetEndAsync(CreateClient(new ContractRight(Log, 1, [])), Log, 1)).Code);
            await machine.Harness.AdvanceAsync(2);
        }
        Assert.AreEqual(ServiceState.Failed, await machine.Harness.GetStateAsync(Log));
        JsonRpcException exception = await machine.GetEndAsync(CreateClient(new ContractRight(Log, 1, [])), Log, 1);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.Contains("No memory.", exception.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderThatCrashes_ReachesItsClients(bool isReal)
    {
        await using var machine = new Machine(isReal);

        // As with a descriptor that is still on its way when the process dies: nobody has read it, and only System can end the connection.
        machine.Harness.Launcher.Prepare = static process => process.OnAccept = static (_, _, _, _) => Task.CompletedTask;
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        JsonRpcConnection connection = machine.Connect(client, Log, 1);
        await machine.UntilAsync(() => machine.Harness.Launcher.Processes.Count == 1);
        await machine.Harness.SettleAsync();
        Assert.IsFalse(connection.Completion.IsCompleted);

        await machine.Harness.ProcessAsync(Log, static process => process.End(signal: 11));
        await connection.Completion.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(0, client.ConnectionCount);

        // The next connection goes to the next process.
        machine.Harness.Launcher.Prepare = null;
        Task<LogBoot[]> boots = ReadAsync(machine.Open<ILog>(CreateClient(new ContractRight(Log, 1, ["read"]))).ListBootsAsync());
        await machine.Harness.AdvanceAsync(1);
        Assert.HasCount(1, await boots.WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(2, machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopOfAProvider_LetsItAnswer(bool isReal)
    {
        await using var machine = new Machine(isReal);
        var stop = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStop = async (process, _) =>
        {
            await stop.Task;
            process.End(exitCode: 0);
        };
        var answer = new TaskCompletionSource();
        machine.BeforeAnswer = answer.Task;
        Task<LogBoot[]> boots = ReadAsync(machine.Open<ILog>(CreateClient(new ContractRight(Log, 1, ["read"]))).ListBootsAsync());
        await machine.UntilAsync(() => machine.Calls == 1);

        Task stopped = machine.Harness.RunAsync(static manager => { _ = manager.StopAsync(Log); });
        await stopped;
        Assert.AreEqual(ServiceState.Stopping, await machine.Harness.GetStateAsync(Log));
        answer.SetResult();
        Assert.HasCount(1, await boots.WaitAsync(ManagerHarness.Timeout));
        stop.SetResult();
        await machine.UntilAsync(() => machine.Harness.Manager.List().Single().State == ServiceState.Stopped);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderThatStops_GetsNoNewConnection(bool isReal)
    {
        await using var machine = new Machine(isReal);
        var stop = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStop = async (process, _) =>
        {
            await stop.Task;
            process.End(exitCode: 0);
        };
        await machine.Harness.RunAsync(static manager => { _ = manager.StartAsync(Log, "test"); });
        await machine.UntilAsync(() => machine.Harness.Manager.GetReadyProcess(Log) is not null);
        await machine.Harness.RunAsync(static manager => { _ = manager.StopAsync(Log); });
        Assert.AreEqual(ServiceState.Stopping, await machine.Harness.GetStateAsync(Log));

        // Its calls would end with the process, and nobody would know whether they ran.
        Task<LogBoot[]> boots = ReadAsync(machine.Open<ILog>(CreateClient(new ContractRight(Log, 1, ["read"]))).ListBootsAsync());
        await machine.UntilAsync(() => machine.Broker.GetWaitingCount(Log) == 1);
        await machine.Harness.SettleAsync();
        Assert.IsNull(machine.Caller);
        Assert.HasCount(1, machine.Harness.Launcher.Processes);

        stop.SetResult();
        Assert.HasCount(1, await boots.WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(2, machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderThatHangs_LosesItsClientsAtOnce(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process =>
        {
            process.OnPing = FakeProcess.Never;
            process.IsAbortIgnored = true;
            process.OnAccept = static (_, _, _, _) => Task.CompletedTask;
        };
        JsonRpcConnection connection = machine.Connect(CreateClient(new ContractRight(Log, 1, [])), Log, 1);
        await machine.UntilAsync(() => machine.Harness.Launcher.Processes.Count == 1);
        while (await machine.Harness.GetStateAsync(Log) == ServiceState.Ready)
        {
            Assert.IsFalse(connection.Completion.IsCompleted);
            await machine.Harness.AdvanceAsync(1);
        }

        // Without another second: it has the time to stop only when somebody has asked it to.
        await connection.Completion.WaitAsync(ManagerHarness.Timeout);
        Assert.IsFalse(machine.Harness.Launcher.Last(Log).HasEnded);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefusalThatCannotBeSent_StillEndsTheConnection(bool isReal)
    {
        await using var machine = new Machine(isReal);
        var isReady = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => isReady.Task;
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        JsonRpcConnection first = machine.Connect(client, Log, 1);
        JsonRpcConnection second = machine.Connect(client, Log, 1);
        await machine.UntilAsync(() => client.ConnectionCount == 2);

        // Only the first one, so the second one still learns the reason.
        machine.Sockets.FailingTransports = 1;
        isReady.SetException(new JsonRpcException(ServiceErrorCodes.StartFailed, "The disk is full."));
        await first.Completion.WaitAsync(ManagerHarness.Timeout);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Completion.WaitAsync(ManagerHarness.Timeout));
        Assert.Contains("The disk is full.", exception.Message);
        await machine.UntilAsync(() => client.ConnectionCount == 0);

        // Many of them do not use up the places of the client.
        machine.Sockets.FailingTransports = ConnectionBroker.MaxConnectionsOfClient * 2;
        for (int i = 0; i < ConnectionBroker.MaxConnectionsOfClient; i++)
        {
            await machine.Connect(client, "melody.nothing", 1).Completion.WaitAsync(ManagerHarness.Timeout);
        }
        Assert.AreEqual(0, client.ConnectionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderThatTakesNoConnection_IsUnavailable(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process => process.OnAccept = static (_, _, _, _) => FakeProcess.Fail("Too much waits.", JsonRpcErrorCodes.Exhausted);
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await machine.GetEndAsync(client, Log, 1)).Code);
        await machine.UntilAsync(() => client.ConnectionCount == 0);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndThatIsStillSent_StaysOpen(bool isReal)
    {
        await using var machine = new Machine(isReal);

        // The provider reads nothing at the moment, so the message with the descriptor waits. If the descriptor were closed now, the message could not leave, and the provider would lose
        // its connection to System because of a client.
        var isSent = new TaskCompletionSource();
        OwnedFd? end = null;
        machine.Harness.Launcher.Prepare = process => process.OnAccept = (_, _, _, connection) =>
        {
            end = connection;
            return isSent.Task;
        };
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        JsonRpcConnection connection = machine.Connect(client, Log, 1);
        await machine.UntilAsync(() => end is not null);
        await connection.CloseAsync();
        await machine.UntilAsync(() => machine.Broker.GetPairs().Length == 0);
        Assert.IsFalse(end!.IsClosed);
        Assert.AreEqual(1, client.ConnectionCount, "It is still an open file of System because of this client.");

        isSent.SetResult();
        await machine.UntilAsync(() => end.IsClosed);
        Assert.AreEqual(0, client.ConnectionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientThatEnds_IsForgotten(bool isReal)
    {
        await using var machine = new Machine(isReal);
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        var isReady = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => isReady.Task;

        JsonRpcConnection waiting = machine.Connect(client, Log, 1);
        await machine.UntilAsync(() => client.ConnectionCount == 1);
        await waiting.CloseAsync();
        await machine.UntilAsync(() => client.ConnectionCount == 0);

        JsonRpcConnection used = machine.Connect(client, Log, 1);
        isReady.SetResult();
        await machine.UntilAsync(() => machine.Caller is not null);
        Assert.HasCount(1, await machine.RunAsync(broker => broker.GetPairs()));
        await used.CloseAsync();
        await machine.UntilAsync(() => client.ConnectionCount == 0);
        Assert.IsEmpty(await machine.RunAsync(broker => broker.GetPairs()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndOfAClient_EndsItsConnectionsToSystem(bool isReal)
    {
        await using var machine = new Machine(isReal);
        BrokerClient client = CreateClient(new ContractRight("melody.services", 1, [])), other = CreateClient(new ContractRight("melody.services", 1, []));
        JsonRpcConnection connection = machine.Connect(client, "melody.services", 1);
        IServices services = machine.Open<IServices>(other);
        Assert.HasCount(1, await connection.GetClient<IServices>().ListAsync());
        await services.ListAsync();

        await machine.RunAsync(broker =>
        {
            broker.EndClient(client);
            return 0;
        });
        await connection.Completion.WaitAsync(ManagerHarness.Timeout);
        await machine.UntilAsync(() => client.ConnectionCount == 0);
        Assert.HasCount(1, await services.ListAsync());
        Assert.AreEqual(1, other.ConnectionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlySoManyConnections_WaitForOneProvider(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        BrokerClient greedy = CreateClient(new ContractRight(Log, 1, []));
        for (int i = 0; i < ConnectionBroker.MaxWaitingOfClient; i++) machine.Connect(greedy, Log, 1);
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await machine.GetEndAsync(greedy, Log, 1)).Code);

        // The others still have their places, until all are taken.
        while (await machine.RunAsync(broker => broker.GetWaitingCount(Log)) < ConnectionBroker.MaxWaiting) machine.Connect(CreateClient(new ContractRight(Log, 1, [])), Log, 1);
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await machine.GetEndAsync(CreateClient(new ContractRight(Log, 1, [])), Log, 1)).Code);
        Assert.AreEqual(ConnectionBroker.MaxWaiting, await machine.RunAsync(broker => broker.GetWaitingCount(Log)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientWithManyConnections_TakesNoMoreFiles(bool isReal)
    {
        await using var machine = new Machine(isReal);
        BrokerClient client = CreateClient(new ContractRight("melody.services", 1, []));
        for (int i = 0; i < ConnectionBroker.MaxConnectionsOfClient; i++) machine.Connect(client, "melody.services", 1);
        await machine.UntilAsync(() => client.ConnectionCount == ConnectionBroker.MaxConnectionsOfClient);

        // Without a reason, because that would also need a file.
        await machine.Connect(client, "melody.services", 1).Completion.WaitAsync(ManagerHarness.Timeout);
        await machine.Connect(client, "melody.nothing", 1).Completion.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(ConnectionBroker.MaxConnectionsOfClient, client.ConnectionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DescriptorThatIsNoConnection_IsClosed(bool isReal)
    {
        await using var machine = new Machine(isReal);
        OwnedFd other = machine.Sockets.CreateOther();
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []));
        await machine.RunAsync(broker =>
        {
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Assert.ThrowsExactly<JsonRpcException>(() => broker.Open(client, Log, 1, other)).Code);
            return 0;
        });
        Assert.IsTrue(other.IsClosed);
        Assert.AreEqual(0, client.ConnectionCount);
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task ContractOfSystem_TakesTheDescriptorsOfItsMethods()
    {
        await using var machine = new Machine(isReal: true);
        var packages = new DescriptorPackages();
        await machine.RunAsync(broker =>
        {
            broker.Provide<IPackages>(packages);
            return 0;
        });
        JsonRpcContractInfo contract = JsonRpcContract<IPackages>.Info;
        IPackages client = machine.Connect(CreateClient(new ContractRight(contract.Name, contract.Version, ["apply"])), contract.Name, contract.Version, ServicePlatform.GetMaxAttachments(contract)).GetClient<IPackages>();

        using OwnedFd os = OpenNull(), kernel = OpenNull(), initramfs = OpenNull();
        CopyProgress[] progress = await ReadAsync(client.WriteOtherCopyAsync("{}", null, os, kernel, initramfs)).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual("3 descriptors", progress.Single().Step);

        static OwnedFd OpenNull()
        {
            OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec);
            return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, in how).ThrowIfError("open /dev/null");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Services_AreOfferedBySystem(bool isReal)
    {
        await using var machine = new Machine(isReal);
        IServices services = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, [])));
        Assert.AreEqual(Log, (await services.ListAsync()).Single().Id);
        ContractInfo[] contracts = await services.ListContractsAsync();
        CollectionAssert.AreEqual(new[] { $"{Log} {Log}", "melody.services melody.system" }, contracts.Select(static contract => $"{contract.Name} {contract.Provider}").ToArray());
        Assert.AreEqual("1.0", contracts[1].Version);
        CollectionAssert.AreEqual(new[] { "change-settings", "control", "power", "read-settings" }, contracts[1].Permissions);

        // Everybody can look, but not change anything.
        foreach (Func<Task> call in new Func<Task>[] { () => services.StartAsync(Log), () => services.StopAsync(Log), () => services.RestartAsync(Log), () => services.PowerOffAsync(), () => services.RebootAsync(), () => services.StartGenerationAsync(null) })
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(call);
            Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        }
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
        Assert.IsEmpty(machine.Ended);

        // One permission is not the other one.
        IServices control = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["control"])));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => control.PowerOffAsync())).Code);
        await using IAsyncEnumerator<ServiceStatus[]> states = control.WatchAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.AreEqual(ServiceState.Stopped, states.Current.Single().State);
        await control.StartAsync(Log);
        while (states.Current.Single().State != ServiceState.Ready) Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(ManagerHarness.Timeout));
        ServiceExplanation explanation = await control.ExplainAsync(Log);
        Assert.AreEqual("hand", explanation.Reason);
        Assert.AreEqual("a.client", explanation.RequestedBy);
        Assert.AreEqual(Log, (await control.GetBootTraceAsync()).Services.Single().Service);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => control.ExplainAsync("melody.nothing"))).Code);
        machine.LeftOut["sample.zone"] = "PLAN010: It needs replace:sample.clock, which nobody has accepted.";
        JsonRpcException leftOut = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => control.ExplainAsync("sample.zone"));
        Assert.AreEqual((JsonRpcErrorCodes.NotFound, "The installed package sample.zone does not run: PLAN010: It needs replace:sample.clock, which nobody has accepted."), (leftOut.Code, leftOut.Message));
        await control.StopAsync(Log);

        IServices power = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["power"])));
        await power.RebootAsync();
        await power.PowerOffAsync();
        CollectionAssert.AreEqual(new[] { "reboot by a.client", "poweroff by a.client" }, machine.Ended);

        // PID 1 decides at the end whether a generation is complete.
        machine.Ended.Clear();
        foreach (string? missing in new[] { null, "added", "", "../added" })
        {
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => power.StartGenerationAsync(missing))).Code);
        }
        Directory.CreateDirectory(machine.Generations.GetGenerationDirectory("added"));
        await power.StartGenerationAsync("added");
        Directory.CreateDirectory(machine.Generations.GetGenerationDirectory("works"));
        machine.Generations.ConfirmActiveGeneration("works");
        await power.StartGenerationAsync(null);
        CollectionAssert.AreEqual(new[] { "restart added by a.client", "restart works by a.client" }, machine.Ended);

        // A deployment asks the PC whether it still reaches the machine. Nobody would do it here.
        File.WriteAllText(Path.Combine(machine.Generations.GetGenerationDirectory("added"), GenerationStore.DeployedFileName), "");
        JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => power.StartGenerationAsync("added"));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, refusal.Code);
        StringAssert.Contains(refusal.Message, "melody deploy --system");
        machine.Generations.ConfirmActiveGeneration("added");
        machine.Generations.ConfirmActiveGeneration("works");
        await power.StartGenerationAsync("added");
        Assert.HasCount(3, machine.Ended);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiskThatHangs_DoesNotStopSystem(bool isCancelled)
    {
        await using var machine = new Machine(isReal: false);
        using var disk = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var search = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        machine.BeforeSearch = () =>
        {
            search.SetResult();
            disk.Wait(ManagerHarness.Timeout);
        };
        Directory.CreateDirectory(machine.Generations.GetGenerationDirectory("added"));
        IServices power = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["power"])));

        Task start = power.StartGenerationAsync("added", cancellation.Token);
        await search.Task.WaitAsync(ManagerHarness.Timeout);
        Assert.HasCount(1, await power.ListAsync().WaitAsync(ManagerHarness.Timeout / 2), "The loop goes on.");
        Assert.IsFalse(start.IsCompleted);
        if (isCancelled)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(ManagerHarness.Timeout / 2));

            // The client gives up at once. System has read of it only when it answers the next call.
            await power.ListAsync().WaitAsync(ManagerHarness.Timeout / 2);
        }

        disk.Set();
        if (!isCancelled) await start.WaitAsync(ManagerHarness.Timeout);
        await power.ListAsync();
        CollectionAssert.AreEqual(isCancelled ? Array.Empty<string>() : ["restart added by a.client"], machine.Ended);
    }

    [TestMethod]
    public async Task StartOfAGeneration_AndAnotherChange_ExcludeEachOther()
    {
        await using var machine = new Machine(isReal: false);
        Directory.CreateDirectory(machine.Generations.GetGenerationDirectory("added"));
        IServices power = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["power"])));
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("The settings of sample.log change.", 1));
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => power.StartGenerationAsync("added"));
        Assert.AreEqual((ServicesErrorCodes.Busy, "The settings of sample.log change."), (refused.Code, refused.Message));
        Assert.IsEmpty(machine.Ended);
        await power.RebootAsync();
        CollectionAssert.AreEqual(new[] { "reboot by a.client" }, machine.Ended, "The end of the machine does not wait for anything.");

        await machine.Harness.RunAsync(_ => other.Dispose());
        string? busy = null;
        machine.BeforeSearch = () => busy = machine.Gate.Busy;
        await power.StartGenerationAsync("added");
        Assert.AreEqual("Another generation of System starts, because a.client has asked for it. Wait until it runs, and try again.", busy);
        Assert.HasCount(2, machine.Ended);
    }

    [TestMethod]
    public async Task RescueMode_GoesBackToTheNormalSystem()
    {
        await using var machine = new Machine(isReal: false, isNormal: false);
        IServices power = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["power"])));
        await power.StartGenerationAsync(null);
        machine.Generations.ConfirmActiveGeneration("works");
        await power.StartGenerationAsync(null);
        Directory.CreateDirectory(machine.Generations.GetGenerationDirectory("added"));
        await power.StartGenerationAsync("added");
        CollectionAssert.AreEqual(new[] { "restart by a.client", "restart by a.client", "restart added by a.client" }, machine.Ended);
    }

    /// <summary>The dashboard has <c>control</c>, to start the demo.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Settings_HavePermissionsOfTheirOwn(bool isReal)
    {
        await using var machine = new Machine(isReal);
        foreach (string[] permissions in new string[][] { [], ["control"], ["power"], ["control", "power"] })
        {
            IServices other = Open(permissions);
            await AssertDeniedAsync("read-settings", () => other.ListSettingsAsync(Log));
            await AssertDeniedAsync("change-settings", () => other.ChangeSettingAsync(Log, "level", "warn"));
            await AssertDeniedAsync("change-settings", () => other.ChangeSettingAsync(Log, "level", null));
        }

        // Each of the two gives nothing else, and the refused calls have changed nothing.
        IServices read = Open("read-settings"), change = Open("change-settings");
        Assert.AreEqual("default", (await read.ListSettingsAsync(Log)).Single().Source);
        await AssertDeniedAsync("change-settings", () => read.ChangeSettingAsync(Log, "level", "warn"));
        await AssertDeniedAsync("read-settings", () => change.ListSettingsAsync(Log));
        await change.ChangeSettingAsync(Log, "level", "warn");
        Assert.AreEqual("warn", (await read.ListSettingsAsync(Log)).Single().Value);
        foreach (IServices services in new[] { read, change })
        {
            await AssertDeniedAsync("control", () => services.StartAsync(Log));
            await AssertDeniedAsync("power", () => services.RebootAsync());
        }
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
        Assert.IsEmpty(machine.Ended);

        IServices Open(params string[] permissions) => machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, permissions)));

        static async Task AssertDeniedAsync(string permission, Func<Task> call)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(call);
            Assert.AreEqual((JsonRpcErrorCodes.Denied, $"melody.services/{permission}"), (exception.Code, exception.Permission));
        }
    }

    [TestMethod]
    public async Task AnOldSettingsCallCannotHoldTheGateForAnEndlessStart()
    {
        await using var machine = new Machine(isReal: false);
        IServices services = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["change-settings", "control"])));
        await services.StartAsync(Log);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource();
        machine.Harness.Launcher.OnPrepare = _ =>
        {
            preparing.TrySetResult();
            return prepared.Task;
        };
        Task change = services.ChangeSettingAsync(Log, "level", "warn");
        await preparing.Task.WaitAsync(ManagerHarness.Timeout);
        await machine.Harness.AdvanceAsync(90);
        string? busy = await machine.Harness.RunAsync(_ => machine.Gate.Busy);
        prepared.SetResult();
        Assert.IsNull(busy);
        Assert.AreEqual(ServicesErrorCodes.StartFailed, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => change.WaitAsync(ManagerHarness.Timeout))).Code);
        await services.StopAsync(Log);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangedSetting_StartsTheServiceAgain(bool isReal)
    {
        await using var machine = new Machine(isReal);
        FakeLauncher launcher = machine.Harness.Launcher;
        IServices services = machine.Open<IServices>(CreateClient(new ContractRight("melody.services", 1, ["change-settings", "control", "read-settings"])));
        Assert.AreEqual(new ServiceSetting("level", "info", "default", "What is stored."), (await services.ListSettingsAsync(Log)).Single());

        // A service that nobody needs does not start for this.
        await services.ChangeSettingAsync(Log, "level", "warn");
        Assert.AreEqual(new ServiceSetting("level", "warn", "machine", "What is stored."), (await services.ListSettingsAsync(Log)).Single());
        Assert.IsEmpty(launcher.Processes);

        await services.StartAsync(Log);
        await services.ChangeSettingAsync(Log, "level", "warn");
        Assert.HasCount(1, launcher.Processes);
        await services.ChangeSettingAsync(Log, "level", null);
        Assert.HasCount(2, launcher.Processes);

        // The caller hears that the service does not like the value, and can correct it at once.
        launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("There is no such level.");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => services.ChangeSettingAsync(Log, "level", "nonsense"));
        Assert.AreEqual(ServicesErrorCodes.StartFailed, exception.Code);
        Assert.AreEqual("There is no such level.", exception.Message);
        Assert.AreEqual("nonsense", (await services.ListSettingsAsync(Log)).Single().Value);
        launcher.Prepare = null;
        await machine.Harness.ProcessAsync(Log, static process => process.End(exitCode: 1));
        await services.ChangeSettingAsync(Log, "level", "debug");
        Assert.AreEqual(ServiceState.Ready, (await services.ListAsync()).Single().State);

        // One that knows its values refuses them before it starts. It runs with the value below, and the caller hears that too.
        launcher.Prepare = static process => process.OnCheckSettings = static (_, values) => Task.FromResult<SettingProblem[]>(values.Contains("loud") ? [new SettingProblem("level", "There is no such level.")] : []);
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => services.ChangeSettingAsync(Log, "level", "loud"));
        Assert.AreEqual((ServicesErrorCodes.StartFailed, "The value is saved, but it does not count, because melody.log refuses it: level: There is no such level."), (exception.Code, exception.Message));
        Assert.AreEqual(ServiceState.Ready, (await services.ListAsync()).Single().State);
        Assert.AreEqual(new ServiceSetting("level", "info", "default", "What is stored.", "What this machine sets does not count: There is no such level."), (await services.ListSettingsAsync(Log)).Single());
        JsonRpcException repeated = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => services.ChangeSettingAsync(Log, "level", "loud"));
        Assert.AreEqual((exception.Code, exception.Message), (repeated.Code, repeated.Message));
        await services.ChangeSettingAsync(Log, "level", "warn");
        Assert.AreEqual(new ServiceSetting("level", "warn", "machine", "What is stored."), (await services.ListSettingsAsync(Log)).Single());
        await services.StopAsync(Log);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndOfTheBroker_EndsAllConnections(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        BrokerClient client = CreateClient(new ContractRight(Log, 1, []), new ContractRight("melody.services", 1, []));
        JsonRpcConnection waiting = machine.Connect(client, Log, 1);
        JsonRpcConnection own = machine.Connect(client, "melody.services", 1);
        await machine.UntilAsync(() => client.ConnectionCount == 2);
        await machine.RunAsync(static broker =>
        {
            broker.Dispose();
            return 0;
        });
        await waiting.Completion.WaitAsync(ManagerHarness.Timeout);
        await own.Completion.WaitAsync(ManagerHarness.Timeout);
        await machine.Connect(client, Log, 1).Completion.WaitAsync(ManagerHarness.Timeout);
    }

    private static BrokerClient CreateClient(params ContractRight[] contracts) => new("a.client", 950, contracts);

    private static async Task<T[]> ReadAsync<T>(IAsyncEnumerable<T> items)
    {
        var result = new List<T>();
        await foreach (T item in items) result.Add(item);
        return [.. result];
    }

    /// <summary>The real manager and the real broker. Only the processes, and in memory the sockets, are played.</summary>
    private sealed class Machine : IAsyncDisposable, ILog
    {
        private readonly string _folder;
        private readonly ServiceLoop _clients;
        private readonly List<JsonRpcConnection> _connections = [];
        private readonly ConnectionBroker _broker;

        internal Machine(bool isReal, bool isNormal = true)
        {
            // First, because it ends the test where there are no sockets, and a loop that nobody stops would keep the process alive.
            Sockets = TestSockets.Create(isReal);
            _folder = Directory.CreateTempSubdirectory("melody-broker-").FullName;
            Generations = new GenerationStore(_folder);
            _clients = ServiceLoop.Start("clients");
            ServiceEntry log = ManagerHarness.Service(Log);
            log = log with
            {
                Manifest = log.Manifest with
                {
                    Provides = [log.Manifest.Provides[0] with { Permissions = new() { ["read"] = PermissionLevel.Sensitive, ["add-source"] = PermissionLevel.Restricted } }],
                    Settings = new(StringComparer.Ordinal) { [Log] = TestSettings.Json(TestSettings.Schema(Log, """ "level": { "description": "What is stored.", "type": "string", "default": "info" } """)) },
                },
            };
            Harness = new ManagerHarness(log);
            _broker = new ConnectionBroker(Harness.Manager, Sockets, Harness.Time);
            Gate = new ChangeGate(Harness.Manager.Loop);
            var settings = new SettingsManager(Harness.Manager, Gate, static _ => new SettingsOwner("image", IsTemporary: false), [], new SettingsStore(Path.Combine(_folder, "state", "settings"), Harness.Time), Path.Combine(_folder, "state", "settings.json"), Harness.Time);
            Harness.Manager.GetSettings = settings.GetForStartAsync;
            Serve = (connection, _, _) => connection.Serve<ILog>(this);
            Harness.Launcher.Created = process => process.OnAccept = Accept;
            Harness.Manager.Loop.InvokeAsync(() =>
            {
                _broker.Provide<IServices>(new ServicesService(Harness.Manager, _broker, settings, Gate, id => { BeforeSearch(); return ServicesService.FindGeneration(Generations, id); }, isNormal, (message, by) => Ended.Add($"{message.ToString()} by {by}"))
                {
                    FindLeftOut = id => LeftOut.GetValueOrDefault(id),
                });
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
        }

        internal TestSockets Sockets { get; }

        internal ManagerHarness Harness { get; }

        internal ConnectionBroker Broker => _broker;

        internal ChangeGate Gate { get; }

        internal ServiceCaller? Caller { get; private set; }

        internal int Calls { get; private set; }

        internal Task BeforeAnswer { get; set; } = Task.CompletedTask;

        /// <summary>Gets or sets how a process offers a contract to a client.</summary>
        internal Action<JsonRpcConnection, string, int> Serve { get; set; }

        internal List<string> Ended { get; } = [];

        /// <summary>Gets the installed packages that do not run, with the reason.</summary>
        internal Dictionary<string, string> LeftOut { get; } = [];

        internal GenerationStore Generations { get; }

        /// <summary>Gets or sets what happens before the generations are read from the disk.</summary>
        internal Action BeforeSearch { get; set; } = static () => { };

        internal JsonRpcConnection Connect(BrokerClient client, string contract, int version, int maxAttachments = 0, RelayedPc? pc = null)
        {
            (IJsonRpcTransport own, OwnedFd end) = Sockets.CreatePair(_clients, maxAttachments);
            var connection = new JsonRpcConnection(own);
            lock (_connections) _connections.Add(connection);
            connection.Start();
            Harness.Manager.Loop.Post(_ => _broker.Open(client, contract, version, end, pc), null);
            return connection;
        }

        internal T Open<T>(BrokerClient client) where T : class => Connect(client, JsonRpcContract<T>.Info.Name, JsonRpcContract<T>.Info.Version).GetClient<T>();

        /// <summary>Opens a contract, and waits for the reason of the end.</summary>
        internal Task<JsonRpcException> GetEndAsync(BrokerClient client, string contract, int version) =>
            Assert.ThrowsExactlyAsync<JsonRpcException>(() => Connect(client, contract, version).Completion.WaitAsync(ManagerHarness.Timeout));

        internal async Task<T> RunAsync<T>(Func<ConnectionBroker, T> action)
        {
            T result = default!;
            await Harness.RunAsync(_ => { result = action(_broker); });
            return result;
        }

        /// <summary>Waits for something that other threads do. The condition runs on the loop of the manager.</summary>
        internal async Task UntilAsync(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string text = "")
        {
            for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; !await RunAsync(_ => condition());)
            {
                Assert.IsLessThan(end, Environment.TickCount64, text);
                await Task.Delay(1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await RunAsync(static broker =>
            {
                broker.Dispose();
                return 0;
            });
            foreach (JsonRpcConnection connection in _connections.ToArray()) await connection.CloseAsync();
            await Harness.DisposeAsync();
            _clients.Stop();
            await _clients.Ended;
            Directory.Delete(_folder, recursive: true);
        }

        private Task Accept(string contract, int version, ServiceCaller caller, OwnedFd end)
        {
            Caller = caller;
            var connection = new JsonRpcConnection(Sockets.Accept(_clients, end), new JsonRpcOptions { State = caller, Authorize = authorization => caller.HasPermission(authorization.Permission) });
            lock (_connections) _connections.Add(connection);
            Serve(connection, contract, version);
            connection.Start();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<LogBoot> ListBootsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls++;
            await BeforeAnswer;
            yield return new LogBoot(0, DateTimeOffset.UnixEpoch, null, "7.1.3");
        }

        public IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Counts the descriptors that System gets for the other copy, and offers nothing else.</summary>
    private sealed class DescriptorPackages : IPackages
    {
        public Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PackageSetCheck> CheckAsync(PackageSet set, string? package, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<DeploymentState> ApplyAsync(PackageSet set, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteStateAsync(string package, int user, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SystemVersions> GetCopiesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public async IAsyncEnumerable<CopyProgress> WriteOtherCopyAsync(string imageJson, string? signature, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            int count = new[] { os, kernel, initramfs }.Count(static descriptor => !descriptor.IsClosed);
            os.Dispose();
            kernel.Dispose();
            initramfs.Dispose();
            await Task.Yield();
            yield return new CopyProgress($"{count} descriptors", 100);
        }

        public IAsyncEnumerable<CopyProgress> InstallToDiskAsync(string disk, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task TryOtherCopyAsync(bool waitForPc, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ConfirmAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
