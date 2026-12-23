// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The connections into the process of a service: when there is one, and who waits for it.</summary>
[TestClass]
public sealed class ServiceTunnelTests
{
    private static readonly DevelopmentLaunch s_hotReload = new(HotReload: new HotReloadSettings("Test.dll", "MIIB")), s_plain = new();

    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task HotReload_WaitsForTheAgentOfADeployment()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);

        // The version of the image runs, and has no agent. A service that does not exist yet can have a tunnel too.
        Task<OwnedFd> clock = await OpenAsync(machine, Clock), hello = await OpenAsync(machine, Hello);
        await machine.Harness.RunAsync(static manager => manager.RestartAsync(Clock, "test"));
        Assert.IsFalse(clock.IsCompleted);

        await DeployAsync(machine, Clock, s_hotReload);
        await ConnectAsync(machine, Clock, 7);
        Assert.AreEqual(7, await GetNumberAsync(clock));

        // Each connection of the agent goes to one tunnel. One that comes later finds it too.
        await ConnectAsync(machine, Clock, 8);
        Assert.AreEqual(8, await GetNumberAsync(await OpenAsync(machine, Clock)));
        Assert.IsFalse(hello.IsCompleted);
        await DeployAsync(machine, Hello, s_hotReload);
        await ConnectAsync(machine, Hello, 9);
        Assert.AreEqual(9, await GetNumberAsync(hello));
        ServiceDevelopmentTests.AssertLaunches(machine, Clock, null, null, s_hotReload);
    }

    [TestMethod]
    public async Task HotReload_AfterAFailure_DependsOnATunnel()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        await DeployAsync(machine, Clock, s_hotReload);
        await ConnectAsync(machine, Clock, 1);
        Assert.AreEqual(1, await GetNumberAsync(await OpenAsync(machine, Clock)));

        // Nobody waits, so the agent would hold back the start for nothing.
        await FailAsync(machine, Clock);

        // The tool on the PC has seen the end, and waits for the next process.
        Task<OwnedFd> next = await OpenAsync(machine, Clock);
        await FailAsync(machine, Clock);
        await ConnectAsync(machine, Clock, 2);
        Assert.AreEqual(2, await GetNumberAsync(next));

        // A tool that has gone does not count, nor do the settings of another version.
        using var cancellation = new CancellationTokenSource();
        Task<OwnedFd> gone = await OpenAsync(machine, Clock, cancellation.Token);
        await machine.Harness.RunAsync(_ => cancellation.Cancel());
        await Assert.ThrowsAsync<OperationCanceledException>(() => gone);
        await FailAsync(machine, Clock);
        next = await OpenAsync(machine, Clock);
        await DeployAsync(machine, Clock, null);
        await FailAsync(machine, Clock);
        Assert.IsFalse(next.IsCompleted);
        ServiceDevelopmentTests.AssertLaunches(machine, Clock, null, s_hotReload, s_plain, s_hotReload, s_plain, s_plain, s_plain);
    }

    [TestMethod]
    public async Task HotReload_HasOneTunnelForAService_AndTheLastOneWins()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Task<OwnedFd> first = await OpenAsync(machine, Clock), second = await OpenAsync(machine, Clock);
        Assert.AreEqual((JsonRpcErrorCodes.WrongState, "Another tool waits for the changes of sample.clock now."), await GetErrorAsync(first));

        // Also while the first one waits for the agent of a process.
        await DeployAsync(machine, Clock, s_hotReload);
        Task<OwnedFd> third = await OpenAsync(machine, Clock);
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, (await GetErrorAsync(second)).Code);
        await ConnectAsync(machine, Clock, 3);
        Assert.AreEqual(3, await GetNumberAsync(third));
    }

    [TestMethod]
    public async Task HotReload_HasALimitedNumberOfTunnels()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        using var cancellation = new CancellationTokenSource();
        Task<OwnedFd>[] waiting = new Task<OwnedFd>[16];
        for (int i = 0; i < waiting.Length; i++) waiting[i] = await OpenAsync(machine, $"sample.service{i}", cancellation.Token);
        (int code, string message) = await GetErrorAsync(await OpenAsync(machine, Clock));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, code);
        Assert.StartsWith("Tunnels for Hot Reload wait for 16 services already.", message);
        Assert.IsTrue(waiting.All(static tunnel => !tunnel.IsCompleted));

        // One of them can be replaced, and all of them can end.
        waiting[3] = await OpenAsync(machine, "sample.service3", cancellation.Token);
        await machine.Harness.RunAsync(_ => cancellation.Cancel());
        foreach (Task<OwnedFd> tunnel in waiting) await Assert.ThrowsAsync<Exception>(() => tunnel);
        Assert.IsFalse((await OpenAsync(machine, Clock)).IsCompleted);
    }

    [TestMethod]
    public async Task Diagnostics_NeedAStartForDevelopment()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await GetErrorAsync(await OpenAsync(machine, "no.service", kind: TunnelKind.Diagnostics))).Code);
        Assert.AreEqual((DeployErrorCodes.NoDiagnostics, "sample.clock runs without diagnostics, as every service of the image. It has to start again with them."),
            await GetErrorAsync(await OpenAsync(machine, Clock, kind: TunnelKind.Diagnostics)));

        await machine.Developer.RestartForDiagnosticsAsync(Clock);
        Assert.AreEqual(1, await GetNumberAsync(await OpenAsync(machine, Clock, kind: TunnelKind.Diagnostics)));
        await machine.Harness.ProcessAsync(Clock, static process => process.Development!.OnConnectDiagnostics = static () => throw new LinuxException(LinuxError.ConnectionRefused, "connect"));
        (int code, string message) = await GetErrorAsync(await OpenAsync(machine, Clock, kind: TunnelKind.Diagnostics));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, code);
        Assert.StartsWith("sample.clock does not take a connection for its diagnostics now.", message);

        // Between two processes there is nothing, and the next one of the image is a normal one.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.SettleAsync();
        (code, message) = await GetErrorAsync(await OpenAsync(machine, Clock, kind: TunnelKind.Diagnostics));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, code);
        Assert.StartsWith("sample.clock does not run, so nothing can connect to it.", message);
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(DeployErrorCodes.NoDiagnostics, (await GetErrorAsync(await OpenAsync(machine, Clock, kind: TunnelKind.Diagnostics))).Code);
    }

    [TestMethod]
    public async Task ServiceOfTheImage_NeverHasAnAgent()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        string[] services = [.. machine.Harness.Manager.Plan.Services.Select(static service => service.Id)];
        Task<OwnedFd>[] tunnels = new Task<OwnedFd>[services.Length];
        for (int i = 0; i < services.Length; i++) tunnels[i] = await OpenAsync(machine, services[i]);
        foreach (string service in services) await machine.Harness.RunAsync(manager => manager.RestartAsync(service, "test"));
        await machine.Developer.RestartForDiagnosticsAsync(Clock);
        Assert.IsTrue(machine.Harness.Launcher.Processes.All(static process => process.Settings?.HotReload is null));
        Assert.IsTrue(tunnels.All(static tunnel => !tunnel.IsCompleted));
    }

    [TestMethod]
    public async Task RequestWithoutSense_IsRefused()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        foreach (string? service in (string?[])[null, "", "../sample", "Sample Clock"]) Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, (await GetErrorAsync(await OpenAsync(machine, service!))).Code);
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, "This version of Melody has no tunnel of the kind '99'."), await GetErrorAsync(await OpenAsync(machine, Clock, kind: (TunnelKind)99)));
    }

    /// <summary>Asks for a tunnel, as over a connection.</summary>
    /// <returns>The tunnel. It can still wait.</returns>
    private static Task<Task<OwnedFd>> OpenAsync(DeploymentMachine machine, string service, CancellationToken cancellationToken = default, TunnelKind kind = TunnelKind.HotReload) =>
        machine.Harness.RunAsync(_ => machine.Deployments.OpenTunnelAsync(new TunnelRequest(kind, service), cancellationToken));

    private static async Task DeployAsync(DeploymentMachine machine, string service, DevelopmentLaunch? launch)
    {
        int number = await machine.Developer.StartAsync(machine.CreateRequest(service) with { Launch = launch });
        await machine.UntilAsync(number, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(number);
    }

    private static async Task FailAsync(DeploymentMachine machine, string service)
    {
        int count = machine.Harness.Launcher.Count(service);
        await machine.Harness.ProcessAsync(service, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(count + 1, machine.Harness.Launcher.Count(service));
    }

    private static Task ConnectAsync(DeploymentMachine machine, string service, int number) => machine.Harness.RunAsync(_ => machine.Harness.Launcher.Last(service).Development!.Connect(number));

    private static async Task<int> GetNumberAsync(Task<OwnedFd> tunnel)
    {
        using OwnedFd descriptor = await tunnel.WaitAsync(DeploymentMachine.Timeout);
        return descriptor.DangerousGetRawFd();
    }

    private static async Task<(int Code, string Message)> GetErrorAsync(Task tunnel)
    {
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => tunnel.WaitAsync(DeploymentMachine.Timeout));
        return (error.Code, error.Message);
    }
}
