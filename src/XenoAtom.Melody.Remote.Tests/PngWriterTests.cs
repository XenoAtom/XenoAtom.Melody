// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

[TestClass]
public sealed class PngWriterTests
{
    /// <summary>A large picture does not wait in memory: the caller sends each part before the next one.</summary>
    [TestMethod]
    public void ALargePicture_IsGivenInParts()
    {
        const int width = 1000, height = 700;
        byte[] noise = new byte[width * 3 * height];
        new Random(1).NextBytes(noise);
        var output = new ArrayBufferWriter<byte>();
        using var file = new MemoryStream();
        int parts = 0, largest = 0;
        using (var writer = new PngWriter(output, width, height))
        {
            for (int y = 0; y < height; y++)
            {
                noise.AsSpan(y * width * 3, width * 3).CopyTo(writer.Row);
                if (writer.WriteRow()) Take();
            }
            writer.Complete();
            Take();
        }

        Assert.IsGreaterThan(20, parts);
        Assert.IsLessThan(100_000, largest);

        // The signature, the header, and the end with its checksum, which are the same in each file of this size
        byte[] png = file.ToArray();
        Assert.AreEqual("89504E470D0A1A0A" + "0000000D49484452" + "000003E8000002BC" + "0802000000", Convert.ToHexString(png.AsSpan(0, 29)));
        Assert.AreEqual("0000000049454E44AE426082", Convert.ToHexString(png.AsSpan(png.Length - 12)));

        using var data = new MemoryStream();
        for (int position = 33; position < png.Length - 12;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            Assert.IsTrue(png.AsSpan(position + 4, 4).SequenceEqual("IDAT"u8), $"Position {position}");
            data.Write(png, position + 8, length);
            position += 12 + length;
        }
        data.Position = 0;
        using var rows = new ZLibStream(data, CompressionMode.Decompress);
        byte[] row = new byte[1 + width * 3];
        for (int y = 0; y < height; y++)
        {
            rows.ReadExactly(row);
            Assert.AreEqual(0, row[0], $"The filter of row {y}");
            Assert.IsTrue(row.AsSpan(1).SequenceEqual(noise.AsSpan(y * width * 3, width * 3)), $"Row {y}");
        }
        Assert.AreEqual(-1, rows.ReadByte());

        void Take()
        {
            parts++;
            largest = Math.Max(largest, output.WrittenCount);
            file.Write(output.WrittenSpan);
            output.ResetWrittenCount();
        }
    }
}
