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
    private readonly ServiceSettings _settings;
    private readonly Action<bool, string> _end;
    private readonly Watched<ServiceStatus[]> _services;

    /// <summary>Creates the service. On the loop.</summary>
    /// <param name="manager">Knows and starts the services.</param>
    /// <param name="broker">Knows how many connections wait.</param>
    /// <param name="settings">Knows and saves the settings of the services.</param>
    /// <param name="end">Switches the machine off, or starts it again when the first argument is <see langword="true"/>. The second one is who asks for it. It must not wait.</param>
    internal ServicesService(ServiceManager manager, ConnectionBroker broker, ServiceSettings settings, Action<bool, string> end)
    {
        _manager = manager;
        _broker = broker;
        _settings = settings;
        _end = end;
        _services = new(manager.List());
        manager.Changed += () => _services.Value = _manager.List();
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.List());

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => Task.FromResult(_manager.Explain(service, _broker.GetWaitingCount(service)));

    public IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken) => _services.WatchAsync(cancellationToken);

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.GetBootTrace());

    public Task StartAsync(string service, CancellationToken cancellationToken) => _manager.StartAsync(service, ServiceCaller.Current.Component, cancellationToken);

    public Task StopAsync(string service, CancellationToken cancellationToken) => _manager.StopAsync(service, cancellationToken);

    public Task RestartAsync(string service, CancellationToken cancellationToken) => _manager.RestartAsync(service, ServiceCaller.Current.Component, cancellationToken);

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => Task.FromResult(_settings.List(service));

    public async Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken)
    {
        string by = ServiceCaller.Current.Component;
        if (await _settings.ChangeAsync(service, name, value, by, cancellationToken)) await _manager.RenewAsync(service, by, cancellationToken);
    }

    public Task PowerOffAsync(CancellationToken cancellationToken) => EndAsync(isRestart: false);

    public Task RebootAsync(CancellationToken cancellationToken) => EndAsync(isRestart: true);

    private Task EndAsync(bool isRestart)
    {
        _end(isRestart, ServiceCaller.Current.Component);
        return Task.CompletedTask;
    }
}
