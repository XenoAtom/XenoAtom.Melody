// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;

namespace Clock.Service;

[MelodyService("sample.clock", Start = ServiceStart.Boot)]
[SetsCondition("clock.synchronized")]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class ClockService(ClockSettings settings, ServiceContext context, TimeProvider time, ISampleNetwork network) : IClock, IClock2, IServiceStart
{
    // The state of the newest version. The one of the old version is made from it.
    private readonly Watched<ClockState2> _state = new(new(TimeSpan.Zero, Source: "machine"));

    // The service is ready when this method returns.
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings.UseNetwork) context.RunInBackground(SynchronizeAsync);
        return Task.CompletedTask;
    }

    public Task<ClockState2> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    // The same in both versions, so one method is enough.
    public Task SetTimeAsync(DateTimeOffset now, CancellationToken cancellationToken) => SetAsync(now, "hand", cancellationToken);

    public IAsyncEnumerable<ClockState2> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    Task<ClockState> IClock.GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(ToVersion1(_state.Value));

    IAsyncEnumerable<ClockState> IClock.WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken).Select(ToVersion1);

    private static ClockState ToVersion1(ClockState2 state) => new(state.Offset, IsSynchronized: state.Source == "network");

    // The network may come late, go away and come back. Nothing waits for it.
    private async Task SynchronizeAsync(CancellationToken stopping)
    {
        await foreach (NetworkState state in network.WatchStateAsync(stopping))
        {
            if (state.IsOnline) await SetAsync(await network.AskTimeAsync(stopping), "network", stopping);
        }
    }

    private Task SetAsync(DateTimeOffset now, string source, CancellationToken cancellationToken)
    {
        _state.Value = new(now - time.GetUtcNow(), source);
        context.Log.Info($"The time is {now}");
        return context.SetConditionAsync("clock.synchronized", source == "network", cancellationToken);
    }
}
