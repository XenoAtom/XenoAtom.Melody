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

    internal void Change(bool isOnline, params string[] timeServers) => _state.Value = new(isOnline, [], [], timeServers);

    public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public async IAsyncEnumerable<NetworkState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (IsBroken) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The network is broken.");
        await foreach (NetworkState state in _state.WatchAsync(cancellationToken)) yield return state;
    }
}
