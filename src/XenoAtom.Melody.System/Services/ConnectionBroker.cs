// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Decides who may talk to whom, and connects both. A client creates the two ends of a connection and sends one of them. The broker checks what the image grants, starts the provider
/// when it does not run, and passes the end on. It never reads what goes over the connection.
/// </summary>
/// <remarks>
/// <para>Everything runs on the loop of <see cref="ServiceManager"/>.</para>
/// <para>
/// The broker keeps its copy of each end, because a socket only closes when all copies are closed: also one that is still on its way to a process that has just ended. So the end of a
/// provider would never reach its clients by itself, and the broker shuts their connections down.
/// </para>
/// </remarks>
internal sealed class ConnectionBroker : IDisposable
{
    /// <summary>How many connections can wait for one provider.</summary>
    internal const int MaxWaiting = 64;

    /// <summary>How many of them can be of one client, so that it does not take the places of all others.</summary>
    internal const int MaxWaitingOfClient = 16;

    /// <summary>How many connections one client can have. Each one is an open file of System.</summary>
    internal const int MaxConnectionsOfClient = 128;

    /// <summary>
    /// How long a provider that was asked to stop has for its open connections. It closes them itself and tells which calls it has begun, so that no other one fails.
    /// The manager kills it after the same time.
    /// </summary>
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(5);

    private const int MaxPcNameLength = 64;

    private static readonly string s_settings = JsonRpcContract<ISettings>.Info.Name;

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ServiceLoop _loop;
    private readonly ServiceSockets _sockets;
    private readonly TimeProvider _time;
    private readonly Dictionary<(string Contract, int Major), (Action<JsonRpcConnection> Serve, int MaxAttachments)> _own = [];

    // In the order in which they came, so the first calls are also the first that a provider gets.
    private readonly Dictionary<string, List<Connection>> _connections = [];
    private readonly Dictionary<JsonRpcConnection, BrokerClient> _served = [];

    // The providers that System prepares after each start, and whether their clients still wait for it.
    private readonly Dictionary<string, bool> _held = [];
    private bool _isDisposed;

    /// <summary>Creates the broker.</summary>
    /// <param name="manager">Knows who offers what, starts the providers, and tells when they come and go.</param>
    /// <param name="sockets">What can be done with a connection.</param>
    /// <param name="time">The clock. Its timers can fire on any thread.</param>
    internal ConnectionBroker(ServiceManager manager, ServiceSockets sockets, TimeProvider time)
    {
        _manager = manager;
        _loop = manager.Loop;
        _sockets = sockets;
        _time = time;
        manager.Ready += OnReady;
        manager.Down += OnDown;
    }

    /// <summary>The end that a client has sent. It is there until one of both sides has ended the connection.</summary>
    private sealed class Connection(BrokerClient client, string contract, int major, ServiceCaller caller, OwnedFd end)
    {
        internal BrokerClient Client => client;
        internal string Contract => contract;
        internal int Major => major;
        internal ServiceCaller Caller => caller;
        internal OwnedFd End => end;
        internal IDisposable? Watch { get; set; }

        /// <summary>Gets or sets the process that has it. Without one, it waits.</summary>
        internal IServiceProcess? Process { get; set; }

        internal bool IsWaiting => Process is null;

        /// <summary>Gets or sets whether the message with <see cref="End"/> has not left yet. Until then, the end stays open and counts for the client.</summary>
        internal bool IsPassing { get; set; }
    }

    /// <summary>Offers a contract of System itself, which is in <see cref="SystemContracts"/>.</summary>
    /// <typeparam name="T">The interface of the contract.</typeparam>
    /// <param name="service">The object that all clients share. Its methods run on the loop.</param>
    internal void Provide<T>(T service) where T : class
    {
        JsonRpcContractInfo contract = JsonRpcContract<T>.Info;
        _own.Add((contract.Name, contract.Version), (connection => connection.Serve(service), ServicePlatform.GetMaxAttachments(contract)));
    }

    /// <summary>Lets the clients of a provider wait after each of its starts until <see cref="ReleaseClients"/>. Only a client with <see cref="BrokerClient.PreparesProviders"/> reaches it before.</summary>
    /// <param name="provider">The id of the service.</param>
    internal void HoldClients(string provider) => _held.Add(provider, true);

