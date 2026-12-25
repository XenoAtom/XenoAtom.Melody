// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The side of System of the connection to one process of a service: what the process can ask for, and what happens when it does not follow the rules.
/// </summary>
/// <remarks>
/// <para>Everything runs on the loop of the manager. The process is a stranger: nothing that it sends may stop System or reach another service that it has no right to.</para>
/// <para>When it breaks a rule that a service of the SDK never breaks, the connection ends. The manager then ends the process and starts it again.</para>
/// </remarks>
internal sealed class ServiceControl : IMelodySystem, IDisposable
{
    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly BrokerClient _client;
    private readonly string[] _reservedNames;
    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly KeptDescriptors _kept;
    private readonly SettingsManager _settings;
    private readonly bool _isDevelopment;
    private readonly JsonRpcConnection _connection;
    private string? _violation;
    private bool _hasReportedFailure;
    private bool _isDisposed;

    /// <summary>Starts to listen to a process.</summary>
    /// <param name="client">The service.</param>
    /// <param name="reservedNames">The names of the descriptors that System opens for each process of the service.</param>
    /// <param name="transport">The connection to descriptor 3 of the process. This object owns it.</param>
    /// <param name="manager">Gets the conditions that the service sets.</param>
    /// <param name="broker">Gets the connections that the service opens.</param>
    /// <param name="kept">Gets the descriptors that the service keeps.</param>
    /// <param name="settings">Gets the changes that the service makes in its own settings.</param>
    /// <param name="isDevelopment">Whether the process was started for development.</param>
    internal ServiceControl(BrokerClient client, string[] reservedNames, IJsonRpcTransport transport, ServiceManager manager, ConnectionBroker broker, KeptDescriptors kept, SettingsManager settings, bool isDevelopment = false)
    {
        _client = client;
        _reservedNames = reservedNames;
        _manager = manager;
        _broker = broker;
        _kept = kept;
        _settings = settings;
        _isDevelopment = isDevelopment;
        _connection = new JsonRpcConnection(transport, new JsonRpcOptions
        {
            Context = manager.Loop,
            IsTracingEnabled = false,
            MaxCalls = 32,
            OnFailure = OnFailure,
        });
        _connection.Serve<IMelodySystem>(this);
        Process = _connection.GetClient<IMelodyProcess>();
        Disconnected = WaitForEndAsync();
        _connection.Start();
    }

    /// <summary>Gets what the process offers.</summary>
    internal IMelodyProcess Process { get; }

    /// <summary>
    /// Gets a task that ends with the connection. It never fails. The result is why the service has ended it or which rule it has broken, or <see langword="null"/> when nobody has said
    /// anything. The text can be from the service.
    /// </summary>
    internal Task<string?> Disconnected { get; }

    /// <summary>The process has ended, so its connection and all that it has opened end too. What it has sent before and nobody has read has no effect anymore, because the next process of the service has the same id.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _ = _connection.CloseAsync();
        _broker.EndClient(_client);
    }

    Task IMelodySystem.OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken)
    {
        // An error goes to OnFailure, because the message has no answer.
        if (_isDisposed) connection.Dispose();
        else _broker.Open(_client, contract, version, connection);
        return Task.CompletedTask;
    }

    Task IMelodySystem.OpenForPcAsync(string contract, int version, RelayedPc pc, OwnedFd connection, CancellationToken cancellationToken)
    {
        if (_isDisposed) connection.Dispose();
        else _broker.Open(_client, contract, version, connection, pc);
        return Task.CompletedTask;
    }

    Task IMelodySystem.RemovePcAsync(string key, CancellationToken cancellationToken)
    {
        if (!_client.RelaysPcs) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{_client.Id} does not pass the calls of the paired PCs on.");
        if (!_isDisposed) _broker.RemovePc(_client, key);
        return Task.CompletedTask;
    }

    Task IMelodySystem.SetConditionAsync(string name, bool value, CancellationToken cancellationToken)
    {
        if (!_isDisposed) _manager.SetCondition(name, value, _client.Id);
        return Task.CompletedTask;
    }

    Task IMelodySystem.KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken)
    {
        if (_isDisposed) descriptor.Dispose();
        else _kept.Keep(_client.Id, _reservedNames, name, descriptor, _isDevelopment);
        return Task.CompletedTask;
    }

    Task<ServiceSettingsAnswer> IMelodySystem.ChangeSettingsAsync(ServiceSettingsRequest request, CancellationToken cancellationToken)
    {
        if (_isDisposed) throw CreateEnded();
        return _settings.ChangeOwnAsync(request, _client.Id, Process);
    }

    Task IMelodySystem.UseSettingsAsync(string? problem, CancellationToken cancellationToken)
    {
        if (_isDisposed) throw CreateEnded();
        _settings.UseOwn(_client.Id, Process, problem);
        return Task.CompletedTask;
    }

    private JsonRpcException CreateEnded() => new(JsonRpcErrorCodes.WrongState, $"This process of {_client.Id} has ended.");

    /// <summary>A call has failed, and the process does not get the reason.</summary>
    private void OnFailure(JsonRpcFailure failure)
    {
        if (failure.Exception is JsonRpcException exception)
        {
            // A message without an answer that System cannot read or must refuse. The process would wait for ever for its connection to another service. One of the SDK never sends such a message.
            if (_violation is not null) return;
            _violation = exception.Message;
            _ = _connection.CloseAsync(exception);
        }
        else if (!_hasReportedFailure)
        {
            // Only the first one: the process can repeat it as fast as it likes.
            _hasReportedFailure = true;
            Log.Error(failure.Exception, $"System has failed in a call of {_client.Id}, reference {failure.Reference}.");
        }
    }

    private async Task<string?> WaitForEndAsync()
    {
        string? violation;
        try
        {
            await _connection.Completion;
            violation = _violation;
        }
        catch (JsonRpcException exception)
        {
            // The first one: the socket was closed, as at the end of each process. Its exit status tells more.
            if (exception.Code == JsonRpcErrorCodes.Unavailable) return null;
            if (exception.Code is ServiceErrorCodes.Failed or ServiceErrorCodes.StartFailed) return exception.Message;
            violation = exception.Message;
        }
        return violation is null ? null : $"It has broken the rules of its connection to System: {violation}";
    }
}
