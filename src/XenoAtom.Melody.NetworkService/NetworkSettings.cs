// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;

namespace XenoAtom.Melody.NetworkService;

/// <summary>The settings of the service. A person has written them, so a wrong one is reported and left out.</summary>
internal sealed record NetworkSettings
{
    /// <summary>The names of the settings.</summary>
    public const string AddressName = "address", GatewayName = "gateway", DnsName = "dns";

    /// <summary>Gets the fixed address of the first card, or <see langword="null"/> for DHCP.</summary>
    public IPv4? Address { get; private init; }

    /// <summary>Gets the length of the prefix of <see cref="Address"/>.</summary>
    public int PrefixLength { get; private init; }

    /// <summary>Gets the router of <see cref="Address"/>.</summary>
    public IPv4? Gateway { get; private init; }

    /// <summary>Gets the servers that find names, or an empty array for those of DHCP.</summary>
    public string[] DnsServers { get; private init; } = [];

    /// <summary>Gets what is wrong, for a person, or <see langword="null"/>.</summary>
    public string? Problem { get; private init; }

    /// <summary>Reads the settings.</summary>
    /// <param name="get">Gets a setting by its name. An empty value means that it is not set.</param>
    public static NetworkSettings Read(Func<string, string?> get)
    {
        string address = Get(AddressName), gateway = Get(GatewayName), dns = Get(DnsName);
        var problems = new List<string>();
        IPv4? parsedAddress = null;
        IPv4? parsedGateway = null;
        int prefixLength = 0;

        if (address.Length > 0)
        {
            if (TryParseAddress(address, out IPv4 value, out prefixLength)) parsedAddress = value;
            else problems.Add($"The setting '{AddressName}' is not an address such as 192.168.1.50/24: '{address}'. DHCP is used instead.");
        }

        if (gateway.Length > 0)
        {
            if (address.Length == 0) problems.Add($"The setting '{GatewayName}' has no effect without '{AddressName}'.");
            else if (parsedAddress is { } card)
            {
                if (IPv4.TryParse(gateway, out IPv4 value) && DhcpLease.IsGateway(value, card, prefixLength)) parsedGateway = value;
                else problems.Add($"The setting '{GatewayName}' is not the address of a router: '{gateway}'.");
            }
        }

        string[] servers = dns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[] wrong = [.. servers.Where(static server => !IsServer(server))];
        if (wrong.Length > 0) problems.Add($"The setting '{DnsName}' contains what is not an address: '{string.Join("', '", wrong)}'.");
        string[] right = [.. servers.Except(wrong)];
        if (right.Length > DhcpLease.MaxDnsServers) problems.Add($"The setting '{DnsName}' has more than {DhcpLease.MaxDnsServers} servers. Only the first ones are used.");

        return new NetworkSettings
        {
            Address = parsedAddress,
            PrefixLength = prefixLength,
            Gateway = parsedGateway,
            DnsServers = [.. right.Take(DhcpLease.MaxDnsServers)],
            Problem = problems.Count == 0 ? null : string.Join(" ", problems),
        };

        string Get(string name) => get(name)?.Trim() ?? "";
    }

    private static bool TryParseAddress(string text, out IPv4 address, out int prefixLength)
    {
        address = default;
        prefixLength = 0;
        return text.Split('/') is [var first, var second] && IPv4.TryParse(first, out address) && address.IsUnicast
            && int.TryParse(second, System.Globalization.NumberStyles.None, null, out prefixLength) && prefixLength is >= 1 and <= 32 && address.IsHost(prefixLength);
    }

    // In resolv.conf, so only what an address prints itself, and no name of a card: it would only be right for one of them.
    private static bool IsServer(string text) => IPv4.TryParse(text, out _) || (IPAddress.TryParse(text, out IPAddress? address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !text.Contains('%') && !text.Contains('['));
}
