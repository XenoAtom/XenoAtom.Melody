// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// What a developer needs who changes a service again and again, or looks into it.
internal sealed partial class DeploymentManager
{
    private const string TunnelService = "melody.devlink";
    private const int MaxRemovalSeconds = 60 * 60;

    private static readonly TimeSpan s_busyDelay = TimeSpan.FromSeconds(1);

    private readonly ServiceDevelopment _development;
    private readonly ServiceDebuggers _debuggers;

    /// <summary>The services whose installed version comes back by itself, and what stops that.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _removals = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task RemoveLaterAsync(string service, int seconds, CancellationToken cancellationToken = default)
    {
        if (seconds is < 1 or > MaxRemovalSeconds) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A deployed version is removed after 1 to {MaxRemovalSeconds} seconds.");
        if (_running?.Target != service) ThrowIfNotDeployed(service); // The one that is just deployed counts too: nobody has to wait for its end.
        if (s_doors.Contains(service)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} cannot be removed later: the PC has to confirm at once that it still reaches the machine. Remove it now.");
        KeepDeployed(service);
        var stopped = new CancellationTokenSource();
        _removals.Add(service, stopped);
        _ = RemoveLaterAsync(service, TimeSpan.FromSeconds(seconds), ServiceCaller.Current.Component, stopped.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RestartForDiagnosticsAsync(string service, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        ThrowIfBusy();
        return _development.RestartAsync(service, ServiceCaller.Current.Component, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default)
    {
        if (!ServiceName.IsValid(request.Service)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A tunnel needs the id of a service. It needs {ServiceName.Rule}.");
        return request.Kind switch
        {
            TunnelKind.HotReload => await _development.AcceptHotReloadAsync(request.Service, cancellationToken),
            TunnelKind.Diagnostics => _development.ConnectDiagnostics(request.Service),
            TunnelKind.Debugger => await OpenDebuggerAsync(request, cancellationToken),
            _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"This version of Melody has no tunnel of the kind '{(int)request.Kind}'."),
        };
    }

    private Task<OwnedFd> OpenDebuggerAsync(TunnelRequest request, CancellationToken cancellationToken)
    {
        if (request.Debugger is not { } start) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "A tunnel to a debugger needs the debugger.");
        if (request.Service == TunnelService) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{TunnelService} carries the connection of the debugger. When it stands still, so does the debugger.");
        if (start.FromStart)
        {
            if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
            if (s_doors.Contains(request.Service)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{request.Service} carries the connection of the PC, so it cannot wait for a debugger. Let the debugger look into the process that runs.");
            ThrowIfBusy();
        }
        return _debuggers.OpenAsync(request.Service, start, ServiceCaller.Current.Component, cancellationToken);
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
    private static string? FindDoorProblem(DeploymentRequest request) => request.Launch is { WaitForDebugger: true } or { HotReload: not null } && s_doors.Contains(request.Id)
        ? $"{request.Id} carries the connection of the PC, so neither Hot Reload nor a debugger can wait for it. Deploy it without them, as 'dotnet run' does." : null;

    private void ThrowIfNotDeployed(string service)
    {
        if (!IsDeployed(service))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, ServiceName.IsValid(service) ? $"No version of {service} is deployed, so there is nothing to remove." : $"This is not the id of a service. It needs {ServiceName.Rule}.");
    }

    /// <summary>Forgets what <see cref="RemoveLaterAsync(string, int, CancellationToken)"/> has asked for.</summary>
    private void KeepDeployed(string service)
    {
        if (_removals.Remove(service, out CancellationTokenSource? removal)) removal.Cancel();
    }

    private async Task RemoveLaterAsync(string service, TimeSpan time, string by, CancellationToken stopped)
    {
        try
        {
            await Task.Delay(time, _time, stopped);
            while (_running is not null || _updateDisk is not null) await Task.Delay(s_busyDelay, _time, stopped);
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
