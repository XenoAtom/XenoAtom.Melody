// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class MelodyClientTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Close_DoesNotWaitForOneServiceAfterTheOther()
    {
        ServiceLoop loop = ServiceLoop.Start("client");
        var platform = new StuckPlatform();
        var host = new ServiceHost(MelodyServiceInfo<CounterService>.Info, loop, new StuckTransport(), platform);
        var client = new MelodyClient(host, new StartInfo("test.counter", "1.0.0", IsDevelopment: false, StateDirectory: null, ["test.store", "test.names.v2"], []));
        Task[] calls = [client.Open<IStore>().ReadAsync(), client.Open<INames>().GetAsync()];
        Assert.HasCount(2, platform.Transports);

        // Each connection waits for one second until the other side reads. The time stands still here.
        Task closed = client.CloseAsync();
        await Task.WhenAll(platform.Transports.Select(static transport => transport.Sending)).WaitAsync(s_timeout);
        Assert.IsFalse(closed.IsCompleted);

        platform.Time.Advance(TimeSpan.FromSeconds(1));
        await closed.WaitAsync(s_timeout);
        foreach (Task call in calls) await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout));
        loop.Stop();
        await loop.Ended.WaitAsync(s_timeout);
    }

    private sealed class StuckPlatform : ServicePlatform
    {
        internal FakeTimeProvider Time { get; } = new();

        internal List<StuckTransport> Transports { get; } = [];

        internal override TimeProvider GetTime(ServiceLoop loop) => Time;

        internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd connection, int maxAttachments) => throw new NotSupportedException();

        internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments)
        {
            var transport = new StuckTransport();
            Transports.Add(transport);
            return (transport, OwnedFd.CreateForTesting(1000, static _ => 0));
        }

        internal override void Report(string service, LogLevel level, string message, Exception? exception = null)
        {
        }
    }

    /// <summary>A connection whose other side never reads.</summary>
    private sealed class StuckTransport : IJsonRpcTransport
    {
        private readonly TaskCompletionSource _sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<JsonRpcMessage?> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Sending => _sending.Task;

        public int MaxAttachments => 1;

        public ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken)
        {
            _sending.TrySetResult();
            return new ValueTask(_closed.Task);
        }

        public ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken) => new(_closed.Task);

        public ValueTask DisposeAsync()
        {
            _closed.TrySetResult(null);
            return ValueTask.CompletedTask;
        }
    }
}
