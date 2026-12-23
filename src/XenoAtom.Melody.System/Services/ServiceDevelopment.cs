// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Decides which process starts for development. A service that the PC has sent always does. One of the image does it for a single start, after <see cref="RestartAsync"/>, and its next start is a normal
/// one, whatever the reason for it is. It also opens the connections into these processes.
/// </summary>
/// <remarks>Everything runs on the loop of the manager. Only <see cref="DeploymentManager"/> has it, so nobody else can start a service like this.</remarks>
internal sealed class ServiceDevelopment
{
    /// <summary>The most that a restart can take: the old process has 15 s to end, and the new one 30 s to be ready.</summary>
    internal static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(50);

    /// <summary>How many services can have a tunnel that waits.</summary>
    private const int MaxWaiting = 16;

    private readonly ServiceManager _manager;
    private readonly Func<ServiceEntry, bool> _isDeployed;
    private readonly TimeProvider _time;

    /// <summary>What the next start of a service gets, and no later one.</summary>
    private readonly Dictionary<string, DevelopmentLaunch> _next = new(StringComparer.Ordinal);

    /// <summary>The processes for development that exist.</summary>
    private readonly Dictionary<string, IServiceProcess> _processes = new(StringComparer.Ordinal);

    /// <summary>The tunnels that wait for the agent of Hot Reload, one for each service.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _waiting = new(StringComparer.Ordinal);

    /// <summary>Ends with the next start of any process.</summary>
    private TaskCompletionSource _launched = new();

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
        manager.Launched += OnLaunched;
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
    /// <exception cref="JsonRpcException">There is no such service (<see cref="JsonRpcErrorCodes.NotFound"/>), or it does not start (<see cref="DeployErrorCodes.StartFailed"/>).</exception>
    internal Task RestartAsync(string service, string by, CancellationToken cancellationToken) =>

        // The caller can lose its connection by this, when it asks for the service that carries it.
        RestartOnceAsync(service, by, new DevelopmentLaunch()).WaitAsync(cancellationToken);

