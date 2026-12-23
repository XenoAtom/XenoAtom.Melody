// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.IO.Compression;

namespace XenoAtom.Qmp;

/// <summary>Writes a PNG file with 8 bits for red, green and blue, row by row. The service <c>melody.devlink</c> compiles this file too.</summary>
internal sealed class PngWriter : IDisposable
{
    private static readonly uint[] s_crcTable = CreateCrcTable();

    private readonly int _width, _height;

    /// <summary>The filter of the row, which is 0 for none, and its pixels.</summary>
    private readonly byte[] _row;

    private readonly MemoryStream _data;
    private readonly ZLibStream _compressor;

    internal PngWriter(int width, int height)
    {
        _width = width;
        _height = height;
        _row = new byte[1 + width * 3];
        _data = new MemoryStream((int)Math.Clamp((long)height * _row.Length / 2, 256, 1024 * 1024));
        _compressor = new ZLibStream(_data, CompressionLevel.Fastest, leaveOpen: true);
    }

    /// <summary>Gets the first bytes of each PNG file.</summary>
    internal static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Gets the pixels of the next row, which the caller fills: red, green and blue. They still have the values of the row before.</summary>
    internal Span<byte> Row => _row.AsSpan(1);

    /// <summary>Writes <see cref="Row"/>.</summary>
    internal void WriteRow() => _compressor.Write(_row);

    /// <summary>Ends the file after its last row.</summary>
    internal byte[] Complete()
    {
        _compressor.Dispose();
        ReadOnlySpan<byte> data = _data.GetBuffer().AsSpan(0, (int)_data.Length);
        var result = new byte[Signature.Length + (12 + 13) + (12 + data.Length) + 12];
        Signature.CopyTo(result);
        Span<byte> rest = result.AsSpan(Signature.Length);

        Span<byte> header = stackalloc byte[13]; // The last three are 0: the usual compression and filter, and no interlace.
        BinaryPrimitives.WriteInt32BigEndian(header, _width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], _height);
        header[8] = 8; // Bits for each color
        header[9] = 2; // Red, green and blue
        rest = WriteChunk(rest, "IHDR"u8, header);
        rest = WriteChunk(rest, "IDAT"u8, data);
        WriteChunk(rest, "IEND"u8, []);
        return result;
    }

    public void Dispose()
    {
        _compressor.Dispose();
        _data.Dispose();
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in data) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>Writes a part of the file.</summary>
    /// <returns>What is left of the destination.</returns>
    private static Span<byte> WriteChunk(Span<byte> destination, scoped ReadOnlySpan<byte> type, scoped ReadOnlySpan<byte> content)
    {
        BinaryPrimitives.WriteInt32BigEndian(destination, content.Length);
        type.CopyTo(destination[4..]);
        content.CopyTo(destination[8..]);
        BinaryPrimitives.WriteUInt32BigEndian(destination[(8 + content.Length)..], ComputeCrc32(destination.Slice(4, 4 + content.Length)));
        return destination[(12 + content.Length)..];
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint c = n;
            for (int bit = 0; bit < 8; bit++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
