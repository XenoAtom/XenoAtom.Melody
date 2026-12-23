using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Reads the messages of one Netlink datagram, without trust in any length.
/// </summary>
public ref struct NetlinkMessageReader
{
    private ReadOnlySpan<byte> _rest;

    /// <summary>Initializes a reader.</summary>
    /// <param name="datagram">The bytes of one datagram.</param>
    public NetlinkMessageReader(ReadOnlySpan<byte> datagram) => _rest = datagram;

    /// <summary>
    /// Gets a value indicating whether the reader stopped because the rest of the datagram is not a message.
    /// </summary>
    public bool IsMalformed { get; private set; }

    /// <summary>Reads the next message.</summary>
    /// <param name="header">The header of the message.</param>
    /// <param name="payload">What follows the header.</param>
    /// <returns><see langword="false"/> at the end of the datagram, or when <see cref="IsMalformed"/> is <see langword="true"/>.</returns>
    public bool TryRead(out NlMsgHdr header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (_rest.IsEmpty) return false;

        if (!MemoryMarshal.TryRead(_rest, out header) || header.Length < Unsafe.SizeOf<NlMsgHdr>() || header.Length > (uint)_rest.Length)
        {
            IsMalformed = true;
            _rest = default;
            return false;
        }

        var length = (int)header.Length;
        payload = _rest[Unsafe.SizeOf<NlMsgHdr>()..length];
        _rest = _rest[Math.Min(NlMsgHdr.Align(length), _rest.Length)..];
        return true;
    }
}

/// <summary>
/// Reads the attributes (<c>struct rtattr</c>) of an rtnetlink message, without trust in any length.
/// </summary>
public ref struct RtAttrReader
{
    // NLA_F_NESTED and NLA_F_NET_BYTEORDER.
    private const ushort TypeMask = 0x3FFF;

    private ReadOnlySpan<byte> _rest;

    /// <summary>Initializes a reader.</summary>
    /// <param name="attributes">The bytes after the fixed part of the message.</param>
    public RtAttrReader(ReadOnlySpan<byte> attributes) => _rest = attributes;

    /// <summary>
    /// Gets a value indicating whether the reader stopped because the rest is not an attribute.
    /// </summary>
    public bool IsMalformed { get; private set; }

    /// <summary>Reads the next attribute.</summary>
    /// <param name="type">The type of the attribute, without its flags.</param>
    /// <param name="value">The value of the attribute.</param>
    /// <returns><see langword="false"/> at the end, or when <see cref="IsMalformed"/> is <see langword="true"/>.</returns>
    public bool TryRead(out ushort type, out ReadOnlySpan<byte> value)
    {
        type = 0;
        value = default;
        if (_rest.IsEmpty) return false;

        if (!MemoryMarshal.TryRead(_rest, out RtAttr attribute) || attribute.Length < Unsafe.SizeOf<RtAttr>() || attribute.Length > _rest.Length)
        {
            IsMalformed = true;
            _rest = default;
            return false;
        }

        type = (ushort)(attribute.Type & TypeMask);
        value = _rest[Unsafe.SizeOf<RtAttr>()..attribute.Length];
        _rest = _rest[Math.Min(RtAttr.Align(attribute.Length), _rest.Length)..];
        return true;
    }
}

/// <summary>
/// Writes one rtnetlink request.
/// </summary>
internal ref struct RtNetlinkRequest
{
    private readonly Span<byte> _buffer;
    private int _length;

    public RtNetlinkRequest(Span<byte> buffer, ushort type, NetlinkMessageFlags flags, uint sequence)
    {
        _buffer = buffer;
        _buffer.Clear();
        Append(new NlMsgHdr { Type = type, Flags = flags | NetlinkMessageFlags.Request, Seq = sequence });
    }

    public void Append<T>(T value) where T : unmanaged
    {
        MemoryMarshal.Write(_buffer[_length..], value);
        _length += NlMsgHdr.Align(Unsafe.SizeOf<T>());
    }

    public void AppendAttribute(ushort type, scoped ReadOnlySpan<byte> value)
    {
        Append(new RtAttr { Type = type, Length = (ushort)(Unsafe.SizeOf<RtAttr>() + value.Length) });
        value.CopyTo(_buffer[_length..]);
        _length += RtAttr.Align(value.Length);
    }

    public void AppendAttribute(ushort type, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        AppendAttribute(type, bytes);
    }

    /// <summary>Gets the complete request, with its length in the header.</summary>
    public readonly ReadOnlySpan<byte> Complete()
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)_length);
        return _buffer[.._length];
    }
}
