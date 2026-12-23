// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.NetworkInformation;

namespace XenoAtom.Melody.NetworkService.Tests;

/// <summary>A DHCP server without a socket, with one address. The tests change what it says.</summary>
internal sealed class DhcpServer
{
    public static PhysicalAddress Card { get; } = PhysicalAddress.Parse("52-54-00-12-34-56");

    public IPv4 Id { get; set; } = Ip("10.0.2.2");

    public IPv4 Address { get; set; } = Ip("10.0.2.15");

    public IPv4 Mask { get; set; } = Ip("255.255.255.0");

    public IPv4 Router { get; set; } = Ip("10.0.2.2");

    public IPv4[] DnsServers { get; set; } = [Ip("10.0.2.3")];

    public IPv4[] TimeServers { get; set; } = [];

    public uint LeaseSeconds { get; set; } = 86400;

    /// <summary>Gets or sets whether it hears everything and says nothing.</summary>
    public bool IsSilent { get; set; }

    /// <summary>Gets or sets whether it refuses each address, also the one that it has just offered.</summary>
    public bool IsRefusing { get; set; }

    /// <summary>Gets or sets a last change to each offer and confirmation.</summary>
    public Action<DhcpMessage>? Change { get; set; }

    public static IPv4 Ip(string text) => IPv4.TryParse(text, out IPv4 address) ? address : throw new FormatException(text);

    /// <summary>Answers a message of a client, as RFC 2131 says in chapter 4.3.</summary>
    public DhcpMessage? Answer(DhcpMessage request)
    {
        if (IsSilent || request.IsFromServer) return null;
        if (request.Type == DhcpMessageType.Discover) return Create(request, DhcpMessageType.Offer);
        if (request.Type != DhcpMessageType.Request) return null;
        if (request.TryGetAddress(DhcpOption.Server, out IPv4 chosen) && chosen != Id) return null;
        IPv4 asked = request.TryGetAddress(DhcpOption.RequestedAddress, out IPv4 option) ? option : request.ClientAddress;
        return Create(request, asked == Address && !IsRefusing ? DhcpMessageType.Ack : DhcpMessageType.Nak);
    }

    public DhcpMessage Create(DhcpMessage request, DhcpMessageType type)
    {
        var answer = new DhcpMessage
        {
            IsFromServer = true,
            Type = type,
            TransactionId = request.TransactionId,
            HardwareAddress = request.HardwareAddress,
            YourAddress = type == DhcpMessageType.Nak ? default : Address,
        };
        answer.With(DhcpOption.Server, Id);
        if (type == DhcpMessageType.Nak) return answer;

        answer.With(DhcpOption.SubnetMask, Mask).With(DhcpOption.Router, Router).With(DhcpOption.LeaseTime, LeaseSeconds);
        if (DnsServers.Length > 0) answer.With(DhcpOption.DnsServers, DnsServers);
        if (TimeServers.Length > 0) answer.With(DhcpOption.TimeServers, TimeServers);
        Change?.Invoke(answer);
        return answer;
    }
}
