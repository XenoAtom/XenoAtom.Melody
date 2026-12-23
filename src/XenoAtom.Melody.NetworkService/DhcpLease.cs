// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;

namespace XenoAtom.Melody.NetworkService;

/// <summary>What a DHCP server has given to a card: an address for some time, and how to reach the rest of the world.</summary>
/// <remarks>Two leases with the same content are equal.</remarks>
internal sealed record DhcpLease
{
    /// <summary>The <see cref="Seconds"/> of a lease that never ends.</summary>
    public const uint Forever = uint.MaxValue;

    /// <summary>The most name servers that are used. musl reads no more of them.</summary>
    public const int MaxDnsServers = 3;

    /// <summary>The most time servers that are used.</summary>
    public const int MaxTimeServers = 4;

    // A shorter lease would keep the card busy with asking.
    private const uint MinSeconds = 20;

    // The network of the first class has 8 bits. A larger one would draw the packets for half of the world to this cable.
    private const int MinPrefixLength = 8;

    /// <summary>Gets the address of the card.</summary>
    public required IPv4 Address { get; init; }

    /// <summary>Gets the length of the prefix of its network.</summary>
    public required int PrefixLength { get; init; }

    /// <summary>Gets the router to other networks, or <see langword="null"/>.</summary>
    public IPv4? Gateway { get; init; }

    /// <summary>Gets the servers that find names.</summary>
    public IPv4[] DnsServers { get; init; } = [];

    /// <summary>Gets the servers that know the time.</summary>
    public IPv4[] TimeServers { get; init; } = [];

    /// <summary>Gets the largest packet on the way to other networks, or 0 when the server named none.</summary>
    public int Mtu { get; init; }

    /// <summary>Gets the server that has given the address, or <see langword="null"/> when it is not known anymore.</summary>
    public IPv4? Server { get; init; }

    /// <summary>Gets for how long the address may be used, counted from the question.</summary>
    public uint Seconds { get; init; } = Forever;

    /// <summary>Gets after how many seconds the client asks its server for more time.</summary>
    public uint RenewalSeconds { get; init; } = Forever;

    /// <summary>Gets after how many seconds the client asks all servers for more time.</summary>
    public uint RebindingSeconds { get; init; } = Forever;

    /// <summary>Reads an offer or a confirmation.</summary>
    /// <param name="answer">The message of a server.</param>
    /// <param name="lease">What the server gives.</param>
    /// <param name="problem">Why it cannot be used, for a person.</param>
    /// <returns><see langword="false"/> when the machine could not work with it. A wrong value that it can do without is only left out.</returns>
    public static bool TryCreate(DhcpMessage answer, [NotNullWhen(true)] out DhcpLease? lease, [NotNullWhen(false)] out string? problem)
    {
        lease = null;
        problem = null;
        IPv4 address = answer.YourAddress;
        if (!answer.TryGetAddress(DhcpOption.Server, out IPv4 server) || !server.IsUnicast) problem = "A DHCP server does not say who it is.";
        else if (!address.IsUnicast) problem = $"The DHCP server {server} gives the address {address}, which no computer can have.";
        else if (!TryGetPrefixLength(answer, out int prefixLength) || !address.IsHost(prefixLength)) problem = $"The DHCP server {server} gives the address {address} with a wrong network mask.";
        else if (!answer.TryGetNumber(DhcpOption.LeaseTime, out uint seconds) || seconds < MinSeconds) problem = $"The DHCP server {server} gives the address {address} for less than {MinSeconds} seconds.";
        else
        {
            (uint renewal, uint rebinding) = GetTimes(answer, seconds);
            IPv4 gateway = GetAddresses(answer, DhcpOption.Router, 1).FirstOrDefault();
            lease = new DhcpLease
            {
                Address = address,
                PrefixLength = prefixLength,
                Gateway = IsGateway(gateway, address, prefixLength) ? gateway : null,
                DnsServers = GetAddresses(answer, DhcpOption.DnsServers, MaxDnsServers),
                TimeServers = GetAddresses(answer, DhcpOption.TimeServers, MaxTimeServers),
                Mtu = answer.GetOption(DhcpOption.Mtu) is [var high, var low] ? (high << 8) | low : 0,
                Server = server,
                Seconds = seconds,
                RenewalSeconds = renewal,
                RebindingSeconds = rebinding,
            };
        }

        return lease is not null;
    }

    /// <summary>Gets whether an address can be the router of a card. It may be outside of the network of the card, as some providers have it.</summary>
    public static bool IsGateway(IPv4 gateway, IPv4 address, int prefixLength) =>
        gateway.IsUnicast && gateway != address && (!gateway.IsInNetworkOf(address, prefixLength) || gateway.IsHost(prefixLength));

    /// <inheritdoc />
    public bool Equals(DhcpLease? other) =>
        other is not null && Address == other.Address && PrefixLength == other.PrefixLength && Gateway == other.Gateway && DnsServers.AsSpan().SequenceEqual(other.DnsServers)
        && TimeServers.AsSpan().SequenceEqual(other.TimeServers) && Mtu == other.Mtu && Server == other.Server && Seconds == other.Seconds && RenewalSeconds == other.RenewalSeconds
        && RebindingSeconds == other.RebindingSeconds;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Address, PrefixLength, Gateway, Server, Seconds);

    private static bool TryGetPrefixLength(DhcpMessage answer, out int prefixLength)
    {
        if (answer.TryGetAddress(DhcpOption.SubnetMask, out IPv4 mask)) return IPv4.TryGetPrefixLength(mask, out prefixLength) && prefixLength >= MinPrefixLength;

        // Without a mask, the first byte tells the size of the network, as before there were masks.
        prefixLength = (answer.YourAddress.Value >> 24) switch { < 128 => 8, < 192 => 16, _ => 24 };
        return true;
    }

    private static (uint Renewal, uint Rebinding) GetTimes(DhcpMessage answer, uint seconds)
    {
        if (seconds == Forever) return (Forever, Forever);
        if (!answer.TryGetNumber(DhcpOption.RebindingTime, out uint rebinding) || rebinding >= seconds || rebinding < MinSeconds / 2) rebinding = (uint)(seconds * 7UL / 8);
        if (!answer.TryGetNumber(DhcpOption.RenewalTime, out uint renewal) || renewal >= rebinding || renewal < MinSeconds / 2) renewal = Math.Min(seconds / 2, rebinding);
        return (renewal, rebinding);
    }

    // Addresses that cannot be a server are left out, and those that come twice.
    private static IPv4[] GetAddresses(DhcpMessage answer, DhcpOption option, int count)
    {
        var addresses = new List<IPv4>(count);
        for (ReadOnlySpan<byte> rest = answer.GetOption(option); rest.Length >= IPv4.Length && addresses.Count < count; rest = rest[IPv4.Length..])
        {
            IPv4 address = IPv4.Read(rest);
            if (address.IsUnicast && !addresses.Contains(address)) addresses.Add(address);
        }

        return [.. addresses];
    }
}
