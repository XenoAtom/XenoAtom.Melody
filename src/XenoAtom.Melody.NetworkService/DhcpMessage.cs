// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net.NetworkInformation;

namespace XenoAtom.Melody.NetworkService;

/// <summary>What a DHCP message says (option 53).</summary>
internal enum DhcpMessageType : byte
{
    Discover = 1,
    Offer = 2,
    Request = 3,
    Decline = 4,
    Ack = 5,
    Nak = 6,
    Release = 7,
    Inform = 8,
}

/// <summary>The options that this client knows (RFC 2132).</summary>
internal enum DhcpOption : byte
{
    Pad = 0,
    SubnetMask = 1,
    Router = 3,
    DnsServers = 6,
    HostName = 12,
    Mtu = 26,
    TimeServers = 42,
    RequestedAddress = 50,
    LeaseTime = 51,
    Overload = 52,
    MessageType = 53,
    Server = 54,
    RequestedOptions = 55,
    MaxMessageLength = 57,
    RenewalTime = 58,
    RebindingTime = 59,
    End = 255,
}

/// <summary>
/// A DHCP message (RFC 2131), for the client and for the servers of the tests. Anybody on the cable can send one, so <see cref="TryParse"/> trusts no length, and what an option contains
/// is only checked by the one who uses it.
/// </summary>
internal sealed class DhcpMessage
{
    /// <summary>The longest message that is read. The largest packet of an Ethernet is shorter.</summary>
    public const int MaxLength = 1500;

    private const int HardwareAddressLength = 6;
    private const int ServerNameOffset = 44;
    private const int FileOffset = 108;
    private const int CookieOffset = 236;
    private const int OptionsOffset = 240;
    private const int MinLength = 300; // Of BOOTP. Some servers and relays drop a shorter one.
    private const uint Cookie = 0x63825363;
    private const byte Ethernet = 1;
    private const ushort BroadcastFlag = 0x8000;

    private readonly Dictionary<DhcpOption, byte[]> _options = [];

    /// <summary>Gets whether a server has sent the message.</summary>
    public bool IsFromServer { get; init; }

    /// <summary>Gets what the message says.</summary>
    public required DhcpMessageType Type { get; init; }

    /// <summary>Gets the random number that connects an answer with its question.</summary>
    public uint TransactionId { get; init; }

    /// <summary>Gets for how many seconds the client has tried.</summary>
    public ushort Seconds { get; init; }

    /// <summary>Gets whether the client can only receive an answer to everybody, because it has no address yet.</summary>
    public bool IsBroadcast { get; init; }

    /// <summary>Gets the address that the client has and uses.</summary>
    public IPv4 ClientAddress { get; init; }

    /// <summary>Gets the address that the server gives to the client.</summary>
    public IPv4 YourAddress { get; init; }

    /// <summary>Gets the hardware address of the client.</summary>
    public required PhysicalAddress HardwareAddress { get; init; }

    /// <summary>Gets the bytes of an option.</summary>
    /// <returns>The bytes, or an empty span when the message does not have the option.</returns>
    public ReadOnlySpan<byte> GetOption(DhcpOption option) => _options.GetValueOrDefault(option);

    /// <summary>Reads an option with a number of 4 bytes.</summary>
    public bool TryGetNumber(DhcpOption option, out uint value) => BinaryPrimitives.TryReadUInt32BigEndian(GetOption(option), out value);

    /// <summary>Reads an option with one address. When it has several, this is the first.</summary>
    public bool TryGetAddress(DhcpOption option, out IPv4 address)
    {
        bool isFound = TryGetNumber(option, out uint value);
        address = new IPv4(value);
        return isFound;
    }

