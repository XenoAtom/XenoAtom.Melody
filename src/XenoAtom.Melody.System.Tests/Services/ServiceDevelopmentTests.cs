// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Which processes start with the openings for development, and which never do.</summary>
[TestClass]
public sealed class ServiceDevelopmentTests
{
    private static readonly HotReloadSettings s_hotReload = new("Test.dll", "MIIB");

    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task ServicesOfTheImage_AlwaysStartNormally()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        string[] services = [.. machine.Harness.Manager.Plan.Services.Select(static service => service.Id)];
        CollectionAssert.AreEquivalent(new[] { Clock, LogId, Network, Devlink, Viewer, Panel }, services);

        // By the target or by hand, again by hand, after a failure, and while the same machine has services from the PC.
        foreach (string service in services) await machine.Harness.RunAsync(manager => manager.StartAsync(service, "test"));
        foreach (string service in services) await machine.Harness.RunAsync(manager => manager.RestartAsync(service, "test"));
        await machine.DeployAsync(Hello);
        foreach (string service in services)
        {
            await machine.Harness.ProcessAsync(service, static process => process.End(signal: 11));
            await machine.Harness.AdvanceAsync(1);
        }
        await machine.Harness.RunAsync(static manager => manager.StartAsync(Viewer, "test")); // An app comes back only when a person wants it.

