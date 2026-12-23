// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// An IP packet that a machine sent to its cable.
/// </summary>
/// <param name="Source">Who sent it.</param>
/// <param name="Destination">Who gets it.</param>
/// <param name="Protocol">6 for TCP, 17 for UDP, 58 for ICMPv6.</param>
/// <param name="HopLimit">How many routers may still pass it on.</param>
/// <param name="Content">What follows the IP header.</param>
/// <param name="Frame">The complete Ethernet frame.</param>
internal sealed record WirePacket(IPAddress Source, IPAddress Destination, byte Protocol, byte HopLimit, byte[] Content, byte[] Frame)
{
    internal const byte Tcp = 6, Udp = 17, Icmp6 = 58;

    /// <summary>Gets the content of a UDP packet.</summary>
    internal byte[] Payload => Content[8..];

    /// <summary>Gets the hardware address of the receiver.</summary>
    internal byte[] DestinationCard => Frame[..6];

    /// <summary>Gets the hardware address of the sender.</summary>
    internal byte[] SourceCard => Frame[6..12];

    /// <summary>Gets whether the checksum is right, which includes the addresses.</summary>
    internal bool HasRightChecksum => WirePc.GetChecksum(Source, Destination, Protocol, Content) == 0;

    /// <summary>Gets whether it is a UDP packet from one port to another.</summary>
    internal bool IsUdp(int sourcePort, int destinationPort) => Protocol == Udp && Content.Length >= 8
        && BinaryPrimitives.ReadUInt16BigEndian(Content) == sourcePort && BinaryPrimitives.ReadUInt16BigEndian(Content.AsSpan(2)) == destinationPort;

    /// <summary>Reads a frame.</summary>
    /// <returns><see langword="null"/> when it is something else than an IP packet, such as ARP.</returns>
    internal static WirePacket? TryRead(byte[] frame) => BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(12)) switch
    {
        0x0800 => new(new(frame.AsSpan(26, 4)), new(frame.AsSpan(30, 4)), frame[23], frame[22], frame[(14 + ((frame[14] & 15) * 4))..(14 + BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(16)))], frame),
        0x86DD => new(new(frame.AsSpan(22, 16)), new(frame.AsSpan(38, 16)), frame[20], frame[21], frame[54..(54 + BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(18)))], frame),
        _ => null,
    };
}

/// <summary>
/// Another computer at the cable of a machine. It knows as much of the protocols as the tests need, written by hand from their documents and without any code of Melody: so a test does not
/// believe a fault that both sides have.
/// </summary>
/// <param name="wire">The cable.</param>
internal sealed class WirePc(VmWire wire)
{
    /// <summary>The addresses of this computer, and the one that it gives to the machine as a router.</summary>
    internal static readonly IPAddress IPv6 = IPAddress.Parse("fe80::1"), IPv4 = IPAddress.Parse("10.0.2.2"), MachineIPv4 = IPAddress.Parse("10.0.2.15");

    private static readonly byte[] s_card = [2, 0, 0, 0, 0, 1], s_everybody = [255, 255, 255, 255, 255, 255];

    /// <summary>
    /// Gets or sets whether it is a router, which answers the question for an address (RFC 2131).
    /// </summary>
    internal bool IsRouter { get; set; }

