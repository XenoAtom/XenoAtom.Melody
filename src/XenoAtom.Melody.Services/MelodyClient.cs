// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Opens the contracts of other services. A service gets its contracts as parameters of its constructor, so it needs this class only for <see cref="BeginGroup"/>.
/// </summary>
public sealed class MelodyClient
{
    private readonly ServiceHost _host;
    private readonly HashSet<string> _contracts;
    private readonly Lock _gate = new();
    private readonly Dictionary<JsonRpcContractInfo, ContractConnection> _connections = [];
    private bool _isClosed;

    internal MelodyClient(ServiceHost host, string[] contracts)
    {
        _host = host;
        _contracts = [.. contracts];
    }

    /// <summary>
    /// Gets a client for a contract. This does not wait and connects nothing: the first call does. When the other service starts again, the client uses its new process.
    /// </summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <returns>The client. Any thread can use it, and it needs no <c>Dispose</c>.</returns>
    /// <exception cref="InvalidOperationException">The service may not call the contract, because it is not in its constructor, or the machine does not have it.</exception>
    public T Open<T>() where T : class
    {
        JsonRpcContractInfo<T> contract = JsonRpcContract<T>.Info;
        if (!_contracts.Contains(GetWireName(contract))) throw new InvalidOperationException(_host.Platform.DescribeMissing(_host.Service.Id, typeof(T), contract));
        return contract.CreateClient(GetConnection(contract));
    }

    /// <summary>Gets a client as <see cref="Open"/> does, for a contract that the machine may not have.</summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <returns>The client, or <see langword="null"/> if no service of the machine offers the contract.</returns>
    public T? OpenIfAvailable<T>() where T : class => _contracts.Contains(GetWireName(JsonRpcContract<T>.Info)) ? Open<T>() : null;

    /// <summary>
    /// Opens a contract without its interface, for a service that passes the calls of others on. It gives the messages as they are. System decides whether the service may open the contract, usually
    /// with <see cref="UseAllContractsAttribute"/>. A refusal arrives as the last message, as every end of a connection with a reason.
    /// </summary>
    /// <param name="contract">The name of the contract, such as <c>melody.time</c>.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="cancellationToken">Stops to wait for System.</param>
    /// <returns>The connection. It is receiving on the <see cref="ServiceContext.Loop"/>, any thread can send, and a message can have as many descriptors as the kernel allows. The caller disposes it.</returns>
    public async Task<IJsonRpcTransport> OpenTransportAsync(string contract, int version, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        (IJsonRpcTransport own, OwnedFd other) = _host.Platform.CreatePair(_host.Loop, UnixSocket.MaxRightsFds);
        using (other)
        {
            try
            {
                await _host.System.OpenAsync(contract, version, other, cancellationToken).ConfigureAwait(false);
                return own;
            }
            catch
            {
                await own.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Begins a group: the calls until its <c>Dispose</c> leave together, in one message for each service. See <see cref="JsonRpcGroup"/>.
    /// </summary>
    /// <returns>The group, for a <c>using</c>. No <c>await</c> can be inside.</returns>
    public JsonRpcGroup BeginGroup() => JsonRpcGroup.Begin();

    /// <summary>Gets the name of a contract as in the names of its methods, which contain the major version when it is not 1.</summary>
    internal static string GetWireName(string contract, int version) => version == 1 ? contract : $"{contract}.v{version}";

    internal static string GetWireName(JsonRpcContractInfo contract) => GetWireName(contract.Name, contract.Version);

    /// <summary>Closes all connections. Later calls fail.</summary>
    internal async Task CloseAsync()
    {
        ContractConnection[] connections;
        lock (_gate)
        {
            _isClosed = true;
            connections = [.. _connections.Values];
        }

        // All at the same time: a side that does not read holds its connection for up to one second.
        await Task.WhenAll(connections.Select(static connection => connection.CloseAsync().AsTask()));
    }

    private ContractConnection GetConnection(JsonRpcContractInfo contract)
    {
        lock (_gate)
        {
            if (_connections.TryGetValue(contract, out ContractConnection? connection)) return connection;
            connection = new ContractConnection(contract, _host.OpenAsync, _host.CreateClientOptions(), _host.Platform, _host.Loop);
            if (_isClosed) _ = connection.CloseAsync();
            _connections.Add(contract, connection);
            return connection;
        }
    }
}