    /// <summary>Starts a service again whose process waits for a debugger.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>The new process, which has <see cref="IServiceProcess.Development"/>. The service is not ready.</returns>
    /// <exception cref="JsonRpcException">As for <see cref="RestartAsync"/>, or the process has ended at once (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal async Task<IServiceProcess> RestartForDebuggerAsync(string service, string by, CancellationToken cancellationToken)
    {
        await RestartOnceAsync(service, by, new DevelopmentLaunch(WaitForDebugger: true)).WaitAsync(cancellationToken);
        return _processes.GetValueOrDefault(service) ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} has started, and has ended again at once.");
    }

    /// <summary>Starts a service for a debugger. It waits only for the process, because nobody knows when the person lets it go on.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="start">Starts the service, and ends when it is ready.</param>
    /// <returns>A task that ends when the service has another process for development than before. It fails when the start fails before that.</returns>
    internal async Task StartProcessAsync(string service, Func<Task> start)
    {
        IServiceProcess? before = _processes.GetValueOrDefault(service);
        Task started = start();
        while (_processes.GetValueOrDefault(service) is not { } process || process == before)
        {
            if (started.IsCompleted)
            {
                await started;
                return;
            }
            await Task.WhenAny(started, _launched.Task);
        }
    }

    private async Task RestartOnceAsync(string service, string by, DevelopmentLaunch launch)
    {
        Prepare(service, launch);
        try
        {
            Func<Task> restart = () => _manager.RestartAsync(service, by);
            await (launch.WaitForDebugger ? StartProcessAsync(service, restart) : restart()).WaitAsync(RestartTimeout, _time);
        }
        catch (JsonRpcException exception) when (exception.Code == ServicesErrorCodes.StartFailed)
        {
            // The same number means something else in IDeploy.
            throw new JsonRpcException(DeployErrorCodes.StartFailed, exception.Message, exception);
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

    /// <summary>Waits for the next connection of the agent of Hot Reload in a service. The service does not have to exist yet.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The connection. The caller disposes it.</returns>
    /// <exception cref="JsonRpcException">Another call waits for the same service now, or too many wait (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal async Task<OwnedFd> AcceptHotReloadAsync(string service, CancellationToken cancellationToken)
    {
        if (!_waiting.ContainsKey(service) && _waiting.Count >= MaxWaiting) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"Tunnels for Hot Reload wait for {MaxWaiting} services already. End some of the tools that use this machine.");
        using var replaced = new CancellationTokenSource();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, replaced.Token);
        _waiting.Remove(service, out CancellationTokenSource? older);
        _waiting.Add(service, replaced);
        older?.Cancel();
        try
        {
            while (true)
            {
                // Before the first await, so that no process is missed.
                Task launched = _launched.Task;
                if (_processes.GetValueOrDefault(service)?.Development is { HasHotReload: true } access && await access.AcceptHotReloadAsync(ending.Token) is { } connection) return connection;
                await launched.WaitAsync(ending.Token);
            }
        }
        catch (OperationCanceledException) when (replaced.IsCancellationRequested)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"Another tool waits for the changes of {service} now.");
        }
        finally
        {
            if (_waiting.GetValueOrDefault(service) == replaced) _waiting.Remove(service);
        }
    }

    /// <summary>Connects to the socket of .NET for profilers.</summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>The connection. The caller disposes it.</returns>
    /// <exception cref="JsonRpcException">The service does not exist (<see cref="JsonRpcErrorCodes.NotFound"/>), runs without diagnostics (<see cref="DeployErrorCodes.NoDiagnostics"/>), or does not take the
    /// connection now (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal OwnedFd ConnectDiagnostics(string service)
    {
        try
        {
            return GetProcess(service).Development!.ConnectDiagnostics();
        }
        catch (Exception exception) when (exception is LinuxException or ObjectDisposedException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} does not take a connection for its diagnostics now. It has just started or has just ended, or many tools use them. Try again.", exception);
        }
    }

    /// <summary>Gets the process of a service that was started for development.</summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>The process, which has <see cref="IServiceProcess.Development"/>.</returns>
    /// <exception cref="JsonRpcException">The service does not exist (<see cref="JsonRpcErrorCodes.NotFound"/>), does not run (<see cref="JsonRpcErrorCodes.WrongState"/>), or runs without diagnostics
    /// (<see cref="DeployErrorCodes.NoDiagnostics"/>).</exception>
    internal IServiceProcess GetProcess(string service)
    {
        if (_processes.GetValueOrDefault(service) is { } process) return process;
        ServiceStatus status = _manager.Explain(service, 0).Status;
        throw status.ProcessId is null
            ? new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} does not run, so nothing can connect to it. 'melody services why {service}' tells why.")
            : new JsonRpcException(DeployErrorCodes.NoDiagnostics, $"{service} runs without diagnostics, as every service of the image. It has to start again with them.");
    }

    private DevelopmentLaunch? GetLaunch(ServiceEntry entry)
    {
        _next.Remove(entry.Id, out DevelopmentLaunch? launch);

        // Hot Reload is only for the first process: `dotnet watch` sends its changes for the one that it knows, and does not take a second one.
        return launch ?? (_isDeployed(entry) ? new DevelopmentLaunch() : null);
    }

    private void OnLaunched(string service, IServiceProcess process)
    {
        if (process.Development is not null)
        {
            _processes[service] = process;
            _ = ForgetAsync(service, process);
        }
        TaskCompletionSource launched = _launched;
        _launched = new TaskCompletionSource();
        launched.SetResult();
    }

    private async Task ForgetAsync(string service, IServiceProcess process)
    {
        await process.Ended;
        if (_processes.GetValueOrDefault(service) == process) _processes.Remove(service);
    }
}
