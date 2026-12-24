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
    private readonly SettingsManager _settings;
    private readonly ChangeGate _gate;
    private readonly Func<string?, string> _findGeneration;
    private readonly bool _isNormal;
    private readonly Action<SystemMessage, string> _end;
    private readonly Watched<ServiceStatus[]> _services;

    /// <summary>Creates the service. On the loop.</summary>
    /// <param name="manager">Knows and starts the services.</param>
    /// <param name="broker">Knows how many connections wait.</param>
    /// <param name="settings">Knows and saves the settings of the services.</param>
    /// <param name="gate">Lets one change run at a time.</param>
    /// <param name="findGeneration">Finds a generation, as <see cref="FindGeneration"/>. It reads the disk, so it is not called on the loop.</param>
    /// <param name="isNormal">Whether this is the normal system, and not the setup or the rescue mode.</param>
    /// <param name="end">Stops everything, and then sends the first argument to PID 1. The second one is who asks for it. It must not wait.</param>
    internal ServicesService(ServiceManager manager, ConnectionBroker broker, SettingsManager settings, ChangeGate gate, Func<string?, string> findGeneration, bool isNormal, Action<SystemMessage, string> end)
    {
        _manager = manager;
        _broker = broker;
        _settings = settings;
        _gate = gate;
        _findGeneration = findGeneration;
        _isNormal = isNormal;
        _end = end;
        _services = new(manager.List());
        manager.Changed += () => _services.Value = _manager.List();
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.List());

    /// <summary>Gets why an installed package does not run, or <see langword="null"/>. On the loop.</summary>
    internal Func<string, string?> FindLeftOut { get; init; } = static _ => null;

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken)
    {
        if (_manager.Plan.Find(service) is null && FindLeftOut(service) is { } reason) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The installed package {service} does not run: {reason}");
        return Task.FromResult(_manager.Explain(service, _broker.GetWaitingCount(service)));
    }

    public IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken) => _services.WatchAsync(cancellationToken);

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => Task.FromResult(_manager.GetBootTrace());

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => Task.FromResult(_broker.ListContracts());

    public Task StartAsync(string service, CancellationToken cancellationToken)
    {
        _settings.ThrowIfReplacing(service);
        return _manager.StartAsync(service, ServiceCaller.Current.Component, cancellationToken);
    }

    public Task StopAsync(string service, CancellationToken cancellationToken)
    {
        _settings.ThrowIfReplacing(service);
        return _manager.StopAsync(service, cancellationToken);
    }

    public Task RestartAsync(string service, CancellationToken cancellationToken)
    {
        _settings.ThrowIfReplacing(service);
        return _manager.RestartAsync(service, ServiceCaller.Current.Component, cancellationToken);
    }

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => _settings.ListSettingsAsync(service);

    public async Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken)
    {
        string by = ServiceCaller.Current.Component;
        using ChangeGate.Pass pass = _gate.Enter($"A change of the settings by {by} runs. Wait until it has ended, and try again.", ServicesErrorCodes.Busy);
        if (await _settings.ChangeSettingAsync(service, name, value, new SettingsAuthor(by), cancellationToken) is not { } changed) return;
        try
        {
            await _manager.RenewAsync(changed, by, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new JsonRpcException(ServicesErrorCodes.StartFailed, $"The value is saved, but {changed} has not started again within a minute.");
        }
        _settings.ThrowIfRefused(service, name, changed);
    }

    public Task PowerOffAsync(CancellationToken cancellationToken)
    {
        _end(new SystemMessage(SystemMessageKind.PowerOff), ServiceCaller.Current.Component);
        return Task.CompletedTask;
    }

    public Task RebootAsync(CancellationToken cancellationToken)
    {
        _end(new SystemMessage(SystemMessageKind.Reboot), ServiceCaller.Current.Component);
        return Task.CompletedTask;
    }

    public async Task StartGenerationAsync(string? generation, CancellationToken cancellationToken)
    {
        string by = ServiceCaller.Current.Component;

        // The restart would cut another change.
        using ChangeGate.Pass pass = _gate.Enter($"Another generation of System starts, because {by} has asked for it. Wait until it runs, and try again.", ServicesErrorCodes.Busy);

        // The normal system may have failed only because of something that is repaired now, so PID 1 chooses again as at the start of the machine.
        // A disk that hangs must not stop the loop: PID 1 would take System for one that hangs itself.
        if (generation is not null || _isNormal) generation = await Task.Run(() => _findGeneration(generation), cancellationToken).WaitAsync(cancellationToken);
        _end(new SystemMessage(SystemMessageKind.Restart, generation), by);
    }

    /// <summary>Finds a generation that a caller asks for.</summary>
    /// <param name="generations">The generations of the machine.</param>
    /// <param name="generation">The generation, or <see langword="null"/> for the one that has worked last.</param>
    /// <returns>The generation. PID 1 checks its files, when everything has ended.</returns>
    /// <exception cref="JsonRpcException">The machine does not have it, or it was deployed and is not confirmed.</exception>
    internal static string FindGeneration(GenerationStore generations, string? generation)
    {
        generation ??= generations.LoadBootRecord(out _).ConfirmedGenerationId ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "No generation of this image has worked yet.");
        if (!GenerationStore.IsValidGenerationId(generation) || !Directory.Exists(generations.GetGenerationDirectory(generation)))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine has no generation '{generation}'.");
        if (generations.FindGenerationBeforeTrial(generation) is not null)
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The generation '{generation}' was deployed and is not confirmed, so the PC might not reach the machine any more. Deploy it again with 'melody deploy --system'.");
        return generation;
    }
}
