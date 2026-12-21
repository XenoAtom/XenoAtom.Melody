// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Disk;

/// <summary>
/// Options controlling deterministic Linux EROFS read-only filesystem image generation.
/// </summary>
public sealed class ErofsBuildOptions
{
    /// <summary>Default normalized modification timestamp for deterministic EROFS images.</summary>
    public static readonly DateTimeOffset DefaultTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Gets or sets the EROFS volume name (at most 16 UTF-8 bytes, defaults to <c>melody-os</c>).</summary>
    public string VolumeName { get; set; } = "melody-os";

    /// <summary>Gets or sets the normalized UTC timestamp written to the superblock and all inodes.</summary>
    public DateTimeOffset NormalizedTimestamp { get; set; } = DefaultTimestamp;

    /// <summary>Gets or sets whether to normalize all file ownership to <c>uid=0, gid=0</c>. Defaults to <see langword="true"/>.</summary>
    public bool NormalizeOwnershipToRoot { get; set; } = true;
}

/// <summary>
/// Metadata returned after building a read-only Linux EROFS filesystem image.
/// </summary>
/// <param name="TotalBlocks">Total number of 4096-byte blocks in the image.</param>
/// <param name="TotalBytes">Total image size in bytes (<c>TotalBlocks * 4096</c>).</param>
/// <param name="InodeCount">Total number of EROFS inodes written.</param>
/// <param name="FileCount">Number of regular files written.</param>
/// <param name="DirectoryCount">Number of directories written.</param>
/// <param name="SymlinkCount">Number of symbolic links written.</param>
public sealed record ErofsBuildResult(
    uint TotalBlocks,
    long TotalBytes,
    int InodeCount,
    int FileCount,
    int DirectoryCount,
    int SymlinkCount);

/// <summary>
/// Pure-C# deterministic builder for Linux <b>EROFS</b> (<c>0xE0F5E1E2</c>) read-only filesystem images
/// (<c>EROFS_INODE_FLAT_PLAIN</c>, 4096-byte blocks, 64-byte extended inodes, lexicographically sorted
/// directory blocks) directly from a <see cref="UnixInMemoryFileSystem"/> with zero external native tools.
/// </summary>
/// <remarks>
/// Using an uncompressed block-aligned EROFS image on a read-only <c>virtio-blk</c> / NVMe volume lets the
/// Linux kernel demand-page only the 4 KiB pages actually executed at boot without decompressing hundreds of
/// megabytes of initramfs into tmpfs RAM.
/// </remarks>
public static class ErofsImageBuilder
{
    /// <summary>EROFS superblock magic (<c>0xE0F5E1E2</c>).</summary>
    public const uint SuperblockMagic = 0xE0F5E1E2u;

    /// <summary>EROFS block size in bytes (4096).</summary>
    public const int BlockSize = 4096;

    /// <summary>Base-2 log of <see cref="BlockSize"/> (12).</summary>
    public const byte BlockSizeBits = 12;

    /// <summary>Byte offset of <c>struct erofs_super_block</c> inside block 0.</summary>
    public const int SuperblockOffset = 1024;

    private const int InodeSlotSize = 32;
    private const int ExtendedInodeSize = 64;
    private const int DirentSize = 12;
    private const ushort FormatExtendedFlatPlain = 0x0001; // bit 0 = extended (64B), bits 1..3 = FLAT_PLAIN (0)

    private const ushort SIfReg = 0x8000;
    private const ushort SIfDir = 0x4000;
    private const ushort SIfLnk = 0xA000;

    private const byte FtRegFile = 1;
    private const byte FtDir = 2;
    private const byte FtSymlink = 7;

