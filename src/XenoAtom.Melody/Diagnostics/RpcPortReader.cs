// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>What a frame of the port for calls means.</summary>
internal enum RpcPortFrameKind
{
    /// <summary>
    /// Begins a session, in which no connection exists yet. The PC sends it with a new number, and System answers with the same one. System also sends it with 0 when it has started:
    /// then all connections have ended, and the PC begins the next session.
    /// </summary>
    Session = 0,

    /// <summary>The PC opens a connection. The content is the contract and its major version, such as <c>melody.log 1</c>.</summary>
    Open = 1,

    /// <summary>One message of a connection, in one of both directions.</summary>
    Message = 2,

    /// <summary>One side has closed the connection.</summary>
    Close = 3,
}

/// <summary>A frame of the port for calls.</summary>
/// <param name="Kind">What it means.</param>
/// <param name="Number">The number of the connection, which the PC counts up and never uses again. In a <see cref="RpcPortFrameKind.Session"/> it is the number of the session.</param>
/// <param name="Content">The content. It is only valid until the next call of the reader.</param>
internal readonly record struct RpcPortFrame(RpcPortFrameKind Kind, uint Number, ReadOnlyMemory<byte> Content);

/// <summary>
/// Reads the frames of the port <c>org.xenoatom.melody.rpc</c>, over which the PC calls the services of a VM. Several connections share it.
/// </summary>
/// <remarks>
/// When one side starts again, the other one can have sent half of a frame. So each frame begins with a mark that no message contains, because it is not valid UTF-8, and the reader
/// looks for the next one after anything that is not a frame.
/// </remarks>
internal sealed class RpcPortReader
{
    /// <summary>The name of the port.</summary>
    internal const string PortName = "org.xenoatom.melody.rpc";

    internal const int HeaderSize = 16;

    /// <summary>The largest content. A message of JSON-RPC has at most 64 KiB.</summary>
    internal const int MaxContentSize = 64 * 1024;

    // 0xFF 'r' 'p' 'c'
    private static ReadOnlySpan<byte> Mark => [0xFF, 0x72, 0x70, 0x63];

    private readonly byte[] _buffer = new byte[2 * (HeaderSize + MaxContentSize)];
    private int _start, _end;

    /// <summary>Gets where the next bytes go. It is never empty after <see cref="TryRead"/> has returned <see langword="false"/>.</summary>
    internal Memory<byte> GetFreeBuffer()
    {
        if (_start > 0)
        {
            _buffer.AsSpan(_start.._end).CopyTo(_buffer);
            _end -= _start;
            _start = 0;
        }
        return _buffer.AsMemory(_end);
    }

    /// <summary>Adds bytes that were written to <see cref="GetFreeBuffer"/>.</summary>
    internal void Advance(int count) => _end += count;

    /// <summary>Forgets what was read.</summary>
    internal void Clear() => _start = _end = 0;

    /// <summary>Gets the next frame.</summary>
    /// <returns><see langword="false"/> when more bytes are needed.</returns>
    internal bool TryRead(out RpcPortFrame frame)
    {
        frame = default;
        while (true)
        {
            ReadOnlySpan<byte> bytes = _buffer.AsSpan(_start.._end);
            int mark = bytes.IndexOf(Mark);
            if (mark < 0)
            {
                // The mark can be cut.
                _start = Math.Max(_start, _end - (Mark.Length - 1));
                return false;
            }

            _start += mark;
            bytes = bytes[mark..];
            if (bytes.Length < HeaderSize) return false;
            uint kind = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
            uint number = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
            if (kind > (uint)RpcPortFrameKind.Close || size > MaxContentSize)
            {
                _start += Mark.Length;
                continue;
            }

            // Before it waits for more: the rest of this frame may never come. In the header only a whole mark tells it, because a number can contain the byte 0xFF.
            int length = HeaderSize + (int)size;
            ReadOnlySpan<byte> present = bytes[..Math.Min(length, bytes.Length)];
            int next = present[1..].IndexOf(Mark);
            if (next < 0 && present[HeaderSize..].IndexOf(Mark[0]) is >= 0 and int first) next = HeaderSize - 1 + first;
            if (next >= 0)
            {
                _start += 1 + next;
                continue;
            }
            if (bytes.Length < length) return false;

            frame = new RpcPortFrame((RpcPortFrameKind)kind, number, _buffer.AsMemory(_start + HeaderSize, (int)size));
            _start += length;
            return true;
        }
    }

    /// <summary>Creates the bytes of a frame.</summary>
    /// <exception cref="ArgumentException">The content is larger than <see cref="MaxContentSize"/>.</exception>
    internal static byte[] Encode(RpcPortFrameKind kind, uint number, ReadOnlySpan<byte> content = default)
    {
        if (content.Length > MaxContentSize) throw new ArgumentException($"A frame has at most {MaxContentSize} bytes.", nameof(content));
        byte[] frame = new byte[HeaderSize + content.Length];
        Mark.CopyTo(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), number);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)content.Length);
        content.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }
}
