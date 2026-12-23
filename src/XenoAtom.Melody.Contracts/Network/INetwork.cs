// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The network of the machine: its cards, their addresses, and the servers that the network names.</summary>
[MelodyContract("melody.network", 1, Json = typeof(NetworkJson))]
public interface INetwork
{
    /// <summary>Gets the state of the network.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state now.</returns>
    [Idempotent]
    Task<NetworkState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Gives the state now, then each time it changes. A slow reader misses some states, but never the last one.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The whole state each time.</returns>
    [Idempotent]
    IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>The state of the network. Two states with the same content are equal.</summary>
/// <param name="IsOnline">Whether a card with a cable has an address and a way to other networks. It says nothing about the internet.</param>
/// <param name="Cards">The network cards, in the order in which the kernel found them.</param>
/// <param name="DnsServers">The addresses of the servers that find names. All services with a network already use them.</param>
/// <param name="TimeServers">The addresses of the time servers that the network names. Often there are none.</param>
public sealed record NetworkState(bool IsOnline, NetworkCard[] Cards, string[] DnsServers, string[] TimeServers)
{
    /// <summary>Compares the content of two states.</summary>
    /// <param name="other">The other state.</param>
    /// <returns><see langword="true"/> if all values are the same, also in the arrays.</returns>
    public bool Equals(NetworkState? other) =>
        other is not null && IsOnline == other.IsOnline && Cards.AsSpan().SequenceEqual(other.Cards) && DnsServers.AsSpan().SequenceEqual(other.DnsServers) && TimeServers.AsSpan().SequenceEqual(other.TimeServers);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(IsOnline, Cards.Length, DnsServers.Length, TimeServers.Length);
}

/// <summary>A network card. Two cards with the same content are equal.</summary>
/// <param name="Name">The name in the kernel, such as <c>eth0</c>.</param>
/// <param name="HardwareAddress">The hardware address, such as <c>52:54:00:12:34:56</c>.</param>
/// <param name="HasCable">Whether something is connected to the card.</param>
/// <param name="Addresses">The IPv4 and IPv6 addresses with the length of their network, such as <c>192.168.1.50/24</c>.</param>
/// <param name="Gateway">The IPv4 address of the way to other networks, or <see langword="null"/>.</param>
/// <param name="Source">Where the IPv4 address comes from: <c>dhcp</c>, <c>setting</c>, or <see langword="null"/> when there is none. Later versions can have more.</param>
/// <param name="Problem">Why the card has no address, or what is wrong with the settings, for a person. <see langword="null"/> when all is well.</param>
public sealed record NetworkCard(string Name, string HardwareAddress, bool HasCable, string[] Addresses, string? Gateway, string? Source, string? Problem)
{
    /// <summary>Compares the content of two cards.</summary>
    /// <param name="other">The other card.</param>
    /// <returns><see langword="true"/> if all values are the same, also in the array.</returns>
    public bool Equals(NetworkCard? other) =>
        other is not null && Name == other.Name && HardwareAddress == other.HardwareAddress && HasCable == other.HasCable && Addresses.AsSpan().SequenceEqual(other.Addresses)
        && Gateway == other.Gateway && Source == other.Source && Problem == other.Problem;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Name, HardwareAddress, HasCable, Addresses.Length, Gateway, Source, Problem);
}

/// <summary>The types of <see cref="INetwork"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(NetworkState))]
public sealed partial class NetworkJson : JsonSerializerContext;
