// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class RpcPortReaderTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(7)]
    [DataRow(100_000)]
    public void Frames_AreReadHoweverTheyArrive(int chunk)
    {
        byte[] large = Encoding.UTF8.GetBytes(new string('é', RpcPortReader.MaxContentSize / 2));
        byte[] bytes =
        [
            .. RpcPortReader.Encode(RpcPortFrameKind.Session, 3),
            .. RpcPortReader.Encode(RpcPortFrameKind.Open, 1, "melody.log 1"u8),
            .. RpcPortReader.Encode(RpcPortFrameKind.Message, 1, large),
            .. RpcPortReader.Encode(RpcPortFrameKind.Close, 1),
        ];

        CollectionAssert.AreEqual(new[] { "Session 3 0", "Open 1 12", $"Message 1 {large.Length}", "Close 1 0" }, Read(bytes, chunk));
    }

    [TestMethod]
    public void RestOfAFrame_IsSkipped()
    {
        byte[] frame = RpcPortReader.Encode(RpcPortFrameKind.Message, 1, "{\"id\":1}"u8);
        byte[] next = RpcPortReader.Encode(RpcPortFrameKind.Session, 9);

        // Whatever part of the first frame arrives, the second one does.
        for (int length = 0; length < frame.Length; length++)
        {
            CollectionAssert.AreEqual(new[] { "Session 9 0" }, Read([.. frame[..length], .. next], 5), $"The first {length} bytes.");
            CollectionAssert.AreEqual(new[] { "Session 9 0" }, Read([.. frame[(length + 1)..], .. next], 5), $"The bytes after {length}.");
        }
    }

    [TestMethod]
    public void HeaderWithNonsense_IsSkipped()
    {
        byte[] kind = RpcPortReader.Encode((RpcPortFrameKind)77, 1, "abc"u8);
        byte[] size = RpcPortReader.Encode(RpcPortFrameKind.Message, 1, "abc"u8);
        size[15] = 0x7F;
        CollectionAssert.AreEqual(new[] { "Close 4 0" }, Read([.. kind, .. size, .. RpcPortReader.Encode(RpcPortFrameKind.Close, 4)], 1000));
        Assert.ThrowsExactly<ArgumentException>(static () => RpcPortReader.Encode(RpcPortFrameKind.Message, 1, new byte[RpcPortReader.MaxContentSize + 1]));
    }

    private static string[] Read(byte[] bytes, int chunk)
    {
        var frames = new List<string>();
        var reader = new RpcPortReader();
        for (int position = 0; position < bytes.Length;)
        {
            Memory<byte> free = reader.GetFreeBuffer();
            int count = Math.Min(Math.Min(chunk, free.Length), bytes.Length - position);
            Assert.IsGreaterThan(0, count);
            bytes.AsMemory(position, count).CopyTo(free);
            position += count;
            reader.Advance(count);
            while (reader.TryRead(out RpcPortFrame frame)) frames.Add($"{frame.Kind} {frame.Number} {frame.Content.Length}");
        }
        return [.. frames];
    }
}
