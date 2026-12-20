// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Ipc;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class IpcTests
{
    [TestMethod]
    public void SharedRingRequiresLockedSizeAndNonExecutableMutableStorage()
    {
        const FileSeals required = FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal | FileSeals.Exec;
        Assert.IsTrue(SharedRingChannel.HasRequiredRingSeals(required));
        foreach (var missing in new[] { FileSeals.Shrink, FileSeals.Grow, FileSeals.Seal, FileSeals.Exec })
            Assert.IsFalse(SharedRingChannel.HasRequiredRingSeals(required & ~missing));
        Assert.IsFalse(SharedRingChannel.HasRequiredRingSeals(required | FileSeals.Write));
        Assert.IsFalse(SharedRingChannel.HasRequiredRingSeals(required | FileSeals.FutureWrite));
    }

    [TestMethod]
    public void ImmutableBlobRequiresWriteSizeAndExecutionSeals()
    {
        const FileSeals required = FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal | FileSeals.Exec;
        Assert.IsTrue(SealedBlobHelper.HasImmutableBlobSeals(required));
        foreach (var missing in new[] { FileSeals.Shrink, FileSeals.Grow, FileSeals.Write, FileSeals.Seal, FileSeals.Exec })
            Assert.IsFalse(SealedBlobHelper.HasImmutableBlobSeals(required & ~missing));
    }

    [TestMethod]
    public void SharedRing_DisposingProducerKeepsConsumerStorageAlive()
    {
        var (producer, consumer) = SharedRingChannel.CreateInMemoryPair(128, 60);
        using (consumer)
        {
            Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite("last"u8));
            producer.Dispose();
            byte[] copy = new byte[60];
            Assert.AreEqual(SharedRingStatus.Ok, consumer.TryRead(copy, out int count));
            Assert.AreEqual("last", Encoding.UTF8.GetString(copy, 0, count));
            Assert.AreEqual(SharedRingStatus.PeerClosed, consumer.TryRead(copy, out _));
        }
    }

    [TestMethod]
    public void SharedRing_ClosedEndpointsCannotResumeWriting()
    {
        var (producer, consumer) = SharedRingChannel.CreateInMemoryPair(128, 60);
        using (producer)
        using (consumer)
        {
            producer.MarkClosed();
            Assert.AreEqual(SharedRingStatus.PeerClosed, producer.TryWrite("no"u8));
        }
    }

    [TestMethod]
    public void SeqPacketRawReceive_TransfersDescriptorsOnlyOnce()
    {
        int closes = 0;
        using var raw = new SeqPacketRawReceive(1, [OwnedFd.CreateForTesting(12, _ => { closes++; return 0; })], MsgFlags.None);
        var fds = raw.TakeFds();
        Assert.ThrowsExactly<ObjectDisposedException>(() => raw.TakeFds());
        raw.Dispose();
        Assert.AreEqual(0, closes);
        fds[0].Dispose();
        Assert.AreEqual(1, closes);
    }

    [TestMethod]
    public void SeqPacketHeader_RoundTripAndRejectInvalid()
    {
        var original = new SeqPacketHeader(
            version: SeqPacketHeader.CurrentVersion,
            messageType: 42,
            flags: 0x0000A55Au,
            payloadLength: 1024,
            correlationId: 0x1122334455667788UL,
            expectedFdCount: 3);

        byte[] bytes = new byte[SeqPacketHeader.SerializedSize];
        original.Write(bytes);

        // Verify explicit little-endian wire layout.
        Assert.AreEqual(SeqPacketHeader.WireMagic, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)));
        Assert.AreEqual((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2)));
        Assert.AreEqual((ushort)42, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)));
        Assert.AreEqual(0x1122334455667788UL, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(16, 8)));

        Assert.IsTrue(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 4096, maxFds: 8, out SeqPacketHeader decoded));
        Assert.AreEqual(original, decoded);

        // Reject oversized payload.
        Assert.IsFalse(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 512, maxFds: 8, out _));

        // Reject too many FDs.
        Assert.IsFalse(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 4096, maxFds: 2, out _));

        // Reject bad magic.
        bytes[0] ^= 0xFF;
        Assert.IsFalse(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 4096, maxFds: 8, out _));
        bytes[0] ^= 0xFF;

        // Reject unsupported version.
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 99);
        Assert.IsFalse(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 4096, maxFds: 8, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), 1);

        // Reject non-zero reserved bytes.
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26, 2), 1);
        Assert.IsFalse(SeqPacketHeader.TryRead(bytes, maxPayloadBytes: 4096, maxFds: 8, out _));
    }

    [TestMethod]
    public void SeqPacketChannel_RoundTrip_Backpressure_AndCredentials()
    {
        var transport = new FakeSeqPacketTransport(new UCred(1234, 1000, 1000));
        using var channel = new SeqPacketChannel(transport, maxPayloadBytes: 256, maxFdsPerMessage: 4);

        byte[] payload = Encoding.UTF8.GetBytes("hello-melody-ipc");
        Assert.AreEqual(SeqPacketStatus.Ok, channel.TrySend(7, 99UL, payload, ReadOnlySpan<BorrowedFd>.Empty, 0, out _));
        Assert.AreEqual(SeqPacketStatus.Ok, channel.TryReceive(out SeqPacketMessage? msg, out _));
        Assert.IsNotNull(msg);
        using (msg)
        {
            Assert.AreEqual((ushort)7, msg.Header.MessageType);
            Assert.AreEqual(99UL, msg.Header.CorrelationId);
            CollectionAssert.AreEqual(payload, msg.Payload);
            Assert.AreEqual(0, msg.ReceivedFds.Count);
        }

        // Nonblocking empty receive returns WouldBlock (EAGAIN).
        Assert.AreEqual(SeqPacketStatus.WouldBlock, channel.TryReceive(out _, out LinuxError eagain));
        Assert.AreEqual(LinuxError.TryAgain, eagain);

        // Oversized payload is rejected before touching transport.
        Assert.AreEqual(SeqPacketStatus.InvalidMessage, channel.TrySend(1, 1, new byte[257], ReadOnlySpan<BorrowedFd>.Empty, 0, out _));

        // Credential verification helper.
        Assert.IsTrue(channel.VerifyPeerCredentials(1000, 1000, 1234, out UCred cred));
        Assert.AreEqual(1234, cred.Pid);
        Assert.IsFalse(channel.VerifyPeerCredentials(0, 0, 1234, out _));
    }

    [TestMethod]
    [DataRow("trunc")]
    [DataRow("ctrunc")]
    [DataRow("fd-mismatch")]
    [DataRow("bad-magic")]
    [DataRow("canceled")]
    public void SeqPacketChannel_ClosesAllReceivedFds_OnEveryRejectionOrCancellation(string scenario)
    {
        var closedFds = new List<int>();
        OwnedFd fd1 = OwnedFd.CreateForTesting(101, fd => { closedFds.Add(fd); return 0; });
        OwnedFd fd2 = OwnedFd.CreateForTesting(102, fd => { closedFds.Add(fd); return 0; });

        var header = new SeqPacketHeader(
            SeqPacketHeader.CurrentVersion,
            messageType: 1,
            flags: 0,
            payloadLength: 4,
            correlationId: 55,
            expectedFdCount: scenario == "fd-mismatch" ? (ushort)1 : (ushort)2);

        byte[] frame = new byte[SeqPacketHeader.SerializedSize + 4];
        header.Write(frame);
        if (scenario == "bad-magic")
        {
            frame[0] = 0;
        }

        MsgFlags recvFlags = scenario switch
        {
            "trunc" => MsgFlags.Trunc,
            "ctrunc" => MsgFlags.ControlTrunc,
            _ => MsgFlags.None,
        };

        var transport = new FakeSeqPacketTransport(new UCred(1, 0, 0));
        transport.EnqueueRaw(frame, [fd1, fd2], recvFlags);

        using var channel = new SeqPacketChannel(transport, maxPayloadBytes: 256, maxFdsPerMessage: 4);
        using var cts = new CancellationTokenSource();

        if (scenario == "canceled")
        {
            // Simulate cancellation arriving during Receive.
            transport.OnReceiveHook = () => cts.Cancel();
        }

        SeqPacketStatus status = channel.TryReceive(out SeqPacketMessage? msg, out _, cts.Token);
        Assert.IsNull(msg);
        Assert.AreEqual(scenario == "canceled" ? SeqPacketStatus.Canceled : SeqPacketStatus.InvalidMessage, status);

        // Both synthetic FDs MUST have been deterministically closed.
        CollectionAssert.AreEquivalent(new[] { 101, 102 }, closedFds);
    }

    [TestMethod]
    public void SharedRingChannel_Wraparound_Backpressure_PrivateCopy_AndPeerDeath()
    {
        int producerWakes = 0;
        int consumerWakes = 0;
        var (producer, consumer) = SharedRingChannel.CreateInMemoryPair(
            capacityBytes: 128,
            maxMessageBytes: 60,
            onProducerWakeup: () => producerWakes++,
            onConsumerWakeup: () => consumerWakes++);

        using (producer)
        using (consumer)
        {
            // Empty ring returns Empty and arms consumer wait cleanly.
            byte[] rx = new byte[64];
            Assert.AreEqual(SharedRingStatus.Empty, consumer.TryRead(rx, out _));
            Assert.IsTrue(consumer.ArmConsumerWait());

            // Push & pop 50 messages of varying sizes to exercise many wraparounds across the 128-byte boundary.
            for (int i = 0; i < 50; i++)
            {
                byte[] msg = Encoding.UTF8.GetBytes($"msg-{i:D4}-" + new string((char)('a' + (i % 26)), (i % 25) + 1));
                Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite(msg));

                if (i == 0)
                {
                    Assert.IsTrue(producerWakes >= 1, "Producer should wake armed consumer.");
                    consumer.DisarmConsumerWait();
                }

                Assert.AreEqual(SharedRingStatus.Ok, consumer.TryRead(rx, out int bytesRead));
                Assert.AreEqual(msg.Length, bytesRead);
                CollectionAssert.AreEqual(msg, rx.AsSpan(0, bytesRead).ToArray());
            }

            // Fill ring until backpressure (Full); ensure unread data is never overwritten.
            byte[] block = new byte[36]; // 4 + 36 = 40 bytes per record -> fits 3 records (120 <= 128), 4th must return Full.
            Array.Fill(block, (byte)0xA5);
            Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite(block));
            Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite(block));
            Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite(block));
            Assert.AreEqual(SharedRingStatus.Full, producer.TryWrite(block));

            // Oversized destination buffer check returns MessageTooLarge without consuming record.
            Assert.AreEqual(SharedRingStatus.MessageTooLarge, consumer.TryRead(new byte[10], out _));

            // Drain all 3 unread records intact.
            for (int i = 0; i < 3; i++)
            {
                Assert.AreEqual(SharedRingStatus.Ok, consumer.TryRead(rx, out int read));
                Assert.AreEqual(36, read);
                CollectionAssert.AreEqual(block, rx.AsSpan(0, read).ToArray());
            }

            // Peer close notification: unread data still drains first, then PeerClosed is reported.
            byte[] lastMsg = Encoding.UTF8.GetBytes("final-message");
            Assert.AreEqual(SharedRingStatus.Ok, producer.TryWrite(lastMsg));
            producer.MarkClosed();

            Assert.AreEqual(SharedRingStatus.Ok, consumer.TryRead(rx, out int lastRead));
            CollectionAssert.AreEqual(lastMsg, rx.AsSpan(0, lastRead).ToArray());
            Assert.AreEqual(SharedRingStatus.PeerClosed, consumer.TryRead(rx, out _));
        }
    }

    [TestMethod]
    public void SharedRingChannel_RejectsCorruptedRemoteHeadAndTail()
    {
        var (producer, consumer) = SharedRingChannel.CreateInMemoryPair(capacityBytes: 128, maxMessageBytes: 60);
        using (producer)
        using (consumer)
        {
            // Corrupt head far ahead of tail (> capacity) -> consumer detects Corrupted.
            consumer.InjectCorruptedRemoteIndexForTesting(corruptHead: true, value: 9999);
            Assert.AreEqual(SharedRingStatus.Corrupted, consumer.TryRead(new byte[64], out _));

            // Corrupt head negative -> consumer detects Corrupted.
            consumer.InjectCorruptedRemoteIndexForTesting(corruptHead: true, value: -5);
            Assert.AreEqual(SharedRingStatus.Corrupted, consumer.TryRead(new byte[64], out _));

            // Corrupt tail ahead of producer's local head -> producer detects Corrupted.
            producer.InjectCorruptedRemoteIndexForTesting(corruptHead: false, value: 500);
            Assert.AreEqual(SharedRingStatus.Corrupted, producer.TryWrite("abc"u8));
        }
    }

    private sealed class FakeSeqPacketTransport : ISeqPacketTransport
    {
        private readonly Queue<(byte[] Bytes, OwnedFd[] Fds, MsgFlags Flags)> _queue = new();
        private readonly UCred _cred;

        public FakeSeqPacketTransport(UCred cred)
        {
            _cred = cred;
        }

        public Action? OnReceiveHook { get; set; }

        public void EnqueueRaw(byte[] bytes, OwnedFd[] fds, MsgFlags flags) =>
            _queue.Enqueue((bytes, fds, flags));

        public LinuxResult<int> Send(ReadOnlySpan<byte> packet, ReadOnlySpan<BorrowedFd> fds, MsgFlags flags)
        {
            _queue.Enqueue((packet.ToArray(), [], MsgFlags.None));
            return LinuxResult<int>.Success(packet.Length);
        }

        public LinuxResult<SeqPacketRawReceive> Receive(Span<byte> packetBuffer, int maxFds, MsgFlags flags)
        {
            OnReceiveHook?.Invoke();
            if (_queue.Count == 0)
            {
                return LinuxError.TryAgain;
            }

            var (bytes, fds, msgFlags) = _queue.Dequeue();
            int copy = Math.Min(bytes.Length, packetBuffer.Length);
            bytes.AsSpan(0, copy).CopyTo(packetBuffer);
            return LinuxResult<SeqPacketRawReceive>.Success(new SeqPacketRawReceive(copy, fds, msgFlags));
        }

        public LinuxResult<UCred> GetPeerCredentials() => LinuxResult<UCred>.Success(_cred);

        public void Dispose()
        {
            while (_queue.Count > 0)
            {
                var (_, fds, _) = _queue.Dequeue();
                foreach (OwnedFd fd in fds)
                {
                    fd.Dispose();
                }
            }
        }
    }
}
