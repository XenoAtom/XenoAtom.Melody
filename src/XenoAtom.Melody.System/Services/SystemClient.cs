// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Opens contracts for System itself. It goes through the broker as every client, so it also waits for a service that starts.</summary>
/// <remarks>Everything runs on the loop of the manager.</remarks>
/// <param name="manager">Has the loop.</param>
/// <param name="broker">Connects System with the services.</param>
/// <param name="sockets">Creates the connections.</param>
/// <param name="time">The clock.</param>
/// <param name="preparesProviders">Whether it reaches a service before its other clients. See <see cref="ConnectionBroker.HoldClients"/>.</param>
internal sealed class SystemClient(ServiceManager manager, ConnectionBroker broker, ServiceSockets sockets, TimeProvider time, bool preparesProviders = false)
{
    private readonly BrokerClient _client = new(SystemContracts.Provider, 0, null) { PreparesProviders = preparesProviders };

    /// <summary>Opens a contract.</summary>
    /// <typeparam name="T">The interface of the contract.</typeparam>
    /// <returns>The connection. When nobody offers the contract, or the service cannot start, its calls fail with the reason. The caller closes it.</returns>
    /// <exception cref="LinuxException">The kernel has no socket for it.</exception>
    internal JsonRpcConnection Open<T>() where T : class
    {
        JsonRpcContractInfo contract = JsonRpcContract<T>.Info;
        (IJsonRpcTransport own, OwnedFd other) = sockets.CreatePair(manager.Loop, ServicePlatform.GetMaxAttachments(contract));
        var connection = new JsonRpcConnection(own, new JsonRpcOptions { Context = manager.Loop, IsTracingEnabled = false, TimeProvider = time });
        connection.Start();
        broker.Open(_client, contract.Name, contract.Version, other);
        return connection;
    }
}
