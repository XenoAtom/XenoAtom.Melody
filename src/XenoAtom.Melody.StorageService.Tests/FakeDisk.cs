// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>A disk in memory. Only the blocks that were written use some, so a large one costs nothing.</summary>
internal sealed class FakeDisk(long bytes)
{
    private const int BlockSize = 4096;

    private readonly SortedDictionary<long, byte[]> _blocks = [];

    private long Size => bytes;

    /// <summary>Opens it.</summary>
    /// <param name="badByte">The byte that cannot be read.</param>
    internal Stream Open(long badByte) => new DiskStream(this, badByte);

    /// <summary>Gets a text that changes with each byte.</summary>
    internal string GetHash()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        lock (_blocks)
        {
            foreach ((long index, byte[] block) in _blocks)
            {
                if (!block.AsSpan().ContainsAnyExcept((byte)0)) continue; // It reads the same as one that was never written.
                hash.AppendData(BitConverter.GetBytes(index));
                hash.AppendData(block);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class DiskStream(FakeDisk disk, long badByte) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => true;

        public override long Length { get; } = disk.Size;

        public override long Position { get; set; }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            buffer = buffer[..(int)Math.Clamp(Length - Position, 0, buffer.Length)];
            if (Position <= badByte && badByte < Position + buffer.Length) throw new IOException("Input/output error");
            buffer.Clear();
            lock (disk._blocks)
            {
                for (int done = 0; done < buffer.Length;)
                {
                    int start = (int)((Position + done) % BlockSize), count = Math.Min(BlockSize - start, buffer.Length - done);
                    if (disk._blocks.TryGetValue((Position + done) / BlockSize, out byte[]? block)) block.AsSpan(start, count).CopyTo(buffer[done..]);
                    done += count;
                }
            }
            Position += buffer.Length;
            return buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > Length) throw new IOException("No space left on device");
            lock (disk._blocks)
            {
                for (int done = 0; done < buffer.Length;)
                {
                    int start = (int)((Position + done) % BlockSize), count = Math.Min(BlockSize - start, buffer.Length - done);
                    long index = (Position + done) / BlockSize;
                    if (!disk._blocks.TryGetValue(index, out byte[]? block)) disk._blocks.Add(index, block = new byte[BlockSize]);
                    buffer.Slice(done, count).CopyTo(block.AsSpan(start));
                    done += count;
                }
            }
            Position += buffer.Length;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