    /// <summary>Adds an option of at most 255 bytes.</summary>
    public DhcpMessage With(DhcpOption option, params ReadOnlySpan<byte> value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, byte.MaxValue);
        _options[option] = value.ToArray();
        return this;
    }

    /// <summary>Adds an option with a number of 4 bytes.</summary>
    public DhcpMessage With(DhcpOption option, uint value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return With(option, bytes);
    }

    /// <summary>Adds an option with addresses.</summary>
    public DhcpMessage With(DhcpOption option, params ReadOnlySpan<IPv4> addresses)
    {
        byte[] bytes = new byte[addresses.Length * IPv4.Length];
        for (int i = 0; i < addresses.Length; i++) addresses[i].Write(bytes.AsSpan(i * IPv4.Length));
        return With(option, bytes);
    }

    /// <summary>Writes the message.</summary>
    public byte[] ToBytes()
    {
        byte[] bytes = new byte[Math.Max(MinLength, OptionsOffset + 3 + _options.Values.Sum(static value => 2 + value.Length) + 1)];
        bytes[0] = IsFromServer ? (byte)2 : (byte)1;
        bytes[1] = Ethernet;
        bytes[2] = HardwareAddressLength;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), Seconds);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10), IsBroadcast ? BroadcastFlag : (ushort)0);
        ClientAddress.Write(bytes.AsSpan(12));
        YourAddress.Write(bytes.AsSpan(16));
        HardwareAddress.GetAddressBytes().CopyTo(bytes, 28);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(CookieOffset), Cookie);

        int position = OptionsOffset;
        Append(DhcpOption.MessageType, [(byte)Type]);
        foreach ((DhcpOption option, byte[] value) in _options) Append(option, value);
        bytes[position] = (byte)DhcpOption.End;
        return bytes;

        void Append(DhcpOption option, ReadOnlySpan<byte> value)
        {
            bytes[position++] = (byte)option;
            bytes[position++] = (byte)value.Length;
            value.CopyTo(bytes.AsSpan(position));
            position += value.Length;
        }
    }

    /// <summary>Reads a message.</summary>
    /// <param name="packet">The content of a UDP packet.</param>
    /// <param name="message">The message.</param>
    /// <returns><see langword="false"/> when it is not a complete DHCP message for an Ethernet card.</returns>
    public static bool TryParse(ReadOnlySpan<byte> packet, [NotNullWhen(true)] out DhcpMessage? message)
    {
        message = null;
        if (packet.Length is < OptionsOffset or > MaxLength || packet[0] is not (1 or 2) || packet[1] != Ethernet || packet[2] != HardwareAddressLength
            || BinaryPrimitives.ReadUInt32BigEndian(packet[CookieOffset..]) != Cookie) return false;

        var options = new Dictionary<DhcpOption, byte[]>();
        if (!TryReadOptions(packet[OptionsOffset..], options)) return false;

        // A server without enough space writes options into the fields for the name of a file and of the server.
        byte overload = options.GetValueOrDefault(DhcpOption.Overload) is [var value] ? value : (byte)0;
        if ((overload & 1) != 0 && !TryReadOptions(packet[FileOffset..CookieOffset], options)) return false;
        if ((overload & 2) != 0 && !TryReadOptions(packet[ServerNameOffset..FileOffset], options)) return false;
        if (!options.Remove(DhcpOption.MessageType, out byte[]? type) || type is not [>= (byte)DhcpMessageType.Discover and <= (byte)DhcpMessageType.Inform]) return false;

        message = new DhcpMessage
        {
            IsFromServer = packet[0] == 2,
            Type = (DhcpMessageType)type[0],
            TransactionId = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]),
            Seconds = BinaryPrimitives.ReadUInt16BigEndian(packet[8..]),
            IsBroadcast = (BinaryPrimitives.ReadUInt16BigEndian(packet[10..]) & BroadcastFlag) != 0,
            ClientAddress = IPv4.Read(packet[12..]),
            YourAddress = IPv4.Read(packet[16..]),
            HardwareAddress = new PhysicalAddress(packet.Slice(28, HardwareAddressLength).ToArray()),
        };
        foreach ((DhcpOption option, byte[] content) in options) message._options.Add(option, content);
        return true;
    }

    // The end is always marked, so options without an end were cut.
    private static bool TryReadOptions(ReadOnlySpan<byte> bytes, Dictionary<DhcpOption, byte[]> options)
    {
        while (!bytes.IsEmpty)
        {
            var option = (DhcpOption)bytes[0];
            if (option == DhcpOption.End) return true;
            if (option == DhcpOption.Pad)
            {
                bytes = bytes[1..];
                continue;
            }

            if (bytes.Length < 2 || bytes.Length < 2 + bytes[1]) return false;
            options.TryAdd(option, bytes.Slice(2, bytes[1]).ToArray()); // The first one counts.
            bytes = bytes[(2 + bytes[1])..];
        }

        return false;
    }
}
