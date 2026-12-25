// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>The side of System, for a service behind a real socket.</summary>
internal class TestSystem : IMelodySystem, IAsyncDisposable
{
    private readonly ServiceLoop _loop = ServiceLoop.Start("system");
    private readonly JsonRpcConnection _control;
    private readonly List<JsonRpcConnection> _connections = [];
    private readonly Dictionary<string, (Action<JsonRpcConnection> Serve, int MaxAttachments)> _provided = [];
    private readonly MachinePlatform _platform = new();
    private OwnedFd? _other;

    internal TestSystem()
    {
        (OwnedFd own, _other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        _control = new JsonRpcConnection(new PacketTransport(_loop, own, maxAttachments: 16), new JsonRpcOptions { Context = _loop });
        _control.Serve<IMelodySystem>(this);
        Process = _control.GetClient<IMelodyProcess>();
        _control.Start();
    }

    /// <summary>Gets the process of the service.</summary>
    internal IMelodyProcess Process { get; }

    /// <summary>Gets a task that ends with the connection. It fails with the reason of the other side.</summary>
    internal Task Completion => _control.Completion;

    /// <summary>Gets or sets why no contract can be opened.</summary>
    internal JsonRpcException? Refusal { get; set; }

    internal List<string> Conditions { get; } = [];

    internal Dictionary<string, OwnedFd> Kept { get; } = [];

    /// <summary>Gets the contracts that the service can open.</summary>
    internal string[] Contracts => [.. _provided.Keys];

    /// <summary>Gets the socket for the service. The caller owns it.</summary>
    internal OwnedFd TakeOther() => Interlocked.Exchange(ref _other, null) ?? throw new InvalidOperationException("The service already has it.");

    /// <summary>Offers a contract to the service.</summary>
    internal void Provide<T>(string contract, T service, int maxAttachments = 0) where T : class => _provided.Add(contract, (connection => connection.Serve(service), maxAttachments));

    /// <summary>Creates a client and the socket for the service.</summary>
    internal (T Client, OwnedFd Other) CreateClient<T>(int maxAttachments = 0) where T : class
    {
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        var connection = new JsonRpcConnection(new PacketTransport(_loop, own, maxAttachments), new JsonRpcOptions { OpenObject = end => _platform.OpenObject(_loop, end) });
        lock (_connections) _connections.Add(connection);
        connection.Start();
        return (connection.GetClient<T>(), other);
    }

    internal T Connect<T>(string contract, int maxAttachments = 0) where T : class
    {
        (T client, OwnedFd other) = CreateClient<T>(maxAttachments);
        _ = AcceptAsync(contract, JsonRpcContract<T>.Info.Version, other);
        return client;
    }

    internal async Task AcceptAsync(string contract, int version, OwnedFd connection, uint user = 1000)
    {
        using (connection) await Process.AcceptAsync(contract, version, new ServiceCaller("sample.app", user, ["test.counter/reset"]), connection, default);
    }

    public Task OpenForPcAsync(string contract, int version, RelayedPc pc, OwnedFd connection, CancellationToken cancellationToken) => OpenAsync(contract, version, connection, cancellationToken);

    public async Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken)
    {
        (Action<JsonRpcConnection> serve, int maxAttachments) = _provided[contract];
        var service = new JsonRpcConnection(new PacketTransport(_loop, connection, maxAttachments), new JsonRpcOptions { Context = _loop, CreateObjectPair = () => _platform.CreateObjectPair(new LoopShare(_loop)) });
        lock (_connections) _connections.Add(service);
        if (Refusal is not null)
        {
            await service.CloseAsync(Refusal);
            return;
        }
        serve(service);
        service.Start();
    }

    public Task RemovePcAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken)
    {
        Conditions.Add($"{name} {value}");
        return Task.CompletedTask;
    }

    public Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken)
    {
        if (Kept.Remove(name, out OwnedFd? previous)) previous.Dispose();
        Kept.Add(name, descriptor);
        return Task.CompletedTask;
    }

    /// <summary>Gets the changes that the service has made in its own settings.</summary>
    internal List<ServiceSettingsRequest> Changes { get; } = [];

    /// <summary>Gets or sets what System says to them.</summary>
    internal Func<ServiceSettingsRequest, Task<ServiceSettingsAnswer>> OnChangeSettings { get; set; } = static _ => Task.FromResult(new ServiceSettingsAnswer([]));

    /// <summary>Gets what the service has said about the values that it had to use.</summary>
    internal List<string?> Used { get; } = [];

    /// <summary>Gets or sets what System says to that.</summary>
    internal Func<Task> OnUseSettings { get; set; } = static () => Task.CompletedTask;

    public Task<ServiceSettingsAnswer> ChangeSettingsAsync(ServiceSettingsRequest request, CancellationToken cancellationToken)
    {
        Changes.Add(request);
        return OnChangeSettings(request);
    }

    public Task UseSettingsAsync(string? problem, CancellationToken cancellationToken)
    {
        Used.Add(problem);
        return OnUseSettings();
    }

    internal Task CloseAsync() => _control.CloseAsync().AsTask();

    public virtual async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _other?.Dispose();
        JsonRpcConnection[] connections;
        lock (_connections) connections = [.. _connections];
        foreach (JsonRpcConnection connection in connections) await connection.CloseAsync();
        foreach (OwnedFd descriptor in Kept.Values) descriptor.Dispose();
        _loop.Stop();
        await _loop.Ended;
    }
}
