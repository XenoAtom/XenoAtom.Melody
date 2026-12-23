// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Ipc;
using XenoAtom.Melody.Linux.IO;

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
}
