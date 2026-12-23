// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>Writes partition tables that <see cref="DiskPreparer"/> does not write itself.</summary>
internal static class TestTable
{
    /// <summary>Writes a table, as a preparation leaves it that ended before the first file system.</summary>
    internal static void Create(Stream disk, long bytes, string first = "MelodyEFI", string second = "MelodyData") =>
        GptDiskFormatter.Format(disk, bytes, new GptLayoutOptions { EspPartitionName = first, DataPartitionName = second });

    /// <summary>Replaces the partitions in both copies of a table.</summary>
    internal static void Replace(Stream disk, long bytes, ulong attributes, params (string Name, Guid Type, long Offset, long Bytes)[] partitions)
    {
        var entries = new byte[GptDiskFormatter.PartitionEntryCount * GptDiskFormatter.PartitionEntrySize];
        for (int i = 0; i < partitions.Length; i++)
        {
            Span<byte> entry = entries.AsSpan(i * GptDiskFormatter.PartitionEntrySize, GptDiskFormatter.PartitionEntrySize);
            partitions[i].Type.TryWriteBytes(entry);
            Guid.NewGuid().TryWriteBytes(entry[16..]);
            BinaryPrimitives.WriteInt64LittleEndian(entry[32..], partitions[i].Offset / 512);
            BinaryPrimitives.WriteInt64LittleEndian(entry[40..], ((partitions[i].Offset + partitions[i].Bytes) / 512) - 1);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[48..], attributes);
            Encoding.Unicode.GetBytes(partitions[i].Name, entry[56..]);
        }

        var header = new byte[92];
        foreach ((long offset, long array) in new[] { (512L, 1024L), (bytes - 512, bytes - (33 * 512)) })
        {
            disk.Position = offset;
            disk.ReadExactly(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88), GptDiskFormatter.ComputeCrc32(entries));
            header.AsSpan(16, 4).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), GptDiskFormatter.ComputeCrc32(header));
            disk.Position = offset;
            disk.Write(header);
            disk.Position = array;
            disk.Write(entries);
        }
        disk.Flush();
    }

    /// <summary>Writes the table of a real machine with both copies of the system.</summary>
    /// <returns>Where the data partition begins, and its size.</returns>
    internal static (long Offset, long Bytes) CreateWithCopies(Stream disk, long bytes)
    {
        const long MiB = FakeMachine.MiB;
        Create(disk, bytes);
        Replace(disk, bytes, 0, ("MelodyEFI", GptDiskFormatter.EfiSystemPartitionTypeGuid, MiB, 36 * MiB), ("MelodyOS-A", GptDiskFormatter.LinuxRootX64TypeGuid, 37 * MiB, CopyBytes),
            ("MelodyOS-B", GptDiskFormatter.LinuxRootX64TypeGuid, (37 * MiB) + CopyBytes, CopyBytes), ("MelodyData", GptDiskFormatter.LinuxFilesystemDataTypeGuid, (37 * MiB) + (2 * CopyBytes), 64 * MiB));
        return ((37 * MiB) + (2 * CopyBytes), 64 * MiB);
    }

    /// <summary>The size of a copy of the system.</summary>
    internal const long CopyBytes = 8 * FakeMachine.MiB;
}
