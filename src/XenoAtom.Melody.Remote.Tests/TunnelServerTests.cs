// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The end of a tunnel in the cases that do not happen with a good network, with real WebSockets and sockets.</summary>
[TestClass]
public sealed class TunnelServerTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task ASlowPC_GetsEverything_AlsoAfterTheEndOfTheService()
    {
        await using Tunnel tunnel = await Tunnel.OpenAsync();
        byte[] last = new byte[500_000];
        Random.Shared.NextBytes(last);
        Task sending = SendAsync();

        // Longer than a service has after the end of a PC.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.IsFalse(tunnel.Completion.IsCompleted);
        CollectionAssert.AreEqual(last, await tunnel.ReadToEndAsync());
        Assert.AreEqual(WebSocketCloseStatus.NormalClosure, tunnel.Pc.CloseStatus);
        await sending;

        // The PC can still send before it sees the end.
        await tunnel.Pc.SendAsync(new byte[10], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        await tunnel.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await tunnel.Completion.WaitAsync(s_timeout);

        async Task SendAsync()
        {
            for (int sent = 0; sent < last.Length;) sent += await tunnel.Service.SendAsync(last.AsMemory(sent));
            tunnel.Service.Dispose();
        }
    }

    [TestMethod]
    [DataRow("melody.devlink stops")]
    [DataRow("the PC has gone")]
    [DataRow("the PC closes")]
    public async Task ASideThatDoesNotRead_DoesNotHoldBackTheEnd(string reason)
    {
        await using Tunnel tunnel = await Tunnel.OpenAsync();

        // Both sides send until nobody takes more.
        using var stopped = new CancellationTokenSource();
        Task filling = FillAsync(tunnel.Service, stopped.Token), fromPc = tunnel.Pc.SendAsync(new byte[TunnelServer.BufferLength], WebSocketMessageType.Binary, endOfMessage: true, stopped.Token);
        await filling;
        await fromPc.WaitAsync(s_timeout);
        Assert.IsFalse(tunnel.Completion.IsCompleted);
        if (reason == "melody.devlink stops") await tunnel.Stopping.CancelAsync();
        else if (reason == "the PC has gone") await tunnel.Gone.CancelAsync();
        else await tunnel.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await tunnel.Completion.WaitAsync(s_timeout);
        await AssertEndedAsync(tunnel.Service);

        static async Task FillAsync(Socket service, CancellationToken cancellationToken)
        {
            service.SendBufferSize = 10_000;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                while (true)
                {
                    limit.CancelAfter(200);
                    await service.SendAsync(new byte[10_000].AsMemory(), limit.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [TestMethod]
    [DataRow("nothing")]
    [DataRow("bytes")]
    [DataRow("something new")]
    [DataRow("no service")]
    [DataRow("too much")]
    public async Task ThePC_HasToSayWhatItWants(string first)
    {
        await using var tunnel = new Tunnel(TimeSpan.FromSeconds(0.5), static () => throw new AssertFailedException("System was asked."));
        Task sending = first switch
        {
            "nothing" => Task.CompletedTask,
            "bytes" => tunnel.Pc.SendAsync("""{"kind":"hotReload","service":"a"}"""u8.ToArray(), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None),
            "no service" => tunnel.Pc.SendAsync("""{"kind":"hotReload"}"""u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None),
            "something new" => tunnel.Pc.SendAsync("""{"kind":"somethingNew","service":"a"}"""u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None),
            _ => tunnel.Pc.SendAsync(Encoding.ASCII.GetBytes(new string(' ', TunnelServer.BufferLength + 1)), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None),
        };
        if (first != "nothing") Assert.Contains("The first message has to be a TunnelRequest", await tunnel.ReadTextAsync());
        await tunnel.Completion.WaitAsync(s_timeout);
        await Task.WhenAny(sending, Task.Delay(100));
    }

    [TestMethod]
    [DataRow("melody.devlink stops")]
    [DataRow("the PC has gone")]
    [DataRow("the PC closes")]
    public async Task AServiceThatComesTooLate_IsClosed(string reason)
    {
        var opening = new TaskCompletionSource<Socket>();
        await using var tunnel = new Tunnel(s_timeout, () => opening.Task);
        await tunnel.RequestAsync();
        await tunnel.Asked.WaitAsync(s_timeout);
        if (reason == "melody.devlink stops") await tunnel.Stopping.CancelAsync();
        else if (reason == "the PC has gone") await tunnel.Gone.CancelAsync();
        else await tunnel.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await tunnel.Completion.WaitAsync(s_timeout);

        (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
        using Socket disposesService = service;
        opening.SetResult(own);
        await AssertEndedAsync(service);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TheEnd_WaitsForTheLastRead(bool hasRequest)
    {
        // The caller disposes the WebSocket right after the end, also after the time for a request, or when no answer can be sent.
        using var pc = new BrokenWebSocket(hasRequest);
        Task running = new TunnelServer(static (_, _) => throw new AssertFailedException("System was asked.")) { RequestTimeout = TimeSpan.FromMilliseconds(100) }.RunAsync(pc, CancellationToken.None, CancellationToken.None);
        await pc.Aborted.WaitAsync(s_timeout);
        await Task.WhenAny(running, Task.Delay(200));
        Assert.IsFalse(running.IsCompleted);
        pc.EndRead();
        await running.WaitAsync(s_timeout);
    }

    /// <summary>Checks that nobody holds the other side of a socket. What was sent before can still be there.</summary>
    private static async Task AssertEndedAsync(Socket service)
    {
        try
        {
            while (await service.ReceiveAsync(new byte[TunnelServer.BufferLength].AsMemory()).AsTask().WaitAsync(s_timeout) > 0)
            {
            }
        }
        catch (SocketException)
        {
            // It had not read everything.
        }
    }

    /// <summary>It can send nothing, and a read ends only some time after its cancellation, as with a busy thread pool.</summary>
    /// <param name="hasRequest">Whether the PC has sent something first, which is no request.</param>
    private sealed class BrokenWebSocket(bool hasRequest) : WebSocket
    {
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<WebSocketReceiveResult> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _hasRequest = hasRequest;

        internal Task Aborted => _aborted.Task;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => WebSocketState.Open;

        public override string? SubProtocol => null;

        internal void EndRead() => _read.SetException(new OperationCanceledException());

        public override void Abort() => _aborted.TrySetResult();

        public override void Dispose()
        {
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_hasRequest) return _read.Task;
            _hasRequest = false;
            return Task.FromResult(new WebSocketReceiveResult(1, WebSocketMessageType.Binary, endOfMessage: true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.FromException(new WebSocketException("It is broken."));

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.FromException(new WebSocketException("It is broken."));

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.FromException(new WebSocketException("It is broken."));
    }

    /// <summary>A PC, the tunnel, and a service.</summary>
    private sealed class Tunnel : IAsyncDisposable
    {
        private readonly byte[] _buffer = new byte[TunnelServer.BufferLength];
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Tunnel(TimeSpan requestTimeout, Func<Task<Socket>> open)
        {
            (Pc, WebSocket devlink) = SlowNetwork.CreateWebSockets();
            var server = new TunnelServer((_, _) =>
            {
                _asked.TrySetResult();
                return open();
            }) { RequestTimeout = requestTimeout };
            Completion = server.RunAsync(devlink, Gone.Token, Stopping.Token);
        }

        internal WebSocket Pc { get; }

        /// <summary>Gets the side of the service, which only <see cref="OpenAsync"/> sets.</summary>
        internal Socket Service { get; private init; } = null!;

        internal CancellationTokenSource Gone { get; } = new();

        internal CancellationTokenSource Stopping { get; } = new();

        internal Task Completion { get; }

        /// <summary>Gets what ends when System was asked for the connection.</summary>
        internal Task Asked => _asked.Task;

        internal static async Task<Tunnel> OpenAsync()
        {
            (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
            var tunnel = new Tunnel(s_timeout, () => Task.FromResult(own)) { Service = service };
            await tunnel.RequestAsync();
            Assert.AreEqual("{}", await tunnel.ReadTextAsync());
            return tunnel;
        }

        internal Task RequestAsync() => Pc.SendAsync("""{"kind":"hotReload","service":"a"}"""u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        internal async Task<string> ReadTextAsync()
        {
            int length = 0;
            while (true)
            {
                ValueWebSocketReceiveResult result = await Pc.ReceiveAsync(_buffer.AsMemory(length), CancellationToken.None).AsTask().WaitAsync(s_timeout);
                Assert.AreEqual(WebSocketMessageType.Text, result.MessageType);
                length += result.Count;
                if (result.EndOfMessage) return Encoding.UTF8.GetString(_buffer.AsSpan(0, length));
            }
        }

        internal async Task<byte[]> ReadToEndAsync()
        {
            var all = new MemoryStream();
            while (true)
            {
                ValueWebSocketReceiveResult result = await Pc.ReceiveAsync(_buffer.AsMemory(), CancellationToken.None).AsTask().WaitAsync(s_timeout);
                if (result.MessageType == WebSocketMessageType.Close) return all.ToArray();
                all.Write(_buffer, 0, result.Count);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Gone.CancelAsync();
            Pc.Dispose();
            await Completion.WaitAsync(s_timeout);
            Service?.Dispose();
            Gone.Dispose();
            Stopping.Dispose();
        }
    }
}
