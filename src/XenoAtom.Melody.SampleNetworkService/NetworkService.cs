// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;

namespace XenoAtom.Melody.SampleNetworkService;

/// <summary>A network that is always there, and whose time is the one of the machine.</summary>
[MelodyService("sample.network")]
internal sealed class NetworkService(TimeProvider time) : ISampleNetwork
{
    private readonly Watched<NetworkState> _state = new(new(IsOnline: true));

    public IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    public Task<DateTimeOffset> AskTimeAsync(CancellationToken cancellationToken) => Task.FromResult(time.GetUtcNow());
}
