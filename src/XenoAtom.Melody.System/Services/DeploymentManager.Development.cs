// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// What a developer needs who changes a service again and again, or looks into it.
internal sealed partial class DeploymentManager
{
    private const int MaxRemovalSeconds = 60 * 60;

    private static readonly TimeSpan s_busyDelay = TimeSpan.FromSeconds(1);

    private readonly ServiceDevelopment _development;

    /// <summary>The services whose installed version comes back by itself, and what stops that.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _removals = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task RemoveLaterAsync(int deployment, int seconds, CancellationToken cancellationToken = default)
    {
        if (seconds is < 1 or > MaxRemovalSeconds) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A deployed version is removed after 1 to {MaxRemovalSeconds} seconds.");
        Deployment last = Find(deployment);
        string service = last.Target;
        if (_running != last || last.Kind != DeploymentKind.Service) ThrowIfNotDeployed(service); // The one that is just deployed counts too: nobody has to wait for its end.
        if (_deployments.FindLast(other => other.Target == service) != last) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"Another deployment of {service} has begun after deployment {deployment}, so its version is not there any more.");
        if (s_doors.Contains(service)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} cannot be removed later: the PC has to confirm at once that it still reaches the machine. Remove it now.");
        KeepDeployed(service);
        var stopped = new CancellationTokenSource();
        _removals.Add(service, stopped);
        _ = RemoveLaterAsync(service, TimeSpan.FromSeconds(seconds), ServiceCaller.Current.Component, stopped.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task RestartForDiagnosticsAsync(string service, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        string by = ServiceCaller.Current.Component;
        _gate.ThrowIfBusy(DeployErrorCodes.Busy);
        if (await FindDiagnosticsProblem(service) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, problem);

        // A change can have begun meanwhile.
        _gate.ThrowIfBusy(DeployErrorCodes.Busy);
        await _development.RestartAsync(service, by, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default)
    {
        if (!ServiceName.IsValid(request.Service)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A tunnel needs the id of a service. It needs {ServiceName.Rule}.");
        return request.Kind switch
        {
            TunnelKind.HotReload => await _development.AcceptHotReloadAsync(request.Service, cancellationToken),
            TunnelKind.Diagnostics => _development.ConnectDiagnostics(request.Service),
            _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"This version of Melody has no tunnel of the kind '{(int)request.Kind}'."),
        };
    }

    /// <summary>
    /// Ends a deployment that only watches its version, when the same developer already sends the next one of this service. It is done then, and nobody waits for the rest of <see cref="WatchTime"/>.
    /// </summary>
    private async Task EndWatchAsync(DeploymentRequest next)
    {
        if (_running is not { Kind: DeploymentKind.Service, IsReady: true, IsGoingBack: false } running || next.Kind != DeploymentKind.Service || running.Target != next.Id || running.Owner != next.Owner) return;
        if (s_doors.Contains(running.Target)) return;
        running.Replaced.TrySetResult();
        await running.Finished.Task;
    }

    /// <summary>A service that carries the tunnel to the PC cannot wait for something that comes through this tunnel.</summary>
    private static string? FindDoorProblem(DeploymentRequest request) => request.Launch is { HotReload: not null } && s_doors.Contains(request.Id)
        ? $"{request.Id} carries the connection of the PC, so Hot Reload cannot reach it. Deploy it without Hot Reload, as 'dotnet run' does." : null;

    private void ThrowIfNotDeployed(string service)
    {
        if (!IsDeployed(service))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, ServiceName.IsValid(service) ? $"No version of {service} is deployed, so there is nothing to remove." : $"This is not the id of a service. It needs {ServiceName.Rule}.");
    }

    /// <summary>Forgets what <see cref="RemoveLaterAsync(int, int, CancellationToken)"/> has asked for.</summary>
    private void KeepDeployed(string service)
    {
        if (_removals.Remove(service, out CancellationTokenSource? removal)) removal.Cancel();
    }

    private async Task RemoveLaterAsync(string service, TimeSpan time, string by, CancellationToken stopped)
    {
        try
        {
            await Task.Delay(time, _time, stopped);
            while (_gate.Busy is not null) await Task.Delay(s_busyDelay, _time, stopped);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (stopped.IsCancellationRequested) return;
        _removals.Remove(service);
        if (!IsDeployed(service)) return;
        Deployment deployment = Begin(DeploymentKind.Service, service, by);
        await RunAsync(deployment, () => RemoveServiceAsync(deployment));
    }
}
