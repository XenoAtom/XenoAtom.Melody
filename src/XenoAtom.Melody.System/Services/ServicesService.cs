// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Offers <c>melody.services</c>: which services run, why, and their control. It runs on the loop of <see cref="ServiceManager"/>.</summary>
internal sealed class ServicesService : IServices
{
    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly Func<bool, string, Task> _end;
    private readonly Watched<ServiceStatus[]> _services;

    /// <summary>Creates the service. On the loop.</summary>
    /// <param name="manager">Knows and starts the services.</param>
    /// <param name="broker">Knows how many connections wait.</param>
    /// <param name="end">Switches the machine off, or starts it again when the first argument is <see langword="true"/>. The second one is who asks for it. The task ends when it has begun.</param>
    internal ServicesService(ServiceManager manager, ConnectionBroker broker, Func<bool, string, Task> end)
    {
        _manager = manager;
        _broker = broker;
        _end = end;
        _services = new(manager.List());
        manager.Changed += () => _services.Value = _manager.List();
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.List());

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => Task.FromResult(_manager.Explain(service, _broker.GetWaitingCount(service)));

    public IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken) => _services.WatchAsync(cancellationToken);

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.GetBootTrace());

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => Task.FromResult(_broker.ListContracts());

    public Task StartAsync(string service, CancellationToken cancellationToken) => _manager.StartAsync(service, ServiceCaller.Current.Component, cancellationToken);

    public Task StopAsync(string service, CancellationToken cancellationToken) => _manager.StopAsync(service, cancellationToken);

    public Task RestartAsync(string service, CancellationToken cancellationToken) => _manager.RestartAsync(service, ServiceCaller.Current.Component, cancellationToken);

    public Task PowerOffAsync(CancellationToken cancellationToken) => _end(false, ServiceCaller.Current.Component);

    public Task RebootAsync(CancellationToken cancellationToken) => _end(true, ServiceCaller.Current.Component);
}
