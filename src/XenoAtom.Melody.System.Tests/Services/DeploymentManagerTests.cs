// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Another version of a service: each step, and each reason to go back.</summary>
[TestClass]
public sealed class DeploymentManagerTests
{
    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task ChangedService_Runs()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.AddMessage(Clock, "of the old one");
        await machine.Harness.AdvanceAsync(1);
        int number = await machine.Developer.StartAsync(machine.CreateRequest(Clock));
        Assert.AreEqual(1, number);
        await machine.UntilAsync(number, "watching");
        machine.AddMessage(Clock, "of the new one");
        machine.AddMessage(LogId, "of another one");
        await machine.Harness.AdvanceAsync(2.9);
        Assert.AreEqual(DeploymentResult.Running, (await machine.GetStateAsync(number)).Result);
        await machine.Harness.AdvanceAsync(0.1);

        DeploymentState state = await machine.GetResultAsync(number);
        Assert.AreEqual((DeploymentResult.Done, null, null, null), (state.Result, state.Error, state.MissingGrant, state.CrashReport));
        Assert.AreEqual((DeploymentKind.Service, Clock), (state.Kind, state.Target));
        CollectionAssert.AreEqual(new[] { "of the new one" }, state.Messages.Select(static message => message.Text).ToArray());
        ServiceStatus status = await machine.Harness.GetStatusAsync(Clock);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), (status.State, status.Version));
        CollectionAssert.AreEqual(new[] { $"{Clock}/1" }, machine.GetServiceFolders());
        Assert.AreEqual($"{_folders.Services}/{Clock}/1", machine.Harness.Launcher.Last(Clock).Path);
        Assert.AreEqual("text", File.ReadAllText($"{_folders.Services}/{Clock}/1/de/Test.resources.dll"));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Network), "The others go on.");

        // The next version comes into its own folder, and the one before is deleted.
        Assert.AreEqual(2, await machine.DeployAsync(Clock));
        CollectionAssert.AreEqual(new[] { $"{Clock}/2" }, machine.GetServiceFolders());
        DeploymentState[] list = await machine.Developer.ListAsync();
        CollectionAssert.AreEqual(new[] { 2, 1 }, list.Select(static state => state.Id).ToArray());
        Assert.IsTrue(list.All(static state => state.Messages.Length == 0));
    }

    /// <summary>The settings of a service stay the ones of its installed version, and a name alone gives none.</summary>
    [TestMethod]
    public async Task SettingsOwner_IsWhoVouchesForTheInstalledVersion()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.AreEqual(new SettingsOwner(ServiceRule.ImageSigner, IsTemporary: false), await FindAsync(Clock));
        await machine.DeployAsync(Clock);
        Assert.AreEqual(new SettingsOwner(ServiceRule.ImageSigner, IsTemporary: true), await FindAsync(Clock));
        await machine.DeployAsync("sample.new");
        Assert.AreEqual(new SettingsOwner(null, IsTemporary: true), await FindAsync("sample.new"));
        Assert.AreEqual(new SettingsOwner(null, IsTemporary: false), await FindAsync("sample.nobody"));

        Task<SettingsOwner> FindAsync(string service) => machine.Harness.RunAsync(_ => machine.Deployments.FindSettingsOwner(service));
    }

    [TestMethod]
    public async Task Steps_ComeInTheirOrder()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var stopped = new TaskCompletionSource();
        machine.Harness.Launcher.Last(Clock).OnStop = (_, _) => stopped.Task;
        machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        int number = await machine.DeployAsync(Clock, "stopping");
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 0));
        await machine.UntilAsync(number, "starting");
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(10);
        await machine.AssertUndoneAsync(number, "It was not ready after 10 seconds.");
        Assert.AreEqual("undoing", (await machine.GetStateAsync(number)).Step);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Clock));
        Assert.IsEmpty(machine.GetServiceFolders());
    }

    [TestMethod]
    public async Task State_TellsWhenTheNewVersionWasReady()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var isReady = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => isReady.Task;
        int number = await machine.DeployAsync(Clock, "starting");
        await machine.Harness.AdvanceAsync(2);
        Assert.IsNull((await machine.GetStateAsync(number)).ReadyAfter);
        isReady.SetResult();
        Assert.AreEqual(TimeSpan.FromSeconds(2), (await machine.UntilAsync(number, "watching")).ReadyAfter);
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(TimeSpan.FromSeconds(2), (await machine.GetResultAsync(number)).ReadyAfter);
    }

    [TestMethod]
    public async Task ServiceThatStartsOnDemand_StartsToo_ButOnlyTheNewOne()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await machine.DeployAsync(LogId);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, LogId));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(LogId));

        await machine.Harness.RunAsync(static manager => manager.StopAsync(LogId));
        machine.Harness.Launcher.Prepare = static process => Break(process, "broken");
        await machine.AssertUndoneAsync(await machine.Developer.StartAsync(machine.CreateRequest(LogId)), "broken");
        Assert.AreEqual(ServiceState.Stopped, await machine.Harness.GetStateAsync(LogId), "It did not run before.");
        CollectionAssert.AreEqual(new[] { $"{LogId}/1" }, machine.GetServiceFolders(), "The version from before was a deployed one.");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "In the order of a machine")]
    [DataRow(false, DisplayName = "The end of the connection is not seen")]
    public async Task AppThatEndsByItself_Works(bool isSeen)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Viewer, "watching");
        if (isSeen) await machine.Harness.ProcessAsync(Viewer, static process => process.Disconnect(null));
        await machine.Harness.ProcessAsync(Viewer, static process => process.EndWithoutDisconnect(exitCode: 0));
        DeploymentState state = await machine.GetResultAsync(number); // Without the rest of the 3 seconds.
        Assert.AreEqual((DeploymentResult.Done, null), (state.Result, state.Error));
        Assert.AreEqual((ServiceState.Stopped, "2.0.0"), await GetVersionAsync(machine, Viewer));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Viewer));

        // The installed one comes back, and does not open its window.
        await machine.GetResultAsync(await machine.Developer.RemoveAsync(Viewer));
        Assert.AreEqual((ServiceState.Stopped, "1.0.0"), await GetVersionAsync(machine, Viewer));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Viewer));
    }

    [TestMethod]
    public async Task AppThatCrashes_IsUndone()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Viewer, "watching");
        await machine.Harness.ProcessAsync(Viewer, static process => process.End(signal: 11));
        await machine.AssertUndoneAsync(number, "It was ready, and then failed: The process was ended by the signal 11 (SIGSEGV).");
        Assert.AreEqual((ServiceState.Stopped, "1.0.0"), await GetVersionAsync(machine, Viewer));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Viewer));
    }

    [TestMethod]
    public async Task UnknownService_GetsItsGrant_AndCanBeRemoved()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Hello, change: static manifest => manifest with { Use = new ServiceRequests { Network = new NetworkRequest() }, Limits = new ResourceLimits { MemoryMiB = 64 } });
        Assert.AreEqual($"[assembly: Grant(\"{Hello}\", Uid = 994, Network = true, MemoryMiB = 64)]", (await machine.GetStateAsync(number)).MissingGrant);
        Assert.AreEqual(994, machine.Harness.Manager.Policy.Find(Hello)!.Uid);

        int removal = await machine.Developer.RemoveAsync(Hello);
        Assert.AreEqual((DeploymentResult.Done, null), ((await machine.GetResultAsync(removal)).Result, (await machine.GetStateAsync(removal)).MissingGrant));
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Hello));
        Assert.IsNull(machine.Harness.Manager.Policy.Find(Hello));
        Assert.IsEmpty(machine.GetServiceFolders());
        StringAssert.Contains(await GetFailureAsync(machine.Developer.RemoveAsync(Hello), JsonRpcErrorCodes.NotFound), "nothing to remove");
        await GetFailureAsync(machine.Developer.RemoveAsync(Clock), JsonRpcErrorCodes.NotFound);
        await GetFailureAsync(machine.Developer.RemoveAsync("../\0"), JsonRpcErrorCodes.NotFound);
    }

    [TestMethod]
    [DataRow("hash", "has the SHA-256")]
    [DataRow("longer", "has more than the")]
    [DataRow("shorter", "has fewer than the")]
    [DataRow("missing", "The file 'Test.dll' cannot be opened. Send it to the machine again.")]
    [DataRow("json", "service.json cannot be read")]
    [DataRow("id", "The service.json is the one of sample.hello, and the request is for sample.clock.")]
    [DataRow("entry", "names the program Other.dll, which is not among the files")]
    [DataRow("grant", "PLAN004: sample.clock asks for the kernel right SetTime")]
    [DataRow("risk", "PLAN008: A change of the settings sample.clock has the risk LosesScreen in the installed version, and None in sample.clock 2.0.0.")]
    [DataRow("client", "PLAN001: sample.clock uses sample.log 1.0, and no service offers it.")]
    [DataRow("password", "PLAN004: sample.clock asks for the passwords in its settings and the image does not grant it. If it should, its grant needs Secrets = true.")]
    [DataRow("newPassword", "PLAN004: sample.hello asks for the passwords in its settings and the image does not grant it. If it should, its grant needs Secrets = true.")]
    public async Task RefusedDeployment_ChangesNothing(string mistake, string expected)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await machine.Harness.ConnectAsync(LogId);
        BootPlan before = machine.Harness.Manager.Plan;
        DeploymentRequest request = mistake switch
        {
            "id" => machine.CreateRequest(Hello) with { Id = Clock },
            "entry" => machine.CreateRequest(Clock, static manifest => manifest with { Entry = "Other.dll" }),
            "grant" => machine.CreateRequest(Clock, static manifest => manifest with { Use = manifest.Use with { Kernel = [KernelRight.SetTime] } }),
            "risk" => machine.CreateRequest(Clock, static manifest => manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, TestSettings.Zone)) } }),
            "password" => machine.CreateRequest(Clock, static manifest => manifest with { Settings = new() { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, $"{TestSettings.Zone}, {TestSettings.Password}", SettingRisk.LosesScreen)) } }),
            "newPassword" => machine.CreateRequest(Hello, static manifest => manifest with { Settings = new() { [Hello] = TestSettings.Json(TestSettings.Schema(Hello, $"{TestSettings.Zone}, {TestSettings.Password}")) } }),
            "client" => machine.CreateRequest(LogId, static manifest => manifest with { Provides = [] }),
            _ => machine.CreateRequest(Clock),
        };
        if (mistake == "json") request = request with { Files = [_folders.Store("service.json", "{"), .. request.Files[1..]] };
        DeployedFile code = request.Files[1];
        switch (mistake)
        {
            case "hash": _folders.Stored[code.Sha256][0]++; break;
            case "longer": _folders.Stored[code.Sha256] = [.. _folders.Stored[code.Sha256], 1]; break;
            case "shorter": _folders.Stored[code.Sha256] = _folders.Stored[code.Sha256][1..]; break;
            case "missing": _folders.Stored.Remove(code.Sha256); break;
        }

        DeploymentState state = await machine.AssertUndoneAsync(await machine.Developer.StartAsync(request), expected);
        Assert.AreEqual("checking", state.Step);
        Assert.AreSame(before, machine.Harness.Manager.Plan);
        CollectionAssert.DoesNotContain(machine.Harness.Launcher.Journal, $"stop {request.Id}");
        Assert.IsEmpty(machine.GetServiceFolders());
    }

    [TestMethod]
    public async Task WrongRequest_HasNoNumber()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        StringAssert.Contains(await GetFailureAsync(machine.Developer.StartAsync(machine.CreateRequest(Clock) with { Files = [] }), JsonRpcErrorCodes.InvalidParams), "no files");
        Assert.IsEmpty(await machine.Developer.ListAsync());
    }

    [TestMethod]
    public async Task Copy_DoesNotHoldUpTheLoop()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        using var goOn = new ManualResetEventSlim();
        machine.OnOpen = content => new SlowStream(content, goOn);
        int number = await machine.Developer.StartAsync(machine.CreateRequest(Clock));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock), "The loop answers while the copy waits.");
        Assert.AreEqual("checking", (await machine.GetStateAsync(number)).Step);
        goOn.Set();
        await machine.UntilAsync(number, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
    }

    [TestMethod]
    public async Task ServiceThatWaits_IsUndone_WithWhatItWaitsFor()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.Developer.StartAsync(machine.CreateRequest(Clock, static manifest => manifest with { WaitFor = ["melody.reachable"] }));
        await machine.UntilAsync(number, "starting");
        await machine.Harness.AdvanceAsync(10);
        await machine.AssertUndoneAsync(number, "It was not ready after 10 seconds, because it waits for melody.reachable.");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Clock));
    }

    [TestMethod]
    public async Task ServiceThatDoesNotStart_IsUndone_WithItsMessages()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.OnCrashReport = static component => Task.FromResult<string?>($"report of {component}");
        machine.Harness.Launcher.Prepare = process =>
        {
            if (!IsDeployed(process)) return;
            machine.AddMessage(Clock, "last words");
            Break(process, "No clock.");
        };
        DeploymentState state = await machine.AssertUndoneAsync(await machine.Developer.StartAsync(machine.CreateRequest(Clock)), "No clock.");
        Assert.AreEqual(("No clock.", $"report of {Clock}"), (state.Error, state.CrashReport));
        Assert.AreEqual("last words", state.Messages.Single().Text);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Clock));
        Assert.AreEqual(3, machine.Harness.Launcher.Count(Clock), "The new version is not started again.");
        Assert.IsEmpty(machine.GetServiceFolders());
    }

    [TestMethod]
    public async Task ServiceThatFailsSoon_IsUndone_AndLaterItIsNot()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock, "watching");
        await machine.Harness.AdvanceAsync(2.9);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.AssertUndoneAsync(number, "It was ready, and then failed: The process was ended by the signal 11");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Clock));

        number = await machine.DeployAsync(Clock);
        machine.Harness.Launcher.Prepare = static process => Break(process, "broken");
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(60);
        Assert.AreEqual((ServiceState.Failed, "2.0.0"), await GetVersionAsync(machine, Clock), "The developer wants to see it.");
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetStateAsync(number)).Result);

        // The next version starts although this one has failed.
        machine.Harness.Launcher.Prepare = null;
        await machine.DeployAsync(Clock);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Clock));
    }

    [TestMethod]
    public async Task OldVersionThatDoesNotStartEither_IsInTheError()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Harness.Launcher.Prepare = static process => Break(process, IsDeployed(process) ? "new" : "old");
        DeploymentState state = await machine.AssertUndoneAsync(await machine.Developer.StartAsync(machine.CreateRequest(Clock)), "new");
        Assert.AreEqual("new\nThe version from before does not start either: old", state.Error);
        machine.Harness.Launcher.Prepare = null;
    }

    [TestMethod]
    public async Task ProcessThatDoesNotDie_KeepsItsPlace()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Harness.Launcher.Prepare = static process =>
        {
            process.OnStart = FakeProcess.Never;
            process.OnStop = static (_, _) => FakeProcess.Never();
            process.IsKillIgnored = process.IsAbortIgnored = true;
        };
        int number = await machine.DeployAsync(Clock, "starting");
        await machine.Harness.AdvanceAsync(60);
        await machine.AssertUndoneAsync(number, "The version from before is not back, because the new one does not end: Hangs in the kernel");
        CollectionAssert.AreEqual(new[] { $"{Clock}/1" }, machine.GetServiceFolders(), "The process still has its files.");

        int second = await machine.Developer.StartAsync(machine.CreateRequest(Clock));
        await machine.AssertUndoneAsync(second, "The version that runs now does not end, so no other one can start: Hangs in the kernel");
        CollectionAssert.AreEqual(new[] { $"{Clock}/1" }, machine.GetServiceFolders());
    }

    [TestMethod]
    public async Task Client_WaitsForTheNewVersion()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Harness.Launcher.Last(Clock).OnStop = static (_, _) => FakeProcess.Never();
        int number = await machine.DeployAsync(Clock, "stopping");
        Assert.IsNull(await machine.Harness.ConnectAsync(Clock));
        Assert.AreEqual(1, machine.Harness.GetWaiting(Clock));
        await machine.Harness.AdvanceAsync(5);
        await machine.UntilAsync(number, "watching");
        Assert.AreEqual((0, 2), (machine.Harness.GetWaiting(Clock), machine.Harness.Launcher.Count(Clock)));
    }

    [TestMethod]
    [DataRow(Network)]
    [DataRow(Devlink)]
    public async Task Door_NeedsTheConfirmation(string service)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(service, "watching");
        await machine.Harness.AdvanceAsync(29.9);
        Assert.AreEqual("waiting for the PC", (await machine.GetStateAsync(number)).Step);
        await machine.Harness.AdvanceAsync(0.1);
        await machine.AssertUndoneAsync(number, "The PC has not confirmed within 30 seconds");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, service));
        StringAssert.Contains(await GetFailureAsync(machine.Developer.ConfirmAsync(number), DeployErrorCodes.Undone), "undone already");
    }

    [TestMethod]
    public async Task Confirmation_CountsAsSoonAsTheNewVersionIsReady()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        int number = await machine.DeployAsync(Devlink, "starting");
        StringAssert.Contains(await GetFailureAsync(machine.Developer.ConfirmAsync(number), JsonRpcErrorCodes.WrongState), "is not ready yet");
        await GetFailureAsync(machine.Developer.ConfirmAsync(99), JsonRpcErrorCodes.NotFound);
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(10);
        await machine.AssertUndoneAsync(number, "not ready after 10 seconds");

        // Early: it still has to work for 3 seconds.
        number = await machine.DeployAsync(Devlink, "watching");
        await machine.Developer.ConfirmAsync(number);
        await machine.Developer.ConfirmAsync(number);
        Assert.AreEqual("watching", (await machine.GetStateAsync(number)).Step);
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
        await machine.Developer.ConfirmAsync(number);

        // Later, until the last moment.
        number = await machine.DeployAsync(Devlink, "watching");
        await machine.Harness.AdvanceAsync(29.9);
        await machine.Developer.ConfirmAsync(number);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
        await machine.Harness.AdvanceAsync(60);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Devlink));
    }

    [TestMethod]
    public Task DoorThatFailsForGood_IsUndoneBeforeTheTimeIsOver() => Parallel.ForAsync(0, 400, async (_, _) =>
    {
        // Many times, because the deployment must not go on before all have heard of the failure, and only the thread pool could let it.
        using var folders = new DeploymentFolders();
        await using DeploymentMachine machine = await StartAsync(folders);
        int number = await machine.DeployAsync(Network, "watching");
        await machine.Harness.AdvanceAsync(4);
        await machine.UntilAsync(number, "waiting for the PC");
        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "no cable");
        bool hasFailed = false;
        machine.Harness.Manager.Changed += () => hasFailed |= machine.Harness.Manager.GetTargetStatus().FailedService is not null;
        await machine.Harness.ProcessAsync(Network, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual("It was ready, and then failed: no cable", (await machine.AssertUndoneAsync(number, string.Empty)).Error);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Network));
        Assert.IsFalse(hasFailed, "System would have ended because of it.");
    });

    [TestMethod]
    [DataRow(Network)]
    [DataRow(Devlink)]
    public async Task DoorThatFailsLater_OpensAgain(string service)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(service, "watching");
        await machine.Developer.ConfirmAsync(number);
        await machine.Harness.AdvanceAsync(100);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);

        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "no port");
        bool hasFailed = false;
        machine.Harness.Manager.Changed += () => hasFailed |= machine.Harness.Manager.GetTargetStatus().FailedService is not null;
        await machine.Harness.ProcessAsync(service, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(10);
        DeploymentState state = await machine.AssertUndoneAsync(number, "The installed version runs again, so that the machine can be reached.");
        StringAssert.Contains(state.Error, "It worked at first, and has failed later: no port");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, service));
        Assert.IsEmpty(machine.GetServiceFolders());
        Assert.IsFalse(hasFailed, "System would have ended because of it.");
        machine.Harness.Launcher.Prepare = null;
        await machine.DeployAsync(Clock);
    }

    [TestMethod]
    [DataRow(Devlink)]
    [DataRow(Network)]
    public async Task DoorThatFailsDuringAnotherDeployment_OpensAfterIt(string service)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int door = await machine.DeployAsync(service, "watching");
        await machine.Developer.ConfirmAsync(door);
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(door);
        bool hasFailed = false;
        await machine.Harness.RunAsync(manager => manager.Changed += () => hasFailed |= manager.GetTargetStatus().FailedService is not null);
        machine.Harness.Launcher.Prepare = static process =>
        {
            if (process.Id == Clock) process.OnStart = FakeProcess.Never;
            else BreakDeployed(process, "no port");
        };
        int other = await machine.DeployAsync(Clock, "starting");
        await machine.Harness.ProcessAsync(service, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual((ServiceState.Stopped, "2.0.0"), await GetVersionAsync(machine, service));
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(5);
        await machine.AssertUndoneAsync(other, "It was not ready");
        await machine.AssertUndoneAsync(door, "no port");
        await machine.AssertUndoneAsync(door, "The installed version runs again");
        Assert.IsFalse(hasFailed, "System would have ended before the installed version is back.");
    }

    [TestMethod]
    [DataRow(Devlink)]
    [DataRow(Network)]
    public async Task DoorThatFailsDuringAnotherChange_OpensAfterIt(string service)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int door = await machine.DeployAsync(service, "watching");
        await machine.Developer.ConfirmAsync(door);
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(door);
        bool hasFailed = false;
        await machine.Harness.RunAsync(manager => manager.Changed += () => hasFailed |= manager.GetTargetStatus().FailedService is not null);
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("The copy of the system is written.", 1));

        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "no port");
        await machine.Harness.ProcessAsync(service, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(60);
        Assert.AreEqual((ServiceState.Stopped, "2.0.0"), await GetVersionAsync(machine, service), "The other change must not meet another version.");
        Assert.IsTrue(await machine.Harness.RunAsync(_ => machine.Deployments.IsReplacing(service)));

        await machine.Harness.RunAsync(_ => other.Dispose());
        await machine.AssertUndoneAsync(door, "no port");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, service));
        Assert.IsFalse(hasFailed, "System would have ended before the installed version is back.");
    }

    [TestMethod]
    public async Task ADeferredRecoveryDoesNotRemoveANewerDoor()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int door = await machine.DeployAsync(Network, "watching");
        await machine.Developer.ConfirmAsync(door);
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(door);
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("Another change runs.", 1));
        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "no port");
        await machine.Harness.ProcessAsync(Network, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(5);
        Assert.IsTrue(await machine.Harness.RunAsync(_ => machine.Deployments.IsReplacing(Network)));

        machine.Harness.Launcher.Prepare = null;
        DeploymentRequest request = machine.CreateRequest(Network);
        int next = await await machine.Harness.RunAsync(_ =>
        {
            // The request is already on the loop when the gate opens.
            other.Dispose();
            return machine.Deployments.StartAsync(request);
        });
        await machine.UntilAsync(next, "watching");
        await machine.Developer.ConfirmAsync(next);
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(next);
        await machine.Harness.AdvanceAsync(5);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Network));
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(next)).Result);
    }

    [TestMethod]
    public async Task AFailedDoorReturnsEvenWhileSystemReadsItsLog()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new TaskCompletionSource<LogEntry[]>();
        machine.OnMessages = () =>
        {
            reading.TrySetResult();
            return messages.Task;
        };
        int number = await machine.DeployAsync(Network, "watching");
        await machine.Developer.ConfirmAsync(number);
        await machine.Harness.AdvanceAsync(3);
        await reading.Task.WaitAsync(ManagerHarness.Timeout);
        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "no port");
        await machine.Harness.ProcessAsync(Network, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(2);
        Assert.AreEqual(ServiceState.Stopped, await machine.Harness.GetStateAsync(Network));
        messages.SetResult([]);
        await machine.Harness.SettleAsync();
        await machine.AssertUndoneAsync(number, "The installed version runs again");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Network));
    }

    [TestMethod]
    public async Task AnUnreadableLogCannotHoldTheGate()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.OnMessages = static () => Task.FromResult<LogEntry[]>([null!]);
        int number = await machine.DeployAsync(Clock, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    [TestMethod]
    public async Task AnotherChange_ExcludesDeployments()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock);
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("The settings of sample.log change.", 1));
        Assert.AreEqual("The settings of sample.log change.", await GetFailureAsync(machine.Developer.StartAsync(machine.CreateRequest(LogId)), DeployErrorCodes.Busy));
        Assert.AreEqual("The settings of sample.log change.", await GetFailureAsync(machine.Developer.RemoveAsync(Clock), DeployErrorCodes.Busy));
        Assert.AreEqual("The settings of sample.log change.", await GetFailureAsync(machine.Developer.RestartForDiagnosticsAsync(Clock), DeployErrorCodes.Busy));

        // A removal that comes by itself waits for the end of the change.
        await machine.Developer.RemoveLaterAsync(number, 1);
        await machine.Harness.AdvanceAsync(60);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Clock));
        await machine.Harness.RunAsync(_ => other.Dispose());
        await machine.Harness.AdvanceAsync(1);
        await machine.UntilAsync(number + 1, "watching");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Clock));
    }

    [TestMethod]
    public async Task FolderThatCannotBeRead_DoesNotKeepTheDeploymentRunning()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The folder needs the permissions of Unix.");
            return;
        }
        if (Environment.IsPrivilegedProcess) Assert.Inconclusive("Needs an ordinary user: the kernel refuses nothing to root.");
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock, "watching");
        string folder = Directory.CreateDirectory($"{_folders.Services}/sample.other").FullName;
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            await machine.Harness.AdvanceAsync(3);
            Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
            Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    public async Task Removal_IsConfirmedAndUndoneInTheSameWay()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Devlink, "watching");
        await machine.Developer.ConfirmAsync(number);
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);

        int removal = await machine.Developer.RemoveAsync(Devlink);
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Devlink), "The answer passes it first.");
        await machine.Harness.AdvanceAsync(DeploymentManager.AnswerTime.TotalSeconds);
        await machine.UntilAsync(removal, "watching");
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Devlink));
        CollectionAssert.AreEqual(new[] { $"{Devlink}/1" }, machine.GetServiceFolders(), "It can still be needed.");
        await machine.Harness.AdvanceAsync(30);
        await machine.AssertUndoneAsync(removal, "The PC has not confirmed");
        Assert.AreEqual((ServiceState.Ready, "2.0.0"), await GetVersionAsync(machine, Devlink));

        removal = await machine.Developer.RemoveAsync(Devlink);
        await machine.Harness.AdvanceAsync(DeploymentManager.AnswerTime.TotalSeconds);
        await machine.UntilAsync(removal, "watching");
        await machine.Developer.ConfirmAsync(removal);
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(removal)).Result);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), await GetVersionAsync(machine, Devlink));
        Assert.IsEmpty(machine.GetServiceFolders());
    }

    [TestMethod]
    public async Task Removal_IsRefused_WhenAnotherDeployedServiceNeedsTheVersion()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await machine.DeployAsync(LogId, change: static manifest => manifest with { Provides = [manifest.Provides[0] with { Version = new(1, 1) }] });
        await machine.DeployAsync(Clock, change: static manifest => manifest with { Use = new ServiceRequests { Contracts = [new ContractRequest { Contract = LogId, Version = new(1, 1) }] } });
        await machine.AssertUndoneAsync(await machine.Developer.RemoveAsync(LogId), "PLAN005: sample.clock needs sample.log 1.1, and sample.log offers 1.0.");
        Assert.AreEqual("2.0.0", (await GetVersionAsync(machine, LogId)).Version);
    }

    [TestMethod]
    public async Task SecondDeployment_IsRefused()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock, "watching");
        string expected = $"Deployment {number} of {Clock} by the test runs. Wait until it has ended, which takes a minute at most, and try again.";
        Assert.AreEqual(expected, await GetFailureAsync(machine.Developer.StartAsync(machine.CreateRequest(LogId)), DeployErrorCodes.Busy));
        Assert.AreEqual(expected, await GetFailureAsync(machine.Developer.RemoveAsync(Clock), DeployErrorCodes.Busy));
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);
        Assert.AreEqual(number + 1, await machine.DeployAsync(LogId));
    }

    [TestMethod]
    public async Task LostConnection_LeavesTheDeploymentAlone()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        JsonRpcConnection first = machine.Connect();
        int number = await machine.DeployAsync(Devlink, "watching");
        await using IAsyncEnumerator<DeploymentState> states = machine.Developer.WatchAsync(number).GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        await first.CloseAsync();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await states.MoveNextAsync());
        await machine.Harness.AdvanceAsync(5);

        machine.Connect();
        await machine.UntilAsync(number, "waiting for the PC");
        await machine.Developer.ConfirmAsync(number);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);

        // Also after the end.
        machine.Connect();
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.GetStateAsync(7));
    }

    [TestMethod]
    public async Task Messages_AreTheLatest16KiB()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock, "watching");
        for (int i = 0; i < 1000; i++) machine.AddMessage(Clock, $"message {i} \u001b");
        await machine.Harness.AdvanceAsync(3);
        LogEntry[] messages = (await machine.GetResultAsync(number)).Messages;
        Assert.AreEqual("message 999 \u001b", messages[^1].Text);
        Assert.IsTrue(messages.Length is > 50 and < 120, $"{messages.Length}");
        CollectionAssert.AreEqual(messages.OrderBy(static message => message.Id).ToArray(), messages);
    }

    [TestMethod]
    public async Task LogThatDoesNotAnswer_OnlyCostsTheReport()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        machine.OnCrashReport = _ =>
        {
            asked.SetResult();
            return new TaskCompletionSource<string?>().Task;
        };
        machine.Harness.Launcher.Prepare = static process => BreakDeployed(process, "broken");
        int number = await machine.DeployAsync(Clock, "undoing");
        await asked.Task.WaitAsync(DeploymentMachine.Timeout);
        await machine.Harness.AdvanceAsync(3);
        Assert.IsNull((await machine.AssertUndoneAsync(number, "broken")).CrashReport);
    }

    [TestMethod]
    public async Task List_HasTheLatest20()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        DeploymentRequest request = machine.CreateRequest(Clock, static manifest => manifest with { Entry = "Other.dll" });
        for (int i = 1; i <= 22; i++)
        {
            Assert.AreEqual(i, await machine.Developer.StartAsync(request));
            await machine.AssertUndoneAsync(i, "Other.dll");
        }
        CollectionAssert.AreEqual(Enumerable.Range(3, 20).Reverse().ToArray(), (await machine.Developer.ListAsync()).Select(static state => state.Id).ToArray());
    }

    private static async Task<(ServiceState State, string Version)> GetVersionAsync(DeploymentMachine machine, string service)
    {
        ServiceStatus status = await machine.Harness.GetStatusAsync(service);
        return (status.State, status.Version);
    }

    private static Task<string> GetFailureAsync(Task task, int code) => ManagerHarness.GetFailureAsync(task, code);

    /// <summary>A file on a slow disk.</summary>
    private sealed class SlowStream(byte[] content, ManualResetEventSlim goOn) : MemoryStream(content)
    {
        public override int Read(Span<byte> buffer)
        {
            goOn.Wait(DeploymentMachine.Timeout);
            return base.Read(buffer);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            goOn.Wait(DeploymentMachine.Timeout);
            return base.Read(buffer, offset, count);
        }
    }
}
