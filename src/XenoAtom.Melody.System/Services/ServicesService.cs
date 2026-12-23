// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Offers <c>melody.services</c>: which services run, why, and their control. It runs on the loop of <see cref="ServiceManager"/>.</summary>
internal sealed class ServicesService : IServices
{
    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly ServiceSettings _settings;
    private readonly GenerationStore _generations;
    private readonly bool _isNormal;
    private readonly Action<SystemMessage, string> _end;
    private readonly Watched<ServiceStatus[]> _services;

    /// <summary>Creates the service. On the loop.</summary>
    /// <param name="manager">Knows and starts the services.</param>
    /// <param name="broker">Knows how many connections wait.</param>
    /// <param name="settings">Knows and saves the settings of the services.</param>
    /// <param name="generations">The generations of the machine.</param>
    /// <param name="isNormal">Whether this is the normal system, and not the setup or the rescue mode.</param>
    /// <param name="end">Stops everything, and then sends the first argument to PID 1. The second one is who asks for it. It must not wait.</param>
    internal ServicesService(ServiceManager manager, ConnectionBroker broker, ServiceSettings settings, GenerationStore generations, bool isNormal, Action<SystemMessage, string> end)
    {
        _manager = manager;
        _broker = broker;
        _settings = settings;
        _generations = generations;
        _isNormal = isNormal;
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

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => Task.FromResult(_settings.List(service));

    public async Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken)
    {
        string by = ServiceCaller.Current.Component;
        if (await _settings.ChangeAsync(service, name, value, by, cancellationToken)) await _manager.RenewAsync(service, by, cancellationToken);
    }

    public Task PowerOffAsync(CancellationToken cancellationToken) => EndAsync(new SystemMessage(SystemMessageKind.PowerOff));

    public Task RebootAsync(CancellationToken cancellationToken) => EndAsync(new SystemMessage(SystemMessageKind.Reboot));

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken)
    {
        // The normal system may have failed only because of something that is repaired now, so PID 1 chooses again as at the start of the machine.
        if (generation is null && !_isNormal) return EndAsync(new SystemMessage(SystemMessageKind.Restart));
        generation ??= _generations.LoadBootRecord(out _).ConfirmedGenerationId;
        if (generation is null) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "No generation of this image has worked yet.");

        // PID 1 checks the files, when everything has ended.
        if (!GenerationStore.IsValidGenerationId(generation) || !Directory.Exists(_generations.GetGenerationDirectory(generation)))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine has no generation '{generation}'.");
        return EndAsync(new SystemMessage(SystemMessageKind.Restart, generation));
    }

    private Task EndAsync(SystemMessage message)
    {
        _end(message, ServiceCaller.Current.Component);
        return Task.CompletedTask;
    }
}
