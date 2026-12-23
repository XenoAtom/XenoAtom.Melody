// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;

namespace Clock.Service;

[MelodyService("sample.clock", Start = ServiceStart.Boot)]
[SetsCondition("clock.synchronized")]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class ClockService(ServiceContext context, TimeProvider time, ISampleNetwork network) : IClock, IServiceStart
{
    private readonly Watched<ClockState> _state = new(new(TimeSpan.Zero, IsSynchronized: false));

    // The service is ready when this method returns.
    public Task StartAsync(CancellationToken cancellationToken)
    {
        context.RunInBackground(SynchronizeAsync);
        return Task.CompletedTask;
    }

    public Task<ClockState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public Task SetTimeAsync(DateTimeOffset now, CancellationToken cancellationToken) => SetAsync(now, isSynchronized: false, cancellationToken);

    public IAsyncEnumerable<ClockState> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    // The network may come late, go away and come back. Nothing waits for it.
    private async Task SynchronizeAsync(CancellationToken stopping)
    {
        await foreach (NetworkState state in network.WatchStateAsync(stopping))
        {
            if (state.IsOnline) await SetAsync(await network.AskTimeAsync(stopping), isSynchronized: true, stopping);
        }
    }

    private Task SetAsync(DateTimeOffset now, bool isSynchronized, CancellationToken cancellationToken)
    {
        _state.Value = new(now - time.GetUtcNow(), isSynchronized);
        context.Log.Info($"The time is {now}");
        return context.SetConditionAsync("clock.synchronized", isSynchronized, cancellationToken);
    }
}