    /// <summary>
    /// Waits for a packet of the machine, and answers meanwhile what a computer has to answer.
    /// </summary>
    internal async Task<WirePacket> ReceiveAsync(Func<WirePacket, bool> isRight, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (WirePacket.TryRead(await wire.ReceiveAsync(cancellationToken)) is not { } packet) continue;
            if (packet is { Protocol: WirePacket.Icmp6, Content: [135, ..] } && packet.Content.AsSpan(8, 16).SequenceEqual(IPv6.GetAddressBytes()) && !packet.Source.Equals(IPAddress.IPv6Any))
            {
                // The machine asks who has the address of this computer (RFC 4861, section 4.4).
                await SendAsync(packet.SourceCard, IPv6, packet.Source, WirePacket.Icmp6, [136, 0, 0, 0, 0x60, 0, 0, 0, .. IPv6.GetAddressBytes(), 2, 1, .. s_card], 2, cancellationToken);
            }
            else if (IsRouter && packet.IsUdp(68, 67))
            {
                await SendUdpAsync(s_everybody, IPv4, IPAddress.Broadcast, 67, 68, AnswerDhcp(packet.Payload), cancellationToken);
            }

            if (isRight(packet)) return packet;
        }
    }

    /// <summary>Sends a UDP packet to a group, from the address of this computer of the same kind.</summary>
    internal Task SendToGroupAsync(IPAddress group, int port, byte[] payload, CancellationToken cancellationToken)
    {
        byte[] address = group.GetAddressBytes();
        return address.Length == 4
            ? SendUdpAsync([1, 0, 0x5E, (byte)(address[1] & 127), address[2], address[3]], IPv4, group, port, port, payload, cancellationToken)
            : SendUdpAsync([0x33, 0x33, .. address[12..]], IPv6, group, port, port, payload, cancellationToken);
    }

    /// <summary>Begins a TCP connection, or ends it at once.</summary>
    internal Task SendTcpAsync(byte[] card, IPAddress machine, int sourcePort, int port, bool isEnd, CancellationToken cancellationToken) =>
        SendAsync(card, IPv6, machine, WirePacket.Tcp, [.. Number(sourcePort), .. Number(port), 0, 0, 0, (byte)(isEnd ? 1 : 0), 0, 0, 0, 0, 5 << 4, (byte)(isEnd ? 4 : 2), 255, 255, 0, 0, 0, 0], 16, cancellationToken);

    /// <summary>Gets the checksum of the internet (RFC 1071) over the addresses and the content. It is 0 when the content has the right one.</summary>
    internal static ushort GetChecksum(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> content) =>
        GetChecksum([.. source.GetAddressBytes(), .. destination.GetAddressBytes(), 0, protocol, .. Number(content.Length), .. content]);

    private static ushort GetChecksum(ReadOnlySpan<byte> bytes)
    {
        uint sum = 0;
        for (int i = 0; i < bytes.Length; i++) sum += (i & 1) == 0 ? (uint)bytes[i] << 8 : bytes[i];
        while (sum > 0xFFFF) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    private Task SendUdpAsync(byte[] card, IPAddress source, IPAddress destination, int sourcePort, int destinationPort, byte[] payload, CancellationToken cancellationToken) =>
        SendAsync(card, source, destination, WirePacket.Udp, [.. Number(sourcePort), .. Number(destinationPort), .. Number(payload.Length + 8), 0, 0, .. payload], 6, cancellationToken);

    private Task SendAsync(byte[] card, IPAddress source, IPAddress destination, byte protocol, byte[] content, int checksumOffset, CancellationToken cancellationToken)
    {
        BinaryPrimitives.WriteUInt16BigEndian(content.AsSpan(checksumOffset), GetChecksum(source, destination, protocol, content));
        byte[] header;
        if (source.AddressFamily == AddressFamily.InterNetworkV6)
        {
            header = [0x60, 0, 0, 0, .. Number(content.Length), protocol, 255, .. source.GetAddressBytes(), .. destination.GetAddressBytes()];
        }
        else
        {
            header = [0x45, 0, .. Number(content.Length + 20), 0, 0, 0, 0, 255, protocol, 0, 0, .. source.GetAddressBytes(), .. destination.GetAddressBytes()];
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), GetChecksum(header));
        }

        return wire.SendAsync((byte[])[.. card, .. s_card, .. (source.AddressFamily == AddressFamily.InterNetworkV6 ? (byte[])[0x86, 0xDD] : [8, 0]), .. header, .. content], cancellationToken);
    }

    /// <summary>Offers the address, or gives it. The number and the card of the question are in the answer.</summary>
    private static byte[] AnswerDhcp(byte[] question)
    {
        int type = question.AsSpan(240).IndexOf((ReadOnlySpan<byte>)[53, 1]) + 242;
        byte[] header = question[..236];
        header[0] = 2;
        header.AsSpan(12, 4).Clear();
        MachineIPv4.GetAddressBytes().CopyTo(header, 16);
        return
        [
            .. header, 0x63, 0x82, 0x53, 0x63, 53, 1, (byte)(question[type] == 1 ? 2 : 5), 54, 4, .. IPv4.GetAddressBytes(), 51, 4, 0, 0, 0x0E, 0x10, 1, 4, 255, 255, 255, 0, 3, 4, .. IPv4.GetAddressBytes(), 255,
            .. new byte[30],
        ];
    }

    private static byte[] Number(int value) => [(byte)(value >> 8), (byte)value];
}
