// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace XenoAtom.Melody.NetworkService;

/// <summary>An IPv4 address, with the arithmetic that DHCP needs.</summary>
/// <param name="Value">The address as a number, the first byte highest.</param>
internal readonly record struct IPv4(uint Value)
{
    /// <summary>The number of bytes of an address.</summary>
    public const int Length = 4;

    /// <summary>255.255.255.255: every computer on the cable.</summary>
    public static IPv4 Broadcast { get; } = new(uint.MaxValue);

    /// <summary>Gets whether this can be the address of one computer that is not this one: not 0.x.x.x, not the loopback, and below the multicast addresses.</summary>
    public bool IsUnicast => (Value >> 24) is > 0 and < 224 and not 127;

    /// <summary>Reads an address. The span has at least 4 bytes.</summary>
    public static IPv4 Read(ReadOnlySpan<byte> bytes) => new(BinaryPrimitives.ReadUInt32BigEndian(bytes));

    /// <summary>Writes the address. The span has at least 4 bytes.</summary>
    public void Write(Span<byte> bytes) => BinaryPrimitives.WriteUInt32BigEndian(bytes, Value);

    /// <summary>Reads the usual notation with four decimal numbers, and nothing else: <see cref="IPAddress"/> also takes <c>10.1</c> and <c>0x0a.0.0.1</c>.</summary>
    public static bool TryParse(string? text, out IPv4 address)
    {
        address = default;
        if (!IPAddress.TryParse(text, out IPAddress? parsed) || parsed.ToString() != text || !TryConvert(parsed, out address)) return false;
        return true;
    }

    /// <summary>Converts an address of .NET, if it is IPv4.</summary>
    public static bool TryConvert(IPAddress? address, out IPv4 result)
    {
        Span<byte> bytes = stackalloc byte[Length];
        result = default;
        if (address is null || !address.TryWriteBytes(bytes, out int written) || written != Length) return false;
        result = Read(bytes);
        return true;
    }

    /// <summary>Reads a mask such as 255.255.255.0.</summary>
    /// <returns>The length of the prefix, or <see langword="false"/> when the ones are not all at the start.</returns>
    public static bool TryGetPrefixLength(IPv4 mask, out int prefixLength)
    {
        prefixLength = 32 - uint.TrailingZeroCount(mask.Value) is var length and <= 32 ? (int)length : 0;
        return mask.Value == GetMask(prefixLength);
    }

    /// <summary>Gets whether another address is in the same network.</summary>
    public bool IsInNetworkOf(IPv4 other, int prefixLength) => ((Value ^ other.Value) & GetMask(prefixLength)) == 0;

    /// <summary>Gets whether a computer can have the address in a network of this size. The first and the last address stand for the whole network.</summary>
    public bool IsHost(int prefixLength)
    {
        uint host = Value & ~GetMask(prefixLength);
        return prefixLength >= 31 || (host != 0 && host != ~GetMask(prefixLength));
    }

    /// <summary>Converts to an address of .NET.</summary>
    public IPAddress ToIPAddress()
    {
        Span<byte> bytes = stackalloc byte[Length];
        Write(bytes);
        return new IPAddress(bytes);
    }

    /// <inheritdoc />
    public override string ToString() => $"{Value >> 24}.{(Value >> 16) & 0xFF}.{(Value >> 8) & 0xFF}.{Value & 0xFF}";

    private static uint GetMask(int prefixLength) => prefixLength == 0 ? 0 : uint.MaxValue << (32 - prefixLength);
}
