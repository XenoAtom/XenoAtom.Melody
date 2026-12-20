// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;

namespace XenoAtom.Melody.Ipc;

/// <summary>
/// Explicit fixed-width, little-endian binary wire header prepended to every <see cref="SeqPacketChannel"/> packet.
/// Never relies on unmanaged struct casting across IPC boundaries.
/// </summary>
public readonly record struct SeqPacketHeader
{
    /// <summary>Fixed byte size of a serialized <see cref="SeqPacketHeader"/> (28 bytes).</summary>
    public const int SerializedSize = 28;

    /// <summary>4-byte ASCII magic signature (<c>"MEL1"</c> = <c>0x314C454Du</c> little-endian).</summary>
    public const uint WireMagic = 0x314C454Du;

    /// <summary>Current supported wire protocol version.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>
    /// Initializes a new <see cref="SeqPacketHeader"/>.
    /// </summary>
    /// <param name="version">Wire protocol version (must be <see cref="CurrentVersion"/>).</param>
    /// <param name="messageType">Application-defined message type code.</param>
    /// <param name="flags">Protocol flags bitmask.</param>
    /// <param name="payloadLength">Exact byte length of the payload following this header.</param>
    /// <param name="correlationId">Caller-assigned correlation or transfer ID.</param>
    /// <param name="expectedFdCount">Exact number of <c>SCM_RIGHTS</c> descriptors expected with this packet.</param>
    /// <param name="reserved">Reserved field; must be 0 in protocol version 1.</param>
    public SeqPacketHeader(
        ushort version,
        ushort messageType,
        uint flags,
        uint payloadLength,
        ulong correlationId,
        ushort expectedFdCount,
        ushort reserved = 0)
    {
        Version = version;
        MessageType = messageType;
        Flags = flags;
        PayloadLength = payloadLength;
        CorrelationId = correlationId;
        ExpectedFdCount = expectedFdCount;
        Reserved = reserved;
    }

    /// <summary>Gets the wire protocol version.</summary>
    public ushort Version { get; }

    /// <summary>Gets the message type identifier.</summary>
    public ushort MessageType { get; }

    /// <summary>Gets the message flags bitmask.</summary>
    public uint Flags { get; }

    /// <summary>Gets the exact payload byte length following the 28-byte header.</summary>
    public uint PayloadLength { get; }

    /// <summary>Gets the request/response correlation identifier.</summary>
    public ulong CorrelationId { get; }

    /// <summary>Gets the exact expected number of <c>SCM_RIGHTS</c> file descriptors.</summary>
    public ushort ExpectedFdCount { get; }

    /// <summary>Gets the reserved field (must be 0 in v1).</summary>
    public ushort Reserved { get; }

    /// <summary>
    /// Encodes this header into <paramref name="destination"/> in explicit little-endian byte order.
    /// </summary>
    /// <param name="destination">Destination buffer of at least <see cref="SerializedSize"/> bytes.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="destination"/> is smaller than <see cref="SerializedSize"/>.</exception>
    public void Write(Span<byte> destination)
    {
        if (destination.Length < SerializedSize)
        {
            throw new ArgumentException($"Header buffer must be at least {SerializedSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), WireMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), MessageType);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12, 4), PayloadLength);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(16, 8), CorrelationId);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(24, 2), ExpectedFdCount);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(26, 2), Reserved);
    }

    /// <summary>
    /// Decodes and validates a <see cref="SeqPacketHeader"/> from <paramref name="source"/>.
    /// </summary>
    /// <param name="source">Received packet prefix of at least <see cref="SerializedSize"/> bytes.</param>
    /// <param name="maxPayloadBytes">Maximum allowed payload length.</param>
    /// <param name="maxFds">Maximum allowed descriptor count.</param>
    /// <param name="header">Receives the decoded header on success.</param>
    /// <returns><see langword="true"/> if magic, version, reserved bits, and bounds are all valid; otherwise <see langword="false"/>.</returns>
    public static bool TryRead(
        ReadOnlySpan<byte> source,
        int maxPayloadBytes,
        int maxFds,
        out SeqPacketHeader header)
    {
        header = default;
        if (source.Length < SerializedSize)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        if (magic != WireMagic)
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(4, 2));
        if (version != CurrentVersion)
        {
            return false;
        }

        ushort messageType = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(6, 2));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(8, 4));
        uint payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(12, 4));
        ulong correlationId = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8));
        ushort expectedFdCount = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(24, 2));
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(26, 2));

        if (reserved != 0 || payloadLength > (uint)maxPayloadBytes || expectedFdCount > maxFds)
        {
            return false;
        }

        header = new SeqPacketHeader(version, messageType, flags, payloadLength, correlationId, expectedFdCount, reserved);
        return true;
    }
}
