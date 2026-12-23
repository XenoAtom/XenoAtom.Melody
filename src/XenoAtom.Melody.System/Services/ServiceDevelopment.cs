// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Decides which process starts for development. A service that the PC has sent always does. One of the image does it for a single start, after <see cref="RestartAsync"/>, and its next start is a normal
/// one, whatever the reason for it is.
/// </summary>
/// <remarks>Everything runs on the loop of the manager. Only <see cref="DeploymentManager"/> has it, so nobody else can start a service like this.</remarks>
internal sealed class ServiceDevelopment
{
    /// <summary>The most that a restart can take: the old process has 15 s to end, and the new one 30 s to be ready.</summary>
    internal static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(50);

    private readonly ServiceManager _manager;
    private readonly Func<ServiceEntry, bool> _isDeployed;
    private readonly TimeProvider _time;

    /// <summary>What the next start of a service gets, and no later one.</summary>
    private readonly Dictionary<string, DevelopmentLaunch> _next = new(StringComparer.Ordinal);

    /// <summary>Creates the object. The manager then asks it at each start.</summary>
    /// <param name="manager">The services.</param>
    /// <param name="isDeployed">Tells whether the PC has sent this version of a service.</param>
    /// <param name="time">The clock.</param>
    internal ServiceDevelopment(ServiceManager manager, Func<ServiceEntry, bool> isDeployed, TimeProvider time)
    {
        _manager = manager;
        _isDeployed = isDeployed;
        _time = time;
        manager.Development = GetLaunch;
    }

    /// <summary>Sets what the next start of a service gets. Whoever stops the service calls it before the next start.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="launch">The settings, or <see langword="null"/> for a start without special ones.</param>
    internal void Prepare(string service, DevelopmentLaunch? launch)
    {
        if (launch is null) _next.Remove(service);
        else _next[service] = launch;
    }

    /// <summary>Starts a service again, with the diagnostics of .NET, and waits until it is ready.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>A task that ends as the one of <see cref="ServiceManager.RestartAsync"/>.</returns>
    /// <exception cref="JsonRpcException">There is no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task RestartAsync(string service, string by, CancellationToken cancellationToken)
    {
        var launch = new DevelopmentLaunch();
        Prepare(service, launch);

        // The caller can lose its connection by this, when it asks for the service that carries it.
        return RestartOnceAsync(service, by, launch).WaitAsync(cancellationToken);
    }

    private async Task RestartOnceAsync(string service, string by, DevelopmentLaunch launch)
    {
        try
        {
            await _manager.RestartAsync(service, by).WaitAsync(RestartTimeout, _time);
        }
        catch (TimeoutException)
        {
            string[] waitsFor = _manager.Explain(service, 0).WaitsFor;
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} was not ready after {RestartTimeout.TotalSeconds:0} seconds{(waitsFor.Length > 0 ? $", because it waits for {string.Join(" and ", waitsFor)}" : string.Empty)}.");
        }
        finally
        {
            // It was for this start. When that one has not happened, a later one is not for the developer.
            if (ReferenceEquals(_next.GetValueOrDefault(service), launch)) _next.Remove(service);
        }
    }

    private DevelopmentLaunch? GetLaunch(ServiceEntry entry)
    {
        _next.Remove(entry.Id, out DevelopmentLaunch? launch);
        return launch ?? (_isDeployed(entry) ? new DevelopmentLaunch() : null);
    }
}
