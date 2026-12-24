// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;
using XenoAtom.Melody.Services;

namespace Clock.Tests;

/// <summary>A network that the tests switch on and off.</summary>
internal sealed class FakeNetwork : ISampleNetwork
{
    private readonly Watched<NetworkState> _state = new(new(IsOnline: false));

    internal static DateTimeOffset Time { get; } = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Gets whether a service has asked for the state.</summary>
    internal bool IsUsed { get; private set; }

    internal void GoOnline() => _state.Value = new(IsOnline: true);

    internal void GoOffline() => _state.Value = new(IsOnline: false);

    public IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken)
    {
        IsUsed = true;
        return _state.WatchAsync(cancellationToken);
    }

    public Task<DateTimeOffset> AskTimeAsync(CancellationToken cancellationToken) => Task.FromResult(Time);
}
