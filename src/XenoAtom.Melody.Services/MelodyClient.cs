// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Hosting;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Opens the contracts of other services. An app gets it from <see cref="ConnectAsync"/>. A service gets its contracts as parameters of its constructor, so it needs this class only for
/// <see cref="BeginGroup"/>.
/// </summary>
/// <example>
/// The program of an app:
/// <code>
/// [assembly: MelodyApp("sample.hello")]
///
/// await using MelodyClient melody = await MelodyClient.ConnectAsync();
/// IClock clock = melody.Open&lt;IClock&gt;();
/// Console.WriteLine(await clock.GetStateAsync());
/// </code>
/// </example>
public sealed class MelodyClient : IAsyncDisposable
{
    /// <summary>The time for an app to end by itself after System is gone.</summary>
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(2);

    private static int s_isConnected;

    private readonly ProcessHost _host;
    private readonly StartInfo _info;
    private readonly HashSet<string> _contracts;
    private readonly Lock _gate = new();
    private readonly Dictionary<JsonRpcContractInfo, ContractConnection> _connections = [];
    private bool _isClosed;

    internal MelodyClient(ProcessHost host, StartInfo info)
    {
        _host = host;
        _info = info;
        _contracts = [.. info.Contracts];
    }

    /// <summary>
    /// Gets a token that is cancelled when System wants the program to end. An app then has 5 seconds before its process is killed. The <see cref="OperationCanceledException"/> of the token can
    /// leave <c>Main</c>: this is a normal end.
    /// </summary>
    public CancellationToken Stopping => _host.Stopping;

    /// <summary>Gets the path of the private directory of the service or of the app. The directory exists, and its files stay over restarts and updates.</summary>
    /// <exception cref="InvalidOperationException">It has no <see cref="UseStateDirectoryAttribute"/>.</exception>
    public string StateDirectory => _info.StateDirectory ?? throw new InvalidOperationException($"'{_info.Id}' has no state directory. Add the attribute [UseStateDirectory].");

    /// <summary>
    /// Connects an app with System, which has started its process. The app is ready with this call, so it comes first in <c>Main</c>. A thread of its own then answers System, and what the app writes to
    /// the <see cref="Console"/> goes to the log.
    /// </summary>
    /// <returns>The client. Dispose it at the end of the program.</returns>
    /// <exception cref="InvalidOperationException">The program was not started by System, or is already connected.</exception>
    /// <remarks>The process of a service calls <see cref="MelodyHost.RunAsync"/> instead. In a test, the test machine gives such a client.</remarks>
    public static async Task<MelodyClient> ConnectAsync()
    {
        if (Interlocked.Exchange(ref s_isConnected, 1) != 0) throw new InvalidOperationException("The app is already connected. It has one MelodyClient.");
        OwnedFd socket = MelodyHost.TakeControlSocket()
            ?? throw new InvalidOperationException("This program is an app of Melody. It does not run on its own: System starts it on a machine. To try it here, run its tests with 'dotnet test'.");

        SystemLog.Start(Console.Out, service: LogServiceWriter.FromEnvironment());
        Logger console = LogManager.GetLogger("console");
        Console.SetOut(new LineWriter(line => console.Info(line)));
        Console.SetError(new LineWriter(line => console.Warn(line)));
        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            Console.Out.Flush();
            Console.Error.Flush();
            SystemLog.Stop(TimeSpan.FromSeconds(1));
        };
        ServiceLoop loop = ServiceLoop.Start("melody");
        var platform = new MachinePlatform();
        var host = new AppHost(loop, platform.CreateTransport(loop, socket, UnixSocket.MaxRightsFds), platform);
        MelodyClient client = await host.ConnectAsync().ConfigureAwait(false);
        _ = ExitWithSystemAsync(host.Ended);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Most apps just wait with the token of Stopping until their end. That is no crash.
            if (e.ExceptionObject is OperationCanceledException && host.IsStopWanted) Environment.Exit(0);
        };
        return client;
    }

    /// <summary>
    /// Gets a client for a contract. This does not wait and connects nothing: the first call does. When the other service starts again, the client uses its new process.
    /// </summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <returns>The client. Any thread can use it, and it needs no <c>Dispose</c>.</returns>
    /// <exception cref="InvalidOperationException">The machine does not have the contract, or a service opens one that is not in its constructor.</exception>
    public T Open<T>() where T : class
    {
        JsonRpcContractInfo<T> contract = JsonRpcContract<T>.Info;
        if (!_contracts.Contains(GetWireName(contract))) throw new InvalidOperationException(_host.DescribeMissing(typeof(T), contract));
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
    public Task<IJsonRpcTransport> OpenTransportAsync(string contract, int version, CancellationToken cancellationToken = default) =>
        OpenTransportAsync(contract, version, pc: null, cancellationToken);

    /// <summary>
    /// Opens a contract as <see cref="OpenTransportAsync(string, int, CancellationToken)"/> does, for a paired PC. System believes this only <c>melody.devlink</c>, which has checked the key of the PC. It uses it
    /// for <c>melody.settings</c>, where a question of one PC needs the answer of another one.
    /// </summary>
    /// <param name="contract">The name of the contract, such as <c>melody.settings</c>.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="pc">The PC whose calls the service passes on, or <see langword="null"/> when they are its own.</param>
    /// <param name="cancellationToken">Stops to wait for System.</param>
    /// <returns>The connection, as the one of <see cref="OpenTransportAsync(string, int, CancellationToken)"/>.</returns>
    public async Task<IJsonRpcTransport> OpenTransportAsync(string contract, int version, RelayedPc? pc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        (IJsonRpcTransport own, OwnedFd other) = _host.Platform.CreatePair(_host.Loop, UnixSocket.MaxRightsFds);
        using (other)
        {
            try
            {
                await (pc is null ? _host.System.OpenAsync(contract, version, other, cancellationToken) : _host.System.OpenForPcAsync(contract, version, pc, other, cancellationToken)).ConfigureAwait(false);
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
    /// Tells System that a paired PC has lost its access. System ends what is left of its connections, and nobody can allow what it has asked for any more. System listens only to <c>melody.devlink</c>.
    /// </summary>
    /// <param name="key">The key of the PC, as in <see cref="RelayedPc.Key"/>.</param>
    /// <param name="cancellationToken">Stops to wait for System.</param>
    /// <returns>A task that ends when System has done it.</returns>
    /// <exception cref="JsonRpcException">Another service has called it (<see cref="JsonRpcErrorCodes.Denied"/>), or an earlier version of System does not know this.</exception>
    public Task RemovePcAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return _host.System.RemovePcAsync(key, cancellationToken);
    }

    /// <summary>
    /// Begins a group: the calls until its <c>Dispose</c> leave together, in one message for each service. See <see cref="JsonRpcGroup"/>.
    /// </summary>
    /// <returns>The group, for a <c>using</c>. No <c>await</c> can be inside.</returns>
    public JsonRpcGroup BeginGroup() => JsonRpcGroup.Begin();

    /// <summary>Closes the connections of an app. Its process has to end then. In a service it does nothing, because the connections end with the service.</summary>
    /// <returns>A task that ends when the connections are closed.</returns>
    public ValueTask DisposeAsync() => _host.DisposeClientAsync();

    /// <summary>Ends an app that goes on without System: nobody would stop it anymore.</summary>
    private static async Task ExitWithSystemAsync(Task<Exception?> ended)
    {
        if (await ended.ConfigureAwait(false) is null) return;
        await Task.Delay(s_endTimeout).ConfigureAwait(false);
        Environment.Exit(1);
    }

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