    /// <summary>The process of a provider that runs now has everything that it needs, so its clients can reach it.</summary>
    /// <param name="provider">The id of the service.</param>
    internal void ReleaseClients(string provider)
    {
        _held[provider] = false;
        if (_manager.GetReadyProcess(provider) is { } process) OnReady(provider, process);
    }

    /// <summary>Connects a client with the one that offers a contract, now or as soon as it runs. A refusal goes to the client over the connection, with its reason.</summary>
    /// <param name="client">The client.</param>
    /// <param name="contract">The name of the contract. It can be any text.</param>
    /// <param name="major">Its major version. It can be any number.</param>
    /// <param name="end">The end for the provider. The broker owns it.</param>
    /// <param name="pc">The paired PC for which the client says that it opens the contract, or <see langword="null"/>. See <see cref="BrokerClient.RelaysPcs"/>.</param>
    /// <exception cref="JsonRpcException">The descriptor is not a connection, so nobody can be told over it.</exception>
    internal void Open(BrokerClient client, string contract, int major, OwnedFd end, RelayedPc? pc = null)
    {
        if (!_sockets.IsConnection(end))
        {
            end.Dispose();
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The descriptor for a new connection is not a SOCK_SEQPACKET socket.");
        }

        if (_isDisposed || client.ConnectionCount >= MaxConnectionsOfClient)
        {
            // Without a word, because that needs the open file a little longer.
            _sockets.Shutdown(end);
            end.Dispose();
            return;
        }

        string? provider = _manager.Plan.FindProvider(contract, major, out ProvidedContract? provided);
        if (client.GetCaller(contract, major, provided) is not { } caller)
            Refuse(client, end, JsonRpcErrorCodes.Denied, $"{client.Id} may not open this contract. Its class must ask for it, the image must grant it, and a service must offer it.");
        else if (provider is null)
            Refuse(client, end, JsonRpcErrorCodes.NotFound, "No service of this machine offers this contract in this version.");
        else if (provider == SystemContracts.Provider && contract == s_settings && client.RelaysPcs)
        {
            // All PCs come over the same service. Without this, one PC could answer its own question as if it was another one.
            if (IsValid(pc)) Serve(client, contract, major, caller with { Pc = pc }, end);
            else Refuse(client, end, JsonRpcErrorCodes.Denied, $"{client.Id} opens this contract for a PC, and has to say for which one.");
        }
        else if (provider == SystemContracts.Provider)
            Serve(client, contract, major, caller, end);
        else
            Connect(new Connection(client, contract, major, caller, end), provider);
    }

    /// <summary>Gets the contracts that somebody can open now, sorted by their name.</summary>
    internal ContractInfo[] ListContracts() =>
    [
        .. _manager.Plan.GetContracts().Where(offer => offer.Provider != SystemContracts.Provider || _own.ContainsKey((offer.Contract.Contract, offer.Contract.Version.Major)))
            .Select(static offer => new ContractInfo(offer.Contract.Contract, offer.Contract.Version.ToString(), offer.Provider, [.. offer.Contract.Permissions.Keys.Order(StringComparer.Ordinal)]))
            .OrderBy(static contract => contract.Name, StringComparer.Ordinal).ThenBy(static contract => contract.Version, StringComparer.Ordinal),
    ];

    /// <summary>
    /// Ends all connections of a client whose process has ended. The kernel has already done it for those whose other end was in the process. But a process can also hide this end, for example in a
    /// socket that System keeps for the service. The next process has the same id and begins with no connection, so a service could take all places of a provider in a few starts.
    /// </summary>
    /// <param name="client">The client. It opens nothing anymore.</param>
    internal void EndClient(BrokerClient client)
    {
        foreach (List<Connection> connections in _connections.Values) Shutdown(connections, connection => connection.Client == client);
        foreach ((JsonRpcConnection connection, BrokerClient owner) in _served.ToArray())
        {
            if (owner == client) _ = connection.CloseAsync();
        }
    }

    /// <summary>Raised when a paired PC has lost its access, with its key. Its connections to System have ended before that.</summary>
    internal event Action<string>? PcRemoved;

    /// <summary>Ends the connections of a paired PC to System, which knows for whom they are.</summary>
    /// <param name="client">The service that passes its calls on.</param>
    /// <param name="key">The key of the PC.</param>
    internal void RemovePc(BrokerClient client, string key)
    {
        foreach ((JsonRpcConnection connection, BrokerClient owner) in _served.ToArray())
        {
            if (owner == client && connection.State is ServiceCaller { Pc: { } pc } && pc.Key == key) _ = connection.CloseAsync();
        }
        PcRemoved?.Invoke(key);
    }