    /// <summary>
    /// Builds a deterministic EROFS image from <paramref name="fileSystem"/> and writes it atomically to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="fileSystem">Source in-memory Unix filesystem.</param>
    /// <param name="outputPath">Destination <c>.erofs</c> image path.</param>
    /// <param name="options">Optional EROFS build options.</param>
    /// <returns>Summary metadata of the written EROFS image.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="fileSystem"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="outputPath"/> is empty.</exception>
    /// <exception cref="InvalidDataException">Thrown when an unsupported filesystem entry type is encountered.</exception>
    public static ErofsBuildResult WriteToFile(
        UnixInMemoryFileSystem fileSystem,
        string outputPath,
        ErofsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string fullPath = Path.GetFullPath(outputPath);
        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPath = fullPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            ErofsBuildResult result;
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536))
            {
                result = WriteTo(fileSystem, fs, options);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return result;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            throw;
        }
    }

    /// <summary>
    /// Builds a deterministic EROFS image from <paramref name="fileSystem"/> and writes it sequentially to <paramref name="output"/>.
    /// </summary>
    /// <param name="fileSystem">Source in-memory Unix filesystem.</param>
    /// <param name="output">Writable destination stream.</param>
    /// <param name="options">Optional EROFS build options.</param>
    /// <returns>Summary metadata of the written EROFS image.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="fileSystem"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown when an unsupported filesystem entry type or oversized directory entry is encountered.</exception>
    public static ErofsBuildResult WriteTo(
        UnixInMemoryFileSystem fileSystem,
        Stream output,
        ErofsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(output);
        options ??= new ErofsBuildOptions();

        long unixSeconds = options.NormalizedTimestamp.ToUnixTimeSeconds();
        if (unixSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Timestamp must be at or after the Unix epoch.");
        }

        ulong mtime = (ulong)unixSeconds;

        // 1. Walk filesystem deterministically (BFS/DFS with UTF-8 byte-sorted children), assigning inodes and deduplicating hard links.
        var nodes = new List<InodeRecord>();
        var hardLinkMap = new Dictionary<UnixInode, InodeRecord>();
        var dirToNode = new Dictionary<UnixDirectory, InodeRecord>();
        int fileCount = 0;
        int dirCount = 0;
        int symlinkCount = 0;

        InodeRecord AllocateNode(UnixFileSystemEntry entry, byte fileType, ushort posixType)
        {
            int index = nodes.Count;
            ulong nid = (ulong)index * (ExtendedInodeSize / InodeSlotSize); // 2 slots per 64-byte extended inode
            var rec = new InodeRecord
            {
                Index = index,
                Nid = nid,
                Ino = (uint)(index + 1),
                FileType = fileType,
                Mode = (ushort)(posixType | ((ushort)entry.Mode & 0x0FFF)),
                Uid = options.NormalizeOwnershipToRoot ? 0u : entry.Uid,
                Gid = options.NormalizeOwnershipToRoot ? 0u : entry.Gid,
                Nlink = 1,
                Entry = entry,
            };
            nodes.Add(rec);
            return rec;
        }

        // Root directory MUST be inode 0 (root_nid = 0).
        InodeRecord rootNode = AllocateNode(fileSystem.RootDirectory, FtDir, SIfDir);
        rootNode.Nlink = 2; // "." and ".."
        dirToNode[fileSystem.RootDirectory] = rootNode;
        dirCount++;

        var dirQueue = new Queue<(UnixDirectory Dir, InodeRecord Node, InodeRecord Parent)>();
        dirQueue.Enqueue((fileSystem.RootDirectory, rootNode, rootNode));

        while (dirQueue.Count > 0)
        {
            var (dir, dirNode, parentNode) = dirQueue.Dequeue();
            var children = dir.Entries
                .Select(static e => (Entry: e, NameUtf8: Encoding.UTF8.GetBytes(e.Name)))
                .OrderBy(static x => x.NameUtf8, Utf8ByteArrayComparer.Instance)
                .ToList();

            var dirents = new List<(byte[] NameUtf8, ulong Nid, byte FileType)>(children.Count + 2)
            {
                ("."u8.ToArray(), dirNode.Nid, FtDir),
                (".."u8.ToArray(), parentNode.Nid, FtDir),
            };

            foreach (var (child, nameUtf8) in children)
            {
                InodeRecord childNode;
                switch (child)
                {
                    case UnixDirectory subDir:
                        childNode = AllocateNode(subDir, FtDir, SIfDir);
                        childNode.Nlink = 2;
                        dirNode.Nlink++;
                        dirToNode[subDir] = childNode;
                        dirCount++;
                        dirQueue.Enqueue((subDir, childNode, dirNode));
                        break;

                    case UnixFile regFile:
                        if (hardLinkMap.TryGetValue(regFile.Inode, out InodeRecord? existing))
                        {
                            childNode = existing;
                            childNode.Nlink++;
                        }
                        else
                        {
                            childNode = AllocateNode(regFile, FtRegFile, SIfReg);
                            childNode.FileContent = regFile.Content;
                            childNode.Size = (ulong)GetContentLength(regFile.Content);
                            hardLinkMap[regFile.Inode] = childNode;
                            fileCount++;
                        }
                        break;

                    case UnixSymbolicLink symLink:
                        childNode = AllocateNode(symLink, FtSymlink, SIfLnk);
                        byte[] targetBytes = Encoding.UTF8.GetBytes(symLink.Target);
                        childNode.InlinePayload = targetBytes;
                        childNode.Size = (ulong)targetBytes.Length;
                        symlinkCount++;
                        break;

                    default:
                        throw new InvalidDataException(
                            $"Unsupported EROFS filesystem entry kind '{child.FileKind}' at '{child.FullPath}'.");
                }

                dirents.Add((nameUtf8, childNode.Nid, childNode.FileType));
            }

            // Sort ALL entries including "." and ".." strictly in unsigned UTF-8 byte order (required by kernel erofs_namei binary search).
            dirents.Sort(static (a, b) => Utf8ByteArrayComparer.Instance.Compare(a.NameUtf8, b.NameUtf8));
            (byte[] dirBytes, ulong dirSize) = BuildDirectoryPayload(dirents);
            dirNode.InlinePayload = dirBytes;
            dirNode.Size = dirSize;
        }

        // 2. Compute deterministic block layout:
        //    Block 0: Superblock at offset 1024
        //    Blocks [1 .. 1 + inodeBlocks - 1]: Extended 64-byte inode table (meta_blkaddr = 1)
        //    Blocks [dataStartBlock .. totalBlocks - 1]: Contiguous 4096-byte data blocks for directories, symlinks, and regular files
        const uint metaBlkAddr = 1;
        long inodeTableBytes = (long)nodes.Count * ExtendedInodeSize;
        uint inodeBlocks = (uint)((inodeTableBytes + BlockSize - 1) / BlockSize);
        uint nextBlock = metaBlkAddr + inodeBlocks;

        foreach (InodeRecord node in nodes)
        {
            if (node.Size == 0)
            {
                node.RawBlkAddr = 0;
                node.BlockCount = 0;
            }
            else
            {
                node.RawBlkAddr = nextBlock;
                uint blocks = checked((uint)((node.Size + (BlockSize - 1)) / BlockSize));
                node.BlockCount = blocks;
                nextBlock = checked(nextBlock + blocks);
            }
        }

        uint totalBlocks = nextBlock;

        // 3. Write Block 0 (Superblock at byte offset 1024).
        byte[] blockBuf = ArrayPool<byte>.Shared.Rent(BlockSize);
        byte[] ioBuf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            Array.Clear(blockBuf, 0, BlockSize);
            Span<byte> sb = blockBuf.AsSpan(SuperblockOffset, 128);
            BinaryPrimitives.WriteUInt32LittleEndian(sb[0..4], SuperblockMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(sb[4..8], 0u); // checksum (unused when feature_compat = 0)
            BinaryPrimitives.WriteUInt32LittleEndian(sb[8..12], 0u); // feature_compat
            sb[12] = BlockSizeBits;
            sb[13] = 0; // sb_extslots
            BinaryPrimitives.WriteUInt16LittleEndian(sb[14..16], 0); // root_nid = 0
            BinaryPrimitives.WriteUInt64LittleEndian(sb[16..24], (ulong)nodes.Count); // inos
            BinaryPrimitives.WriteUInt64LittleEndian(sb[24..32], mtime); // build_time
            BinaryPrimitives.WriteUInt32LittleEndian(sb[32..36], 0u); // build_time_nsec
            BinaryPrimitives.WriteUInt32LittleEndian(sb[36..40], totalBlocks); // blocks
            BinaryPrimitives.WriteUInt32LittleEndian(sb[40..44], metaBlkAddr); // meta_blkaddr
            BinaryPrimitives.WriteUInt32LittleEndian(sb[44..48], 0u); // xattr_blkaddr

            // Deterministic 16-byte UUID derived from volume name, inode count, and block count.
            byte[] uuidSeed = Encoding.UTF8.GetBytes($"{options.VolumeName}|{nodes.Count}|{totalBlocks}|{mtime}");
            SHA256.HashData(uuidSeed).AsSpan(0, 16).CopyTo(sb[48..64]);

            byte[] volBytes = Encoding.UTF8.GetBytes(options.VolumeName ?? string.Empty);
            volBytes.AsSpan(0, Math.Min(16, volBytes.Length)).CopyTo(sb[64..80]);

            BinaryPrimitives.WriteUInt32LittleEndian(sb[80..84], 0u); // feature_incompat = 0
            output.Write(blockBuf, 0, BlockSize);

            // 4. Write Extended Inode Table (blocks 1 .. metaBlkAddr + inodeBlocks - 1).
            int inodeBufPos = 0;
            Array.Clear(blockBuf, 0, BlockSize);
            foreach (InodeRecord node in nodes)
            {
                if (inodeBufPos + ExtendedInodeSize > BlockSize)
                {
                    output.Write(blockBuf, 0, BlockSize);
                    Array.Clear(blockBuf, 0, BlockSize);
                    inodeBufPos = 0;
                }

                Span<byte> ino = blockBuf.AsSpan(inodeBufPos, ExtendedInodeSize);
                BinaryPrimitives.WriteUInt16LittleEndian(ino[0..2], FormatExtendedFlatPlain);
                BinaryPrimitives.WriteUInt16LittleEndian(ino[2..4], 0); // i_xattr_icount
                BinaryPrimitives.WriteUInt16LittleEndian(ino[4..6], node.Mode);
                BinaryPrimitives.WriteUInt16LittleEndian(ino[6..8], 0); // i_reserved
                BinaryPrimitives.WriteUInt64LittleEndian(ino[8..16], node.Size);
                BinaryPrimitives.WriteUInt32LittleEndian(ino[16..20], node.RawBlkAddr);
                BinaryPrimitives.WriteUInt32LittleEndian(ino[20..24], node.Ino);
                BinaryPrimitives.WriteUInt32LittleEndian(ino[24..28], node.Uid);
                BinaryPrimitives.WriteUInt32LittleEndian(ino[28..32], node.Gid);
                BinaryPrimitives.WriteUInt64LittleEndian(ino[32..40], mtime);
                BinaryPrimitives.WriteUInt32LittleEndian(ino[40..44], 0u); // i_mtime_nsec
                BinaryPrimitives.WriteUInt32LittleEndian(ino[44..48], node.Nlink);
                inodeBufPos += ExtendedInodeSize;
            }

            if (inodeBufPos > 0)
            {
                output.Write(blockBuf, 0, BlockSize);
            }

            // 5. Write contiguous 4096-byte data blocks for every non-empty node in exact block order.
            foreach (InodeRecord node in nodes)
            {
                if (node.BlockCount == 0)
                {
                    continue;
                }

                long expectedBytes = (long)node.BlockCount * BlockSize;
                long written = 0;

                if (node.InlinePayload is not null)
                {
                    output.Write(node.InlinePayload, 0, node.InlinePayload.Length);
                    written = node.InlinePayload.Length;
                }
                else if (node.FileContent is { } fc)
                {
                    if (fc.Data is byte[] rawBytes)
                    {
                        output.Write(rawBytes, 0, rawBytes.Length);
                        written = rawBytes.Length;
                    }
                    else
                    {
                        using var ms = new MemoryStream((int)Math.Min(node.Size, int.MaxValue));
                        fc.CopyTo(ms);
                        byte[] data = ms.GetBuffer();
                        int len = (int)ms.Length;
                        output.Write(data, 0, len);
                        written = len;
                    }
                }

                if (written > expectedBytes)
                {
                    throw new InvalidDataException($"EROFS payload overflow for inode {node.Ino}: wrote {written} > {expectedBytes}.");
                }

                long pad = expectedBytes - written;
                if (pad > 0)
                {
                    Array.Clear(blockBuf, 0, BlockSize);
                    while (pad > 0)
                    {
                        int chunk = (int)Math.Min(pad, BlockSize);
                        output.Write(blockBuf, 0, chunk);
                        pad -= chunk;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockBuf);
            ArrayPool<byte>.Shared.Return(ioBuf);
        }

        return new ErofsBuildResult(
            totalBlocks,
            (long)totalBlocks * BlockSize,
            nodes.Count,
            fileCount,
            dirCount,
            symlinkCount);
    }

    private static (byte[] PaddedOrRawBytes, ulong LogicalSize) BuildDirectoryPayload(
        List<(byte[] NameUtf8, ulong Nid, byte FileType)> dirents)
    {
        var blocks = new List<(byte[] Block, int UsedBytes)>();
        int cursor = 0;
        while (cursor < dirents.Count)
        {
            int start = cursor;
            int headerBytes = 0;
            int nameBytes = 0;
            while (cursor < dirents.Count)
            {
                int entryNameLen = dirents[cursor].NameUtf8.Length;
                if (entryNameLen == 0 || DirentSize + entryNameLen > BlockSize)
                {
                    throw new InvalidDataException($"Directory entry name length {entryNameLen} exceeds EROFS block size.");
                }

                if (headerBytes + DirentSize + nameBytes + entryNameLen > BlockSize)
                {
                    break;
                }

                headerBytes += DirentSize;
                nameBytes += entryNameLen;
                cursor++;
            }

            int count = cursor - start;
            byte[] block = new byte[BlockSize];
            int nameOffset = count * DirentSize;
            for (int i = 0; i < count; i++)
            {
                var (nameUtf8, nid, fileType) = dirents[start + i];
                Span<byte> de = block.AsSpan(i * DirentSize, DirentSize);
                BinaryPrimitives.WriteUInt64LittleEndian(de[0..8], nid);
                BinaryPrimitives.WriteUInt16LittleEndian(de[8..10], checked((ushort)nameOffset));
                de[10] = fileType;
                de[11] = 0;
                nameUtf8.CopyTo(block.AsSpan(nameOffset));
                nameOffset += nameUtf8.Length;
            }

            blocks.Add((block, nameOffset));
        }

        ulong logicalSize = (ulong)(blocks.Count - 1) * BlockSize + (ulong)blocks[^1].UsedBytes;
        byte[] result = new byte[blocks.Count * BlockSize];
        for (int b = 0; b < blocks.Count; b++)
        {
            blocks[b].Block.CopyTo(result.AsSpan(b * BlockSize));
        }

        return (result, logicalSize);
    }

    private static long GetContentLength(UnixFileContent content)
    {
        if (content.Data is byte[] rawBytes)
        {
            return rawBytes.Length;
        }

        using var ms = new MemoryStream();
        content.CopyTo(ms);
        return ms.Length;
    }

    private sealed class InodeRecord
    {
        public int Index;
        public ulong Nid;
        public uint Ino;
        public byte FileType;
        public ushort Mode;
        public uint Uid;
        public uint Gid;
        public uint Nlink;
        public ulong Size;
        public uint RawBlkAddr;
        public uint BlockCount;
        public UnixFileSystemEntry? Entry;
        public UnixFileContent? FileContent;
        public byte[]? InlinePayload;
    }

    private sealed class Utf8ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly Utf8ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return x.AsSpan().SequenceCompareTo(y.AsSpan());
        }
    }
}