        foreach (string service in services)
        {
            Assert.AreEqual(3, machine.Harness.Launcher.Count(service), service);
            Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(service));
        }
        AssertLaunches(machine, Hello, new DevelopmentLaunch());
        Assert.IsTrue(machine.Harness.Launcher.Processes.Where(static process => process.Id != Hello).All(static process => process.Settings is null && process.Development is null));
    }

    [TestMethod]
    public async Task ServiceFromThePc_IsInDevelopment_UntilItIsRemoved()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await machine.DeployAsync(Clock);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        await machine.Harness.RunAsync(static manager => manager.RestartAsync(Clock, "test"));
        int removal = await machine.Developer.RemoveAsync(Clock);
        await machine.UntilAsync(removal, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(removal);
        AssertLaunches(machine, Clock, null, new DevelopmentLaunch(), new DevelopmentLaunch(), new DevelopmentLaunch(), null);
    }

    [TestMethod]
    [DataRow(Clock, true)]
    [DataRow(Viewer, false)]
    public async Task SettingsOfADeployment_AreForItsFirstStart(string service, bool runsBefore)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var launch = new DevelopmentLaunch(HotReload: s_hotReload);
        int number = await machine.Developer.StartAsync(machine.CreateRequest(service) with { Launch = launch });
        await machine.UntilAsync(number, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);
        await machine.Harness.RunAsync(manager => manager.RestartAsync(service, "test"));
        AssertLaunches(machine, service, [.. runsBefore ? [null] : Array.Empty<DevelopmentLaunch?>(), launch, new DevelopmentLaunch()]);

        // The next version without settings has none.
        await machine.DeployAsync(service);
        Assert.AreEqual(new DevelopmentLaunch(), machine.Harness.Launcher.Last(service).Settings);
    }

    [TestMethod]
    public async Task VersionThatDoesNotStart_LeavesNoSettings()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);

        // It waits for a condition that does not come, so its settings are never used.
        DeploymentRequest request = machine.CreateRequest(Clock, static manifest => manifest with { WaitFor = ["melody.reachable"] }) with { Launch = new DevelopmentLaunch(HotReload: s_hotReload) };
        int number = await machine.Developer.StartAsync(request);
        await machine.UntilAsync(number, "starting");
        await machine.Harness.AdvanceAsync(10);
        await machine.AssertUndoneAsync(number, "because it waits for melody.reachable");
        AssertLaunches(machine, Clock, null, null);
    }

    [TestMethod]
    public async Task ServiceOfTheImage_IsInDevelopmentForOneStart()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await machine.Developer.RestartForDiagnosticsAsync(Clock);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
        Assert.AreEqual("melody.devlink", (await machine.Harness.ExplainAsync(Clock)).RequestedBy);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        AssertLaunches(machine, Clock, null, new DevelopmentLaunch(), null);

        // One that did not run starts too, also an app.
        foreach (string service in new[] { LogId, Viewer })
        {
            await machine.Developer.RestartForDiagnosticsAsync(service);
            await machine.Harness.RunAsync(manager => manager.RestartAsync(service, "test"));
            AssertLaunches(machine, service, new DevelopmentLaunch(), null);
        }
    }

    [TestMethod]
    public async Task RestartForDiagnostics_ThatFails_LeavesNothingForLater()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);

        // The process fails, and the next attempt is a normal one.
        machine.Harness.Launcher.Prepare = static process => process.OnStart = () => FakeProcess.Fail("broken");
        JsonRpcException failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RestartForDiagnosticsAsync(Clock));
        Assert.AreEqual((DeployErrorCodes.StartFailed, "broken"), (failure.Code, failure.Message));
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
        await machine.Harness.AdvanceAsync(1);
        AssertLaunches(machine, Clock, null, new DevelopmentLaunch(), null);

        // The old process does not end, so no new one starts. A person starts the service later.
        machine.Harness.Launcher.Last(Clock).OnStop = static (_, _) => FakeProcess.Never();
        machine.Harness.Launcher.Last(Clock).IsKillIgnored = true;
        Task restart = machine.Developer.RestartForDiagnosticsAsync(Clock);
        await machine.Harness.SettleAsync();
        await machine.Harness.AdvanceAsync(16);
        failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => restart);
        StringAssert.Contains(failure.Message, ServiceManager.HangsInKernelReason);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
        await machine.Harness.RunAsync(static manager => manager.StartAsync(Clock, "test"));
        AssertLaunches(machine, Clock, null, new DevelopmentLaunch(), null, null);
    }

    [TestMethod]
    public async Task RestartForDiagnostics_GoesOnWithoutTheCaller()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Harness.Launcher.Last(Clock).OnStop = static (_, _) => FakeProcess.Never();
        using var cancellation = new CancellationTokenSource();
        Task restart = machine.Developer.RestartForDiagnosticsAsync(Clock, cancellation.Token);
        await machine.Harness.RunAsync(static _ => { });
        await UntilAsync(machine, ServiceState.Stopping);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => restart);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 0));
        AssertLaunches(machine, Clock, null, new DevelopmentLaunch());
    }

    [TestMethod]
    public async Task RestartForDiagnostics_IsRefused()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RestartForDiagnosticsAsync("no.service"))).Code);
        await machine.DeployAsync(Clock, "watching");
        Assert.AreEqual(DeployErrorCodes.Busy, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RestartForDiagnosticsAsync(LogId))).Code);
        Assert.AreEqual(0, machine.Harness.Launcher.Count(LogId));

        using var folders = new DeploymentFolders();
        await using DeploymentMachine rescue = await StartAsync(folders, refusal: "The rescue system runs.");
        Assert.AreEqual((JsonRpcErrorCodes.WrongState, "The rescue system runs."), await GetErrorAsync(rescue.Developer.RestartForDiagnosticsAsync(Clock)));
        AssertLaunches(rescue, Clock, [null]);

        static async Task<(int, string)> GetErrorAsync(Task task)
        {
            JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => task);
            return (error.Code, error.Message);
        }
    }

    /// <summary>To find out whether the service has a password, System reads its files. A change can begin meanwhile.</summary>
    [TestMethod]
    public async Task RestartForDiagnostics_LooksAgainWhetherAChangeRuns()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        machine.Deployments.FindDiagnosticsProblem = async service =>
        {
            Assert.AreEqual(Clock, service);
            await Task.Yield();
            machine.Gate.Enter("The settings of sample.clock change.", DeployErrorCodes.Busy);
            return null;
        };
        JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RestartForDiagnosticsAsync(Clock));
        Assert.AreEqual((DeployErrorCodes.Busy, "The settings of sample.clock change."), (busy.Code, busy.Message));
        AssertLaunches(machine, Clock, [null]);
    }

    // The state changes with a call over a connection, which has a loop of its own.
    private static async Task UntilAsync(DeploymentMachine machine, ServiceState state)
    {
        long start = global::System.Diagnostics.Stopwatch.GetTimestamp();
        while (await machine.Harness.GetStateAsync(Clock) != state) Assert.IsLessThan(ManagerHarness.Timeout, global::System.Diagnostics.Stopwatch.GetElapsedTime(start));
    }

    internal static void AssertLaunches(DeploymentMachine machine, string service, params DevelopmentLaunch?[] expected) =>
        CollectionAssert.AreEqual(expected, machine.Harness.Launcher.Processes.Where(process => process.Id == service).Select(static process => process.Settings).ToArray());
}
