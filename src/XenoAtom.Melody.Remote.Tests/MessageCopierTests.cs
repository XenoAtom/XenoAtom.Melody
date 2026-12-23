// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The copy of messages between a service and a PC, with real WebSockets and a connection of the test in place of the service.</summary>
[TestClass]
public sealed class MessageCopierTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task MessagesOfBothSides_AreCopiedAsTheyAre()
    {
        using var copy = new Copy();
        byte[] largest = [.. Enumerable.Repeat((byte)'x', MessageCopier.MaxMessageBytes)];
        copy.Service.Sent.Writer.TryWrite("{\"a\":1}"u8.ToArray());
        copy.Service.Sent.Writer.TryWrite(largest);
        Assert.AreEqual("{\"a\":1}", Encoding.UTF8.GetString((await copy.ReceiveAsync())!));
        Assert.HasCount(largest.Length, (await copy.ReceiveAsync())!);

        // In parts too. An empty packet would end the connection of a service, so an empty message has to stay here.
        await copy.Pc.SendAsync("[1,"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
        await copy.Pc.SendAsync("2]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Pc.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Pc.SendAsync(largest.AsMemory(1), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        Assert.AreEqual("[1,2]", Encoding.UTF8.GetString(await copy.Service.ReadReceivedAsync()));
        Assert.HasCount(largest.Length - 1, await copy.Service.ReadReceivedAsync());

        await copy.Pc.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(s_timeout);
        await copy.Completion.WaitAsync(s_timeout);
        Assert.IsTrue(copy.Service.IsDisposed);
    }

    [TestMethod]
    public async Task APCThatDoesNotRead_HoldsBackOnlyItsOwnConnection()
    {
        using var copy = new Copy();
        for (int i = 0; i < 100; i++) copy.Service.Sent.Writer.TryWrite(new byte[10_000]);
        await Task.Delay(300);
        Assert.IsLessThan(5, copy.Service.ReceiveCount, "The rest stays in the socket, and the service sees that its client does not read.");

        // The service gives up: it sends the reason and closes. The PC reads all of it when it is back.
        copy.Service.Sent.Writer.TryWrite("the reason"u8.ToArray());
        copy.Service.Sent.Writer.Complete();
        for (int i = 0; i < 100; i++) Assert.HasCount(10_000, (await copy.ReceiveAsync())!);
        Assert.AreEqual("the reason", Encoding.UTF8.GetString((await copy.ReceiveAsync())!));
        Assert.IsNull(await copy.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.NormalClosure, copy.Pc.CloseStatus);
        await copy.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await copy.Completion.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task ThePC_GetsTheReason_AlsoWhenItSendsAtTheSameTime()
    {
        using var copy = new Copy();
        copy.Service.IsClosedForSend = true;
        await copy.Pc.SendAsync("[1]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Pc.SendAsync("[2]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await Task.Delay(100);
        copy.Service.Sent.Writer.TryWrite("the reason"u8.ToArray());
        copy.Service.Sent.Writer.Complete();
        Assert.AreEqual("the reason", Encoding.UTF8.GetString((await copy.ReceiveAsync())!));
        Assert.IsNull(await copy.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.NormalClosure, copy.Pc.CloseStatus);

        // A PC that does not answer the end does not hold it back for long.
        await copy.Completion.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task AMessageThatIsTooLarge_EndsTheConnection()
    {
        using var copy = new Copy();
        Task sending = copy.Pc.SendAsync(new byte[MessageCopier.MaxMessageBytes + 1], WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        Assert.IsNull(await copy.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.MessageTooBig, copy.Pc.CloseStatus);
        await copy.Completion.WaitAsync(s_timeout);
        Assert.IsTrue(copy.Service.IsDisposed);
        await ((Task)Task.WhenAny(sending, Task.Delay(100)));
    }

    [TestMethod]
    public async Task TheEndOfDevlink_IsToldToThePC()
    {
        using var copy = new Copy();
        await copy.Stopping.CancelAsync();
        Assert.IsNull(await copy.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.EndpointUnavailable, copy.Pc.CloseStatus);
        await copy.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await copy.Completion.WaitAsync(s_timeout);
    }

    [TestMethod]
    [DataRow("melody.devlink stops")]
    [DataRow("a message is too large")]
    [DataRow("the PC has gone")]
    public async Task APCThatDoesNotRead_DoesNotHoldBackTheEnd(string reason)
    {
        using var copy = new Copy();
        for (int i = 0; i < 100; i++) copy.Service.Sent.Writer.TryWrite(new byte[10_000]);
        await Task.Delay(100);
        Assert.IsFalse(copy.Completion.IsCompleted);
        Task sending = Task.CompletedTask;
        if (reason == "melody.devlink stops") await copy.Stopping.CancelAsync();
        else if (reason == "the PC has gone") await copy.Gone.CancelAsync();
        else sending = copy.Pc.SendAsync(new byte[MessageCopier.MaxMessageBytes + 1], WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Completion.WaitAsync(s_timeout);
        Assert.IsTrue(copy.Service.IsDisposed);
        await Task.WhenAny(sending, Task.Delay(100));
    }

    [TestMethod]
    [DataRow("melody.devlink stops")]
    [DataRow("the PC has gone")]
    public async Task AServiceThatDoesNotRead_DoesNotHoldBackTheEnd(string reason)
    {
        using var copy = new Copy();
        copy.Service.Reading = new TaskCompletionSource();
        await copy.Pc.SendAsync("[1]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await Task.Delay(100);
        await (reason == "the PC has gone" ? copy.Gone : copy.Stopping).CancelAsync();
        await copy.Completion.WaitAsync(s_timeout);
        Assert.IsTrue(copy.Service.IsDisposed);
    }

    [TestMethod]
    public async Task WhatThePCHasSent_ReachesASlowService_AlsoWhenThePCHasGone()
    {
        using var copy = new Copy();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        copy.Service.Reading = reading;
        await copy.Pc.SendAsync("[1]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Pc.SendAsync("[2]"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        await copy.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await copy.Gone.CancelAsync();
        await Task.Delay(100);
        reading.SetResult();
        await copy.Completion.WaitAsync(s_timeout);
        Assert.AreEqual("[1]", Encoding.UTF8.GetString(await copy.Service.ReadReceivedAsync()));
        Assert.AreEqual("[2]", Encoding.UTF8.GetString(await copy.Service.ReadReceivedAsync()));
    }

    [TestMethod]
    public async Task ABrokenService_IsNoProperEnd()
    {
        using var copy = new Copy();
        copy.Service.Sent.Writer.Complete(new IOException("a stack for nobody"));
        Assert.IsNull(await copy.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.InternalServerError, copy.Pc.CloseStatus);
        Assert.AreEqual("The connection to the service is broken.", copy.Pc.CloseStatusDescription);
        await copy.Pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await copy.Completion.WaitAsync(s_timeout);
    }

    /// <summary>A PC, the copy, and a service.</summary>
    private sealed class Copy : IDisposable
    {
        private readonly byte[] _buffer = new byte[MessageCopier.MaxMessageBytes + 1];

        internal Copy()
        {
            // As a network that takes only a few bytes.
            var options = new PipeOptions(pauseWriterThreshold: 1000, resumeWriterThreshold: 500, useSynchronizationContext: false);
            Pipe toPc = new(options), toDevlink = new(options);
            Pc = WebSocket.CreateFromStream(new PipeStream(toPc.Reader, toDevlink.Writer), new WebSocketCreationOptions { IsServer = false });
            Completion = MessageCopier.RunAsync(WebSocket.CreateFromStream(new PipeStream(toDevlink.Reader, toPc.Writer), new WebSocketCreationOptions { IsServer = true }), Service, Gone.Token, Stopping.Token);
        }

        internal WebSocket Pc { get; }

        internal FakeService Service { get; } = new();

        internal CancellationTokenSource Gone { get; } = new();

        internal CancellationTokenSource Stopping { get; } = new();

        internal Task Completion { get; }

        internal async Task<byte[]?> ReceiveAsync()
        {
            int length = 0;
            while (true)
            {
                ValueWebSocketReceiveResult result = await Pc.ReceiveAsync(_buffer.AsMemory(length), CancellationToken.None).AsTask().WaitAsync(s_timeout);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                length += result.Count;
                if (result.EndOfMessage) return _buffer[..length];
            }
        }

        public void Dispose()
        {
            Pc.Dispose();
            Gone.Dispose();
            Stopping.Dispose();
        }
    }

    private sealed class FakeService : IJsonRpcTransport
    {
        private readonly Channel<byte[]> _received = Channel.CreateUnbounded<byte[]>();

        /// <summary>Gets what the service sends to the PC.</summary>
        internal Channel<byte[]> Sent { get; } = Channel.CreateUnbounded<byte[]>();

        internal int ReceiveCount;

        internal bool IsClosedForSend { get; set; }

        /// <summary>Gets or sets when the service begins to read.</summary>
        internal TaskCompletionSource? Reading { get; set; }

        internal bool IsDisposed { get; private set; }

        public int MaxAttachments => 0;

        internal async Task<byte[]> ReadReceivedAsync() => await _received.Reader.ReadAsync().AsTask().WaitAsync(s_timeout);

        public async ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken)
        {
            if (IsClosedForSend) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The service has closed.");
            Assert.AreNotEqual(0, message.Json.Length);
            if (Reading is { } reading) await reading.Task.WaitAsync(cancellationToken);
            _received.Writer.TryWrite(message.Json.ToArray());
        }

        public async ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ReceiveCount);
            while (await Sent.Reader.WaitToReadAsync(cancellationToken))
            {
                if (Sent.Reader.TryRead(out byte[]? message)) return new JsonRpcMessage(message);
            }
            return null;
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            Sent.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>One side of a connection.</summary>
    private sealed class PipeStream(PipeReader reader, PipeWriter writer) : Stream
    {
        private readonly Stream _reader = reader.AsStream(), _writer = writer.AsStream();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _writer.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reader.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _writer.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            // As a socket does.
            reader.CancelPendingRead();
            writer.CancelPendingFlush();
            _reader.Dispose();
            _writer.Dispose();
        }
    }
}