    /// <summary>Gets how many connections wait for a provider.</summary>
    internal int GetWaitingCount(string provider) => _connections.TryGetValue(provider, out List<Connection>? connections) ? connections.Count(static connection => connection.IsWaiting) : 0;

    /// <summary>Gets who is connected with whom, for the order in which the services stop.</summary>
    internal (string Client, string Provider)[] GetPairs() =>
        [.. _connections.SelectMany(static provider => provider.Value.Where(static connection => !connection.IsWaiting).Select(connection => (connection.Client.Id, provider.Key))).Distinct()];

    /// <summary>Ends all connections. Later ones are refused.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _manager.Ready -= OnReady;
        _manager.Down -= OnDown;
        foreach (List<Connection> connections in _connections.Values) Shutdown(connections, static _ => true);
        foreach (JsonRpcConnection connection in _served.Keys.ToArray()) _ = connection.CloseAsync();
    }

    private void Connect(Connection connection, string provider)
    {
        if (!_connections.TryGetValue(provider, out List<Connection>? connections)) _connections.Add(provider, connections = []);
        IServiceProcess? process = IsHeld(provider, connection.Client) ? null : _manager.GetReadyProcess(provider);
        if (process is null)
        {
            if (connections.Count(static other => other.IsWaiting) >= MaxWaiting || connections.Count(other => other.IsWaiting && other.Client == connection.Client) >= MaxWaitingOfClient)
            {
                Refuse(connection.Client, connection.End, JsonRpcErrorCodes.Exhausted, $"Too many connections wait for {provider}.");
                return;
            }
            if (_manager.Request(provider, StartReason.Demand, connection.Client.Id) is { } refusal)
            {
                Refuse(connection.Client, connection.End, JsonRpcErrorCodes.Unavailable, refusal);
                return;
            }
        }

        try
        {
            // A client that ends while it waits also takes back its one-way calls. Nobody promises that they run.
            connection.Watch = _sockets.Watch(_loop, connection.End, () => Forget(connections, connection));
        }
        catch
        {
            connection.End.Dispose();
            throw;
        }
        connections.Add(connection);
        connection.Client.ConnectionCount++;
        if (process is not null) Pass(connections, connection, process);
    }

    private void OnReady(string provider, IServiceProcess process)
    {
        if (!_connections.TryGetValue(provider, out List<Connection>? connections)) return;
        foreach (Connection connection in connections.Where(connection => connection.IsWaiting && !IsHeld(provider, connection.Client)).ToArray()) Pass(connections, connection, process);
    }

    private bool IsHeld(string provider, BrokerClient client) => !client.PreparesProviders && _held.GetValueOrDefault(provider);

    /// <summary>The provider has ended, was asked to stop, does not answer, or could not start.</summary>
    private void OnDown(string provider, string reason)
    {
        if (_held.ContainsKey(provider)) _held[provider] = true;
        if (!_connections.TryGetValue(provider, out List<Connection>? connections)) return;
        foreach (Connection connection in connections.Where(static connection => connection.IsWaiting).ToArray()) Refuse(connections, connection, reason);

        // Nothing can come from a process that hangs, so the calls to it fail now.
        if (_manager.IsHanging(provider)) Shutdown(connections, static _ => true);
        else foreach (IServiceProcess process in connections.Select(static connection => connection.Process!).Distinct().ToArray()) _ = ShutdownAsync(connections, process);
    }

    /// <summary>Ends the connections of a process as soon as it has ended, or when it takes too long.</summary>
    private async Task ShutdownAsync(List<Connection> connections, IServiceProcess process)
    {
        if (!process.Ended.IsCompleted)
        {
            using var hasEnded = new CancellationTokenSource();
            await Task.WhenAny(process.Ended, Task.Delay(s_stopTimeout, _time, hasEnded.Token));
            await hasEnded.CancelAsync();
        }
        Shutdown(connections, connection => connection.Process == process);
    }

    /// <summary>Without a word: the client knows which of its calls can go to the next process.</summary>
    private void Shutdown(List<Connection> connections, Func<Connection, bool> filter)
    {
        foreach (Connection connection in connections.Where(filter).ToArray())
        {
            _sockets.Shutdown(connection.End);
            Forget(connections, connection);
        }
    }

    private void Pass(List<Connection> connections, Connection connection, IServiceProcess process)
    {
        connection.Process = process;
        _ = PassAsync(connections, connection, process.Control);
    }

    private async Task PassAsync(List<Connection> connections, Connection connection, IMelodyProcess process)
    {
        bool isAccepted = true;
        connection.IsPassing = true;
        try
        {
            await process.AcceptAsync(connection.Contract, connection.Major, connection.Caller, connection.End, CancellationToken.None);
        }
        catch (Exception)
        {
            // The process has just ended, or it reads nothing and too much waits for it. The manager finds out about both, but the client should not wait for that.
            isAccepted = false;
        }

        connection.IsPassing = false;
        if (!connections.Contains(connection)) Close(connection);
        else if (!isAccepted) Refuse(connections, connection, "The service does not take new connections.");
    }

    /// <summary>The connection has ended.</summary>
    private static void Forget(List<Connection> connections, Connection connection)
    {
        Remove(connections, connection);

        // A message cannot leave without its descriptor, and the provider would lose its connection to System. PassAsync closes it then.
        if (!connection.IsPassing) Close(connection);
    }

    private static void Remove(List<Connection> connections, Connection connection)
    {
        connections.Remove(connection);
        connection.Watch!.Dispose();
    }

    private static void Close(Connection connection)
    {
        connection.End.Dispose();
        connection.Client.ConnectionCount--;
    }

    private void Refuse(List<Connection> connections, Connection connection, string reason)
    {
        Remove(connections, connection);
        connection.Client.ConnectionCount--;
        Refuse(connection.Client, connection.End, JsonRpcErrorCodes.Unavailable, reason);
    }

    private static bool IsValid(RelayedPc? pc) => pc is { Key: { } key, Name: { Length: > 0 and <= MaxPcNameLength } name } && PublicKeyHash.IsValid(key) && !name.Any(char.IsControl);

    /// <summary>System is the provider.</summary>
    private void Serve(BrokerClient client, string contract, int major, ServiceCaller caller, OwnedFd end)
    {
        if (!_own.TryGetValue((contract, major), out (Action<JsonRpcConnection> Serve, int MaxAttachments) own))
        {
            Refuse(client, end, JsonRpcErrorCodes.NotFound, "System does not offer this contract yet.");
            return;
        }

        var connection = new JsonRpcConnection(_sockets.CreateTransport(GetShare(client), end, own.MaxAttachments), new JsonRpcOptions
        {
            Context = _loop,
            State = caller,
            Authorize = static authorization => ((ServiceCaller)authorization.Connection.State!).HasPermission(authorization.Permission),
            IsTracingEnabled = false,
            MaxCalls = 32,
            MaxStreams = 8,
            MaxQueuedBytes = ServicePlatform.MaxQueuedBytes,
        });
        own.Serve(connection);
        _served.Add(connection, client);
        client.ConnectionCount++;
        _ = ForgetAfterEndAsync(client, connection);
        connection.Start();
    }

    private void Refuse(BrokerClient client, OwnedFd end, int code, string reason)
    {
        IJsonRpcTransport transport;
        try
        {
            transport = _sockets.CreateTransport(GetShare(client), end, maxAttachments: 0);
        }
        catch (Exception exception)
        {
            // The client sees the end without the reason. The others that wait for the same provider must still get theirs.
            Log.Warn($"{client.Id} cannot be told why it has no connection ({reason}): {exception.Message}");
            return;
        }

        // It counts until the client has read the reason, which can take a second. Otherwise a client that does not read could use up the open files of System.
        client.ConnectionCount++;
        _ = RefuseAsync(client, new JsonRpcConnection(transport, new JsonRpcOptions { Context = _loop, IsTracingEnabled = false }), new JsonRpcException(code, reason));
    }

    private LoopShare GetShare(BrokerClient client) => client.Share ??= new LoopShare(_loop);

    private static async Task RefuseAsync(BrokerClient client, JsonRpcConnection connection, JsonRpcException reason)
    {
        await connection.CloseAsync(reason);
        client.ConnectionCount--;
    }

    private async Task ForgetAfterEndAsync(BrokerClient client, JsonRpcConnection connection)
    {
        try
        {
            await connection.Completion;
        }
        catch (JsonRpcException)
        {
            // How a client ends is its own matter.
        }
        _served.Remove(connection);
        client.ConnectionCount--;
    }
}
