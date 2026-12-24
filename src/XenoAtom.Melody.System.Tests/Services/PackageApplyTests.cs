// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Another set of installed packages: only what differs changes, and with the rule of a deployed service.</summary>
[TestClass]
public sealed class PackageApplyTests
{
    private const string Zone = "sample.zone";

    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task Set_AddsAndRemovesPackages_AndTheOthersGoOn()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, Package(Zone)));
        await UntilAsync(machine, applied, "watching");
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Zone));
        Assert.AreEqual(new SettingsOwner(PackageSource.Pc, IsTemporary: false), await machine.Harness.RunAsync(_ => machine.Deployments.FindSettingsOwner(Zone)));
        await machine.Harness.AdvanceAsync(2.9);
        Assert.AreEqual(DeploymentResult.Running, applied.Value.Result);
        await machine.Harness.AdvanceAsync(0.1);
        DeploymentState state = await GetResultAsync(machine, applied);
        Assert.AreEqual((2, DeploymentResult.Done, null, Zone), (state.Id, state.Result, state.Error, state.Target));
        Assert.AreEqual(2, machine.Deployments.Packages.Set.Number);
        Assert.AreEqual("/state/packages/sample.zone/1.0.0/app", machine.Harness.Launcher.Last(Zone).Path);
        Assert.IsNull(machine.Harness.Launcher.Last(Zone).Settings, "A package starts as a service of the image: without Hot Reload and diagnostics, also while its set is tried.");
        Assert.AreEqual((1, 1, 1), (machine.Harness.Launcher.Count(Clock), machine.Harness.Launcher.Count(Network), machine.Harness.Launcher.Count(Zone)), "The others go on.");

        // A caller that has lost the connection asks again, and learns that it is done.
        Assert.AreSame(applied, await ApplyAsync(machine, Plan(machine, 2, Package(Zone))));
        Assert.AreEqual(DeploymentResult.Done, (await ApplyAsync(machine, machine.Deployments.Packages)).Value.Result, "The set that runs is done.");

        applied = await ApplyAsync(machine, Plan(machine, 3));
        Assert.AreEqual((DeploymentResult.Done, Zone), ((await GetResultAsync(machine, applied)).Result, applied.Value.Target), "Nothing starts, so nothing is watched.");
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Zone));
        Assert.AreEqual((1, 1), (machine.Harness.Launcher.Count(Clock), machine.Harness.Launcher.Count(Zone)));
    }

    [TestMethod]
    public async Task Package_IsNoVersionFromThePc()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);

        // The PC has deployed sample.zone and taken it back, so its last deployment has a number.
        await machine.DeployAsync(Zone);
        int removed = await machine.Developer.RemoveAsync(Zone);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(removed)).Result);

        // A tool waits for Hot Reload in each later process of the service.
        using var cancellation = new CancellationTokenSource();
        Task<OwnedFd> hotReload = await OpenTunnelAsync(TunnelKind.HotReload);
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, Package(Zone)));
        await UntilAsync(machine, applied, "watching");
        await AssertInstalledAsync("while its set is tried");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await GetResultAsync(machine, applied)).Result);
        await AssertInstalledAsync("after its set");

        // Nothing takes it away later.
        await machine.Harness.AdvanceAsync(10);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Zone));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Zone), "The one from the PC, and the package.");
        Assert.IsFalse(hotReload.IsCompleted, "No Hot Reload reaches a package.");
        await machine.Harness.RunAsync(_ => cancellation.Cancel());

        async Task AssertInstalledAsync(string when)
        {
            JsonRpcException later = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RemoveLaterAsync(removed, 5));
            Assert.AreEqual((JsonRpcErrorCodes.NotFound, $"No version of {Zone} is deployed, so there is nothing to remove."), (later.Code, later.Message), when);
            JsonRpcException diagnostics = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await await OpenTunnelAsync(TunnelKind.Diagnostics));
            Assert.AreEqual(DeployErrorCodes.NoDiagnostics, diagnostics.Code, when);
            await machine.Harness.SettleAsync();
            Assert.IsFalse(hotReload.IsCompleted, when);
        }

        Task<Task<OwnedFd>> OpenTunnelAsync(TunnelKind kind) => machine.Harness.RunAsync(_ => machine.Deployments.OpenTunnelAsync(new TunnelRequest(kind, Zone), cancellation.Token));
    }

    [TestMethod]
    public async Task StoredSet_WaitsForAnUncommittedSet_BeforeItCanBeRestored()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagePlan stored = machine.Deployments.Packages;
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, Package(Zone)));
        await UntilAsync(machine, applied, "watching");

        // melody.update can restart before it names the new set. It restores the stored one before deleting unreferenced package folders.
        JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(machine, stored));
        Assert.AreEqual(PackagesErrorCodes.Busy, busy.Code);
        Assert.AreSame(applied, await ApplyAsync(machine, Plan(machine, 2, Package(Zone))), "A retry of the running change still follows it.");

        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await GetResultAsync(machine, applied)).Result);
        Watched<DeploymentState> restored = await ApplyAsync(machine, stored);
        Assert.AreEqual(DeploymentResult.Done, (await GetResultAsync(machine, restored)).Result);
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Zone));
        Assert.AreEqual(stored.Set.Number, machine.Deployments.Packages.Set.Number);
    }

    [TestMethod]
    public async Task PackageThatDoesNotStart_BringsTheSetBefore()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await ApplyAndWaitAsync(machine, Plan(machine, 2, Package(Zone)));
        machine.OnCrashReport = static component => Task.FromResult<string?>($"report of {component}");
        machine.Harness.Launcher.Prepare = process =>
        {
            if (!process.Path.Contains("/2.0.0/", StringComparison.Ordinal)) return;
            machine.AddMessage(Zone, "last words");
            Break(process, "No zone.");
        };
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 3, Package(Zone, "2.0.0"), Package("sample.other")));
        DeploymentState state = await GetResultAsync(machine, applied);
        Assert.AreEqual((DeploymentResult.Undone, "sample.zone: No zone.", $"report of {Zone}", "last words"), (state.Result, state.Error, state.CrashReport, state.Messages.Single().Text));
        Assert.AreEqual(2, machine.Deployments.Packages.Set.Number);
        ServiceStatus zone = await machine.Harness.GetStatusAsync(Zone);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), (zone.State, zone.Version), "The version from before runs again.");
        Assert.IsNull(machine.Harness.Manager.Plan.Find("sample.other"), "The whole set is undone.");

        // Later, the same set is undone at once. Another one is applied.
        Assert.AreSame(applied, await ApplyAsync(machine, Plan(machine, 3, Package(Zone, "2.0.0"), Package("sample.other"))));
        machine.Harness.Launcher.Prepare = null;
        await ApplyAndWaitAsync(machine, Plan(machine, 4, Package(Zone, "2.0.0")));
        Assert.AreEqual("2.0.0", (await machine.Harness.GetStatusAsync(Zone)).Version);
    }

    [TestMethod]
    public async Task AReplacement_KeepsTheImageAsSettingsOwner()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await ApplyAndWaitAsync(machine, Plan(machine, 2, Package(Clock, "2.0.0", uses: [LogId], accepted: [$"replace:{Clock}"])));
        Assert.AreEqual(PackageSource.Pc, machine.Harness.Manager.Policy.Find(Clock)!.Signer);
        Assert.AreEqual(new SettingsOwner(ServiceRule.ImageSigner, IsTemporary: false), await machine.Harness.RunAsync(_ => machine.Deployments.FindSettingsOwner(Clock)));
    }

    [TestMethod]
    public async Task ReplacementThatFailsSoon_BringsTheServiceOfTheImageBack()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, Package(Clock, "2.0.0", uses: [LogId], accepted: [$"replace:{Clock}"])));
        await UntilAsync(machine, applied, "watching");
        Assert.AreEqual((990, PackageSource.Pc), (machine.Harness.Manager.Policy.Find(Clock)!.Uid, machine.Harness.Manager.Policy.Find(Clock)!.Signer), "It keeps the user of the image.");
        await machine.Harness.AdvanceAsync(2);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        DeploymentState state = await GetResultAsync(machine, applied);
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.AreEqual("sample.clock: It was ready, and then failed: The process was ended by the signal 11 (SIGSEGV).", state.Error);
        ServiceStatus clock = await machine.Harness.GetStatusAsync(Clock);
        Assert.AreEqual((ServiceState.Ready, "1.0.0"), (clock.State, clock.Version));
        Assert.AreSame(machine.Image.Plan.Find(Clock), machine.Harness.Manager.Plan.Find(Clock));
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).Settings, "The service of the image is not one from the PC.");
    }

    [TestMethod]
    public async Task AppOfASet_StartsWhenSomebodyWantsIt()
    {
        const string Notes = "sample.notes";
        await using DeploymentMachine machine = await StartAsync(_folders);
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, App(Notes)));
        Assert.AreEqual((DeploymentResult.Done, null), ((await GetResultAsync(machine, applied)).Result, applied.Value.Error), "Nothing starts, so nothing is watched.");
        Assert.AreEqual((ServiceState.Stopped, 0), (await machine.Harness.GetStateAsync(Notes), machine.Harness.Launcher.Count(Notes)));
        Assert.IsFalse(await machine.Harness.RunAsync(static manager => manager.IsInTarget(Notes)));

        // Somebody opens it. After a crash, it waits until somebody opens it again.
        Task started = await machine.Harness.RunAsync(static manager => manager.StartAsync(Notes, "somebody"));
        await started.WaitAsync(DeploymentMachine.Timeout);
        await machine.Harness.ProcessAsync(Notes, static process => process.End(signal: 11));
        Assert.AreEqual((ServiceState.Stopped, 1), (await machine.Harness.GetStateAsync(Notes), machine.Harness.Launcher.Count(Notes)));
    }

    [TestMethod]
    public async Task AppOfTheTarget_ThatEndsByItself_IsNoFailure()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Watched<DeploymentState> applied = await ApplyAsync(machine, Plan(machine, 2, App(Panel, "2.0.0", accepted: [$"replace:{Panel}"])));
        await UntilAsync(machine, applied, "watching");
        await machine.Harness.ProcessAsync(Panel, static process => process.Disconnect(null));
        await machine.Harness.ProcessAsync(Panel, static process => process.EndWithoutDisconnect(exitCode: 0));
        await machine.Harness.AdvanceAsync(3);
        DeploymentState state = await GetResultAsync(machine, applied);
        Assert.AreEqual((DeploymentResult.Done, null), (state.Result, state.Error));
        ServiceStatus panel = await machine.Harness.GetStatusAsync(Panel);
        Assert.AreEqual((ServiceState.Stopped, "2.0.0", 2), (panel.State, panel.Version, machine.Harness.Launcher.Count(Panel)), "It has ended, and nothing starts it again.");

        // A crash is a failure, and the version from before comes back.
        applied = await ApplyAsync(machine, Plan(machine, 3, App(Panel, "3.0.0", accepted: [$"replace:{Panel}"])));
        await UntilAsync(machine, applied, "watching");
        await machine.Harness.ProcessAsync(Panel, static process => process.End(signal: 11));
        state = await GetResultAsync(machine, applied);
        Assert.AreEqual((DeploymentResult.Undone, "sample.panel: It was ready, and then failed: The process was ended by the signal 11 (SIGSEGV)."), (state.Result, state.Error));
        Assert.AreEqual("2.0.0", (await machine.Harness.GetStatusAsync(Panel)).Version);
    }

    [TestMethod]
    public async Task Set_WaitsForADeployment_AndKeepsTheDeployedServices()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock, "watching");
        JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(machine, Plan(machine, 2, Package(Zone))));
        Assert.AreEqual(PackagesErrorCodes.Busy, busy.Code);
        StringAssert.StartsWith(busy.Message, "Deployment 1 of sample.clock by the test runs.");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);

        await ApplyAndWaitAsync(machine, Plan(machine, 2, Package(Zone)));
        Assert.AreEqual("2.0.0", (await machine.Harness.GetStatusAsync(Clock)).Version, "The deployed version stays.");
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(machine, Plan(machine, 3, Package(Zone), Package(Clock, "3.0.0", uses: [LogId], accepted: [$"replace:{Clock}"]))));
        Assert.AreEqual((PackagesErrorCodes.Refused, "A version of sample.clock is deployed from the PC, and the set 3 changes this service. Bring the installed version back with 'melody undeploy sample.clock' first."), (refused.Code, refused.Message));

        // The installed version is the one of the image and the set.
        number = await machine.Developer.RemoveAsync(Clock);
        await machine.UntilAsync(number, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);
        Assert.AreEqual("1.0.0", (await machine.Harness.GetStatusAsync(Clock)).Version);
        Assert.IsNotNull(machine.Harness.Manager.Plan.Find(Zone));
    }

    [TestMethod]
    public async Task Set_ThatDoesNotFitTheDeployedServices_IsRefusedBeforeAnythingStops()
    {
        const string Extra = "sample.extra", User = "sample.user";
        await using DeploymentMachine machine = await StartAsync(_folders);

        // A service that only the PC has offers a contract, and a package of the set offers it too.
        await machine.DeployAsync(Extra);
        (ServiceEntry service, string[] accepted) = Package("sample.other");
        service = service with { Manifest = service.Manifest with { Provides = [new ProvidedContract { Contract = Extra, Version = new(1, 0), Hash = string.Empty }] } };
        int number = machine.Deployments.Packages.Set.Number;
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(machine, Plan(machine, 2, (service, accepted))));
        Assert.AreEqual(PackagesErrorCodes.Refused, refused.Code);
        StringAssert.StartsWith(refused.Message, $"The set 2 does not fit the services deployed from the PC: {PlanError.TwoProviders}: ");
        StringAssert.EndsWith(refused.Message, $"Bring the installed versions back with 'melody undeploy {Extra}' first.");
        Assert.AreEqual(number, machine.Deployments.Packages.Set.Number);

        // A deployed service uses a contract of a package, which the next set takes away.
        await ApplyAndWaitAsync(machine, Plan(machine, 2, Package(Zone)));
        await machine.DeployAsync(User, change: static manifest => manifest with { Use = manifest.Use with { Contracts = [new ContractRequest { Contract = Zone, Version = new(1, 0) }] } });
        refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(machine, Plan(machine, 3)));
        Assert.AreEqual(PackagesErrorCodes.Refused, refused.Code);
        StringAssert.StartsWith(refused.Message, $"The set 3 does not fit the services deployed from the PC: {PlanError.NoProvider}: ");
        StringAssert.EndsWith(refused.Message, $"Bring the installed versions back with 'melody undeploy {User}' first.");
        Assert.AreEqual(2, machine.Deployments.Packages.Set.Number);
        Assert.AreEqual((ServiceState.Ready, 1), (await machine.Harness.GetStateAsync(Zone), machine.Harness.Launcher.Count(Zone)), "Nothing has stopped.");
    }

    [TestMethod]
    public void Reuse_KeepsWhatIsUnchanged()
    {
        BootPlanResult result = BootPlanBuilder.Build(new ImageDeclaration
        {
            Targets = [new ImageTarget("main", ["a.a", "a.b"]) { IsDefault = true }],
            Grants = [new ServiceRule { Id = "a.a", Uid = 900 }, new ServiceRule { Id = "a.b", Uid = 901 }],
        }, [ManagerHarness.Service("a.a"), ManagerHarness.Service("a.b")]);
        var before = new DeploymentPlan(result.Plan!, result.Policy!, null);
        var next = new DeploymentPlan(result.Plan! with { Services = [.. result.Plan!.Services.Select(static service => service with { })] },
            result.Policy! with { Rules = [result.Policy!.Rules[0] with { }, result.Policy.Rules[1] with { Network = true }] }, null);

        DeploymentPlan reused = DeploymentManager.Reuse(before, next, out string[] changed);
        CollectionAssert.AreEqual(new[] { "a.b" }, changed, "Its rights are others.");
        Assert.AreSame(before.Plan.Find("a.a"), reused.Plan.Find("a.a"));
        Assert.AreSame(before.Policy.Find("a.a"), reused.Policy.Find("a.a"));
        Assert.AreSame(next.Plan.Find("a.b"), reused.Plan.Find("a.b"));

        DeploymentManager.Reuse(before, next with { Plan = next.Plan with { Services = [next.Plan.Services[1] with { Path = "other" }] } }, out changed);
        CollectionAssert.AreEqual(new[] { "a.a", "a.b" }, changed, "One is gone, the other one has other files.");

        // melody.update owns the folder of a package, and can change its service.json without another name.
        ServiceEntry a = before.Plan.Find("a.a")!;
        DeploymentManager.Reuse(before, before with { Plan = before.Plan with { Services = [a with { Manifest = a.Manifest with { Sets = ["a.ready"] } }, before.Plan.Find("a.b")!] } }, out changed);
        CollectionAssert.AreEqual(new[] { "a.a" }, changed, "Its service.json is another one.");
    }

    private static async Task<Watched<DeploymentState>> ApplyAsync(DeploymentMachine machine, PackagePlan plan) => await machine.Harness.RunAsync(_ => machine.Deployments.Apply(plan, "melody.update"));

    private static async Task ApplyAndWaitAsync(DeploymentMachine machine, PackagePlan plan)
    {
        Watched<DeploymentState> applied = await ApplyAsync(machine, plan);
        await UntilAsync(machine, applied, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await GetResultAsync(machine, applied)).Result, applied.Value.Error);
    }

    private static async Task UntilAsync(DeploymentMachine machine, Watched<DeploymentState> applied, string step)
    {
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        await foreach (DeploymentState state in applied.WatchAsync(timeout.Token))
        {
            Assert.AreEqual(DeploymentResult.Running, state.Result, $"It has ended before the step {step}: {state.Error}");
            if (state.Step == step) break;
        }
        await machine.Harness.SettleAsync();
    }

    private static async Task<DeploymentState> GetResultAsync(DeploymentMachine machine, Watched<DeploymentState> applied)
    {
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        await foreach (DeploymentState state in applied.WatchAsync(timeout.Token))
        {
            if (state.Result != DeploymentResult.Running) break;
        }
        await machine.Harness.SettleAsync();
        return applied.Value;
    }

    /// <summary>The plan of the image with a set of packages from the PC, which a development image trusts with everything.</summary>
    private static PackagePlan Plan(DeploymentMachine machine, int number, params (ServiceEntry Service, string[] Accepted)[] packages)
    {
        PackageEntry[] entries = [.. packages.Select(static package => new PackageEntry(package.Service.Id, package.Service.Manifest.Version,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{package.Service.Id} {package.Service.Manifest.Version}"))), PackageEntry.FirstUser + package.Service.Id.Length, PackageSource.Pc, package.Accepted))
            .OrderBy(static entry => entry.Id, StringComparer.Ordinal)];
        var set = new PackageSet(PackageSet.KnownFormat, number, number - 1, DateTimeOffset.UnixEpoch, "test", entries);
        Assert.IsNull(set.FindProblem());
        PackagePlan plan = PackagePlan.Create(machine.Image, set, entry => new PackageFiles(packages.Single(package => package.Service.Id == entry.Id).Service.Manifest, $"/state/packages/{entry.Id}/{entry.Version}/app"), isStrict: false, assumeAccepted: null);
        Assert.IsEmpty(plan.LeftOut, string.Join(' ', plan.LeftOut.Select(static package => package.Reason)));
        return plan;
    }

    private static (ServiceEntry, string[]) Package(string id, string version = "1.0.0", string[]? uses = null, string[]? accepted = null)
    {
        ServiceEntry service = ManagerHarness.Service(id, uses, start: ServiceStart.Boot);
        return (service with { Manifest = service.Manifest with { Version = version } }, accepted ?? []);
    }

    private static (ServiceEntry, string[]) App(string id, string version = "1.0.0", string[]? accepted = null)
    {
        ServiceEntry app = ManagerHarness.App(id);
        return (app with { Manifest = app.Manifest with { Version = version } }, accepted ?? []);
    }

    /// <summary>The service tells why it cannot start, and its process ends.</summary>
    private static void Break(FakeProcess process, string reason) => process.OnStart = () =>
    {
        process.End(exitCode: 1);
        return FakeProcess.Fail(reason);
    };
}
