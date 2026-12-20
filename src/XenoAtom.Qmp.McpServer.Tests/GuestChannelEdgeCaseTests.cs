// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Qmp.McpServer.Tests;

[TestClass]
public sealed class GuestChannelEdgeCaseTests
{
    [TestMethod]
    [DataRow(0u)]
    [DataRow(4097u)]
    [DataRow(uint.MaxValue)]
    public async Task InvalidFrameLength_IsRejectedBeforeReadingBody(uint length)
    {
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, length);
        using var stream = new ReplyStream(prefix);
        await using var client = new MelodyGuestChannelClient(stream, leaveOpen: true, maxFrameBytes: 4096);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.InspectAsync());
        Assert.IsFalse(client.IsConnected);
        Assert.AreEqual(4L, stream.BytesRead);
    }

    [TestMethod]
    [DataRow("""{"version":2,"id":"g-1","ok":true,"payload":{"protocolVersion":1}}""")]
    [DataRow("""{"version":1,"id":"other","ok":true,"payload":{}}""")]
    [DataRow("""{"version":1,"id":"g-1","ok":true}""")]
    public async Task InvalidEnvelope_Disconnects(string json)
    {
        using var stream = new ReplyStream(Frame(json));
        await using var client = new MelodyGuestChannelClient(stream, leaveOpen: true);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.InspectAsync());
        Assert.IsFalse(client.IsConnected);
        await Assert.ThrowsExactlyAsync<IOException>(() => client.InspectAsync());
    }

    [TestMethod]
    public async Task TruncatedFrame_Disconnects()
    {
        byte[] bytes = Frame("""{"version":1,"id":"g-1","ok":true,"payload":{}}""");
        using var stream = new ReplyStream(bytes[..^1]);
        await using var client = new MelodyGuestChannelClient(stream, leaveOpen: true);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => client.InspectAsync());
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    public async Task ExactFrameLimit_Succeeds_AndOversizedRequestWritesNothing()
    {
        const string prefix = "{\"version\":1,\"id\":\"g-1\",\"ok\":true,\"payload\":{\"protocolVersion\":1},\"padding\":\"";
        string reply = prefix + new string('x', 4096 - Encoding.UTF8.GetByteCount(prefix) - 2) + "\"}";
        using var stream = new ReplyStream(Frame(reply));
        await using var client = new MelodyGuestChannelClient(stream, leaveOpen: true, maxFrameBytes: 4096);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.RebuildAsync(new string('x', 5000)));
        Assert.AreEqual(0L, stream.Length);
        Assert.IsTrue(client.IsConnected);
        // Rejected requests may consume an ID, but must never consume the transport.
        using var secondStream = new ReplyStream(Frame(reply));
        await using var second = new MelodyGuestChannelClient(secondStream, leaveOpen: true, maxFrameBytes: 4096);
        Assert.AreEqual(1, (await second.InspectAsync()).ProtocolVersion);
        Assert.AreEqual(4100L, secondStream.BytesRead);
    }

    [TestMethod]
    public async Task CancelDuringResponse_DisconnectsRatherThanReusingPartialFrame()
    {
        using var stream = new BlockedReplyStream();
        await using var client = new MelodyGuestChannelClient(stream, leaveOpen: true);
        using var cts = new CancellationTokenSource();
        Task request = client.InspectAsync(cancellationToken: cts.Token);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => request);
        Assert.IsFalse(client.IsConnected);
        await Assert.ThrowsExactlyAsync<IOException>(() => client.InspectAsync());
    }

    [TestMethod]
    public async Task DisposeWithLeaveOpen_CancelsInflightAndQueuedRequests()
    {
        using var stream = new BlockedReplyStream();
        var client = new MelodyGuestChannelClient(stream, leaveOpen: true);
        Task first = client.InspectAsync();
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task second = client.InspectAsync();
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(stream.CanRead);
    }

    [TestMethod]
    [DataRow("duplicate")]
    [DataRow("size")]
    [DataRow("count")]
    [DataRow("total")]
    public async Task Sync_ValidatesEveryAcknowledgmentAndTotals(string error)
    {
        string root = Directory.CreateTempSubdirectory("qmp-sync-test-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "a");
            await File.WriteAllTextAsync(Path.Combine(root, "b.txt"), "bb");
            await using var server = new MockGuestChannelServer((_, payload) =>
            {
                var p = payload!.Value;
                var files = p.GetProperty("files").EnumerateArray().ToArray();
                var acks = files.Select((file, i) => new
                {
                    relativePath = error == "duplicate" ? files[0].GetProperty("relativePath").GetString() : file.GetProperty("relativePath").GetString(),
                    sha256 = error == "duplicate" ? files[0].GetProperty("sha256").GetString() : file.GetProperty("sha256").GetString(),
                    sizeBytes = error == "size" ? 9 : error == "duplicate" ? 1 : file.GetProperty("sizeBytes").GetInt64(),
                }).ToArray();
                return (true, JsonSerializer.Serialize(new
                {
                    committed = true,
                    manifestSha256 = p.GetProperty("manifestSha256").GetString(),
                    fileCount = error == "count" ? 9 : 2,
                    totalBytes = error == "total" ? 9 : 3,
                    files = acks,
                }), null);
            });
            await using var client = await MelodyGuestChannelClient.ConnectAsync(server.EndPoint);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.SyncFilesAsync(root, ["a.txt", "b.txt"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] Frame(string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        byte[] result = new byte[body.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)body.Length);
        body.CopyTo(result, 4);
        return result;
    }

    private sealed class ReplyStream(byte[] reply) : MemoryStream
    {
        private readonly MemoryStream _reply = new(reply);
        public long BytesRead => _reply.Position;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _reply.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _reply.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BlockedReplyStream : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
