// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>An entry of a <see cref="TestZip"/>. Each value can be wrong on purpose.</summary>
internal sealed class TestZipEntry
{
    public required string Name { get; init; }

    public byte[] Content { get; init; } = [];

    public bool Deflate { get; init; } = true;

    /// <summary>Gets the bytes of the name, when they are not the UTF-8 of <see cref="Name"/>.</summary>
    public byte[]? RawName { get; init; }

    /// <summary>Gets the bytes of the name in the local header, when they differ from those of the central directory.</summary>
    public byte[]? LocalName { get; init; }

    public int Flags { get; init; }

    public int? Method { get; init; }

    /// <summary>Gets the mode of the file, written as a zip file of Unix does it.</summary>
    public int? UnixMode { get; init; }

    /// <summary>Gets the length that the headers say, when it is not the real one.</summary>
    public long? DeclaredLength { get; init; }

    public byte[] Extra { get; init; } = [];

    /// <summary>Gets the extra field of the local header, when it differs from the one of the central record.</summary>
    public byte[]? LocalExtra { get; init; }

    /// <summary>Gets whether the CRC-32 and the lengths follow the data, with zeros in the local header, as a writer of a stream does it.</summary>
    public bool Descriptor { get; init; }

    /// <summary>Gets whether the descriptor begins with its signature.</summary>
    public bool DescriptorSignature { get; init; } = true;

    /// <summary>Gets a change of the descriptor before it is written.</summary>
    public Action<byte[]>? ChangeDescriptor { get; init; }

    /// <summary>Gets a change of the 30 bytes of the local header before they are written.</summary>
    public Action<byte[]>? ChangeLocal { get; init; }

    /// <summary>Gets the CRC-32 that the headers say, when it is not the real one.</summary>
    public uint? Crc { get; init; }

    /// <summary>Gets bytes before the local header, which belong to no entry.</summary>
    public byte[] Gap { get; init; } = [];

    /// <summary>Gets the system that wrote the entry with <see cref="UnixMode"/>: 3 for Unix, 19 for macOS.</summary>
    public int Host { get; init; } = 3;
}

/// <summary>Writes zip files byte by byte, as NuGet writes them, and also wrong ones.</summary>
internal sealed class TestZip
{
    private static readonly uint[] s_crcTable = CreateCrcTable();

    public List<TestZipEntry> Entries { get; } = [];

    public byte[] Comment { get; init; } = [];

    /// <summary>Gets a change of the end record before it is written, or <see langword="null"/>.</summary>
    public Action<byte[]>? ChangeEnd { get; init; }

    public TestZip Add(string name, string content, bool deflate = true) => Add(new TestZipEntry { Name = name, Content = Encoding.UTF8.GetBytes(content), Deflate = deflate });

    public TestZip Add(TestZipEntry entry)
    {
        Entries.Add(entry);
        return this;
    }

    public byte[] Build()
    {
        using var file = new MemoryStream();
        using var directory = new MemoryStream();
        foreach (TestZipEntry entry in Entries)
        {
            byte[] name = entry.RawName ?? Encoding.UTF8.GetBytes(entry.Name);
            byte[] localName = entry.LocalName ?? name;
            byte[] data = entry.Deflate ? Compress(entry.Content) : entry.Content;
            int method = entry.Method ?? (entry.Deflate ? 8 : 0);
            uint crc = entry.Crc ?? Crc32(entry.Content);
            long length = entry.DeclaredLength ?? entry.Content.Length;
            byte[] localExtra = entry.LocalExtra ?? entry.Extra;
            int flags = entry.Flags | (entry.Descriptor ? 8 : 0);
            file.Write(entry.Gap);
            long local = file.Position;

            using (var header = new MemoryStream())
            {
                bool zero = entry.Descriptor;
                Write(header, 0x04034b50u, (ushort)20, (ushort)flags, (ushort)method, (ushort)0, (ushort)0, zero ? 0u : crc, zero ? 0u : (uint)data.Length, zero ? 0u : (uint)length, (ushort)localName.Length, (ushort)localExtra.Length);
                byte[] bytes = header.ToArray();
                entry.ChangeLocal?.Invoke(bytes);
                file.Write(bytes);
            }
            file.Write(localName);
            file.Write(localExtra);
            file.Write(data);
            if (entry.Descriptor)
            {
                using var descriptor = new MemoryStream();
                if (entry.DescriptorSignature) Write(descriptor, 0x08074b50u);
                Write(descriptor, crc, (uint)data.Length, (uint)length);
                byte[] bytes = descriptor.ToArray();
                entry.ChangeDescriptor?.Invoke(bytes);
                file.Write(bytes);
            }

            ushort madeBy = entry.UnixMode is null ? (ushort)20 : (ushort)(entry.Host << 8 | 20);
            uint attributes = entry.UnixMode is { } mode ? (uint)mode << 16 : 0;
            Write(directory, 0x02014b50u, madeBy, (ushort)20, (ushort)flags, (ushort)method, (ushort)0, (ushort)0, crc, (uint)data.Length, (uint)length, (ushort)name.Length, (ushort)entry.Extra.Length,
                (ushort)0, (ushort)0, (ushort)0, attributes, (uint)local);
            directory.Write(name);
            directory.Write(entry.Extra);
        }

        long offset = file.Position;
        directory.Position = 0;
        directory.CopyTo(file);
        byte[] end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)Entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)Entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)directory.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)offset);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(20), (ushort)Comment.Length);
        ChangeEnd?.Invoke(end);
        file.Write(end);
        file.Write(Comment);
        return file.ToArray();
    }

    public static byte[] Compress(byte[] content)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(content);
        return output.ToArray();
    }

    /// <summary>Writes numbers of 16 and 32 bits in little endian.</summary>
    internal static void Write(Stream stream, params object[] values)
    {
        Span<byte> buffer = stackalloc byte[4];
        foreach (object value in values)
        {
            switch (value)
            {
                case ushort small:
                    BinaryPrimitives.WriteUInt16LittleEndian(buffer, small);
                    stream.Write(buffer[..2]);
                    break;
                case uint large:
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer, large);
                    stream.Write(buffer);
                    break;
                default:
                    throw new ArgumentException($"{value.GetType()} is not a number of a zip header.");
            }
        }
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }
}
