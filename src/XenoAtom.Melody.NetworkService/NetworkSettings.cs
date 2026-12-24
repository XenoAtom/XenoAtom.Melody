// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.NetworkService;

/// <summary>How the machine reaches its networks.</summary>
[MelodySettings("melody.network", SettingRisk.LosesConnection, Json = typeof(NetworkSettingsJson))]
internal sealed record NetworkSettings : ICheckSettings
{
    /// <summary>The name servers to use instead of those of DHCP, the best one first.</summary>
    [MaxCount(DhcpLease.MaxDnsServers), TextFormat(TextFormat.IPAddress)]
    public string[] NameServers { get; init; } = [];

    /// <summary>The cards with a fixed address, by their hardware address. All others use DHCP.</summary>
    [MaxCount(8), KeyFormat(TextFormat.HardwareAddress)]
    public Dictionary<string, FixedAddress> Cards { get; init; } = [];

    /// <inheritdoc />
    public void Check(SettingProblems problems)
    {
        foreach ((string card, FixedAddress entry) in Cards)
        {
            if (entry.HasWrongGateway()) problems.Add("This cannot be the router of the card. It has to be another machine, and not the address of a whole network.", "cards", card, "gateway");
        }
    }
}

/// <summary>The fixed address of a card.</summary>
internal sealed record FixedAddress
{
    /// <summary>The address with the length of its prefix, such as 192.168.1.50/24.</summary>
    [TextFormat(TextFormat.IPv4Prefix)]
    public required string Address { get; init; }

    /// <summary>The IPv4 router for this card, if it has one.</summary>
    [TextFormat(TextFormat.IPv4Address)]
    public string? Gateway { get; init; }

    /// <summary>Gets the address and the length of its prefix.</summary>
    internal (IPv4 Address, int PrefixLength) GetAddress()
    {
        string[] parts = Address.Split('/');
        return IPv4.TryParse(parts[0], out IPv4 address) ? (address, int.Parse(parts[1], CultureInfo.InvariantCulture)) : throw new FormatException("The address of a card has another format than the one of the setting.");
    }

    /// <summary>Gets the router.</summary>
    internal IPv4? GetGateway() => IPv4.TryParse(Gateway, out IPv4 gateway) ? gateway : null;

    /// <summary>Gets whether the router is the card itself, or no machine at all. It may be outside of the network of the card.</summary>
    internal bool HasWrongGateway()
    {
        (IPv4 address, int prefixLength) = GetAddress();
        return GetGateway() is { } gateway && !DhcpLease.IsGateway(gateway, address, prefixLength);
    }
}

/// <summary>The types of <see cref="NetworkSettings"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NetworkSettings))]
internal sealed partial class NetworkSettingsJson : JsonSerializerContext;
