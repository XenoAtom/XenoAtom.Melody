// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The deployment of System without System: it takes what comes, and says what the test wants.</summary>
internal sealed class FakeDeploy : IDeploy
{
    internal FakeDeploy() => Watch = static _ => WatchSuccess();

    internal List<DeploymentRequest> Requests { get; } = [];

    internal List<string> Removed { get; } = [];

    internal List<int> RemovedDeployments { get; } = [];

    internal List<(int Deployment, int Seconds)> RemovedLater { get; } = [];

    internal List<string> Restarted { get; } = [];

    /// <summary>Gets or sets what happens before a service starts again for its diagnostics, such as an error.</summary>
    internal Action OnRestart { get; set; } = static () => { };

    internal Func<CancellationToken, IAsyncEnumerable<DeploymentState>> Watch { get; set; }

    /// <summary>Gets or sets what happens before a deployment begins, such as an error.</summary>
    internal Action OnStart { get; set; } = static () => { };

    /// <summary>Gets or sets what happens before the version of a deployment is removed, such as an error.</summary>
    internal Action OnRemoveDeployment { get; set; } = static () => { };

    /// <summary>Gets or sets what happens before the machine promises to remove a version later.</summary>
    internal Action OnRemoveLater { get; set; } = static () => { };

    internal List<TunnelRequest> Tunnels { get; } = [];

    /// <summary>Gets or sets the answer to <see cref="OpenTunnelAsync"/>. By default, no service has diagnostics.</summary>
    internal Func<TunnelRequest, CancellationToken, Task<OwnedFd>> OpenTunnel { get; set; } = static (_, _) => throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, "It has none.");

    internal TaskCompletionSource Confirmed { get; } = new();

    /// <summary>Gets the connection over which the confirmation has come.</summary>
    internal JsonRpcConnection? Confirming { get; private set; }

    internal static DeploymentState Create(DeploymentResult result, string step) => new(1, DeploymentKind.Service, "test.sample", result, step, false, null, null, [], null, null);

    public Task<int> StartAsync(DeploymentRequest request, CancellationToken cancellationToken)
    {
        OnStart();
        Requests.Add(request);
        return Task.FromResult(1);
    }

    public async IAsyncEnumerable<DeploymentState> WatchAsync(int deployment, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (DeploymentState state in Watch(cancellationToken)) yield return Requests.Count == 0 ? state : state with { Target = Requests[^1].Id };
    }

    public Task ConfirmAsync(int deployment, CancellationToken cancellationToken)
    {
        Confirming = JsonRpcConnection.Current;
        Confirmed.TrySetResult();
        return Task.CompletedTask;
    }

    public Task<int> RemoveAsync(string service, CancellationToken cancellationToken)
    {
        Removed.Add(service);
        return Task.FromResult(1);
    }

    public Task<int> RemoveDeploymentAsync(int deployment, CancellationToken cancellationToken)
    {
        OnRemoveDeployment();
        RemovedDeployments.Add(deployment);
        return Task.FromResult(1);
    }

    public Task RestartForDiagnosticsAsync(string service, CancellationToken cancellationToken)
    {
        OnRestart();
        Restarted.Add(service);
        return Task.CompletedTask;
    }

    public Task RemoveLaterAsync(int deployment, int seconds, CancellationToken cancellationToken)
    {
        OnRemoveLater();
        RemovedLater.Add((deployment, seconds));
        return Task.CompletedTask;
    }

    public Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken)
    {
        Tunnels.Add(request);
        return OpenTunnel(request, cancellationToken);
    }

    public Task<DeploymentState[]> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    internal static async IAsyncEnumerable<DeploymentState> WatchSuccess()
    {
        yield return Create(DeploymentResult.Running, "starting");
        await Task.Yield();
        yield return Create(DeploymentResult.Running, "watching") with { ReadyAfter = TimeSpan.FromSeconds(0.25) };
        await Task.Yield();
        yield return Create(DeploymentResult.Done, "watching") with { ReadyAfter = TimeSpan.FromSeconds(0.25) };
    }

    /// <summary>Creates what the build of a service writes.</summary>
    internal static string CreateService(PairedMachine machine, string kind = "service")
    {
        string folder = Directory.CreateDirectory(Path.Combine(machine.Folder, "service")).FullName;
        File.WriteAllText(Path.Combine(folder, "Sample.dll"), "an assembly");
        File.WriteAllText(Path.Combine(folder, "Sample.runtimeconfig.json"), """{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "11.0.0" } } }""");
        File.WriteAllText(Path.Combine(folder, "Sample.deps.json"), """{ "targets": { ".NETCoreApp,Version=v11.0": { "Sample/1.0.0": { "runtime": { "Sample.dll": {} } } } }, "libraries": { "Sample/1.0.0": {} } }""");
        File.WriteAllText(Path.Combine(folder, "service.json"), $$"""{ "format": 1, "kind": "{{kind}}", "id": "test.sample", "version": "1.0.0", "entry": "Sample.dll", "start": "{{(kind == "app" ? "demand" : "boot")}}" }""");
        return folder;
    }
}
