// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>A network that the tests change.</summary>
internal sealed class FakeNetwork : INetwork
{
    private readonly Watched<NetworkState> _state = new(new(false, [], [], []));

    /// <summary>Gets or sets whether its service fails.</summary>
    internal bool IsBroken { get; set; }

    /// <summary>Gets the last state.</summary>
    internal NetworkState State => _state.Value;

    internal void Change(bool isOnline, params string[] timeServers) => _state.Value = new(isOnline, [], [], timeServers);

    public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public async IAsyncEnumerable<NetworkState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (IsBroken) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The network is broken.");
        await foreach (NetworkState state in _state.WatchAsync(cancellationToken)) yield return state;
    }
}

/// <summary>The network of one process of the service. It knows what the service has seen of it, because a change comes through other threads.</summary>
internal sealed class SeenNetwork(INetwork network) : INetwork
{
    private volatile NetworkState? _lastState;

    /// <summary>Gets the last state that the service has dealt with.</summary>
    internal NetworkState? LastState => _lastState;

    public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => network.GetStateAsync(cancellationToken);

    public async IAsyncEnumerable<NetworkState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (NetworkState state in network.WatchStateAsync(cancellationToken))
        {
            yield return state;
            _lastState = state; // The service asks for the next one.
        }
    }
}
