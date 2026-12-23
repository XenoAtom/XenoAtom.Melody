// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.NetworkService;

/// <summary>
/// The file <c>leases.json</c>: what each card had last. With it, a card gets its address back after a restart, and its address keeps its router and name servers. It has no time,
/// because the time of day can be wrong: the kernel knows how long an address is still valid.
/// </summary>
internal sealed class LeaseFile(string path)
{
    // A card of a USB port that was used once would otherwise stay for ever.
    private const int MaxCards = 16;

    private readonly string _path = path;
    private List<SavedLease> _leases = [];

    /// <summary>Reads the file.</summary>
    /// <returns>Why it cannot be used, or <see langword="null"/>. It is only a help, so the service goes on without it.</returns>
    public Exception? Load()
    {
        _leases = [];
        try
        {
            if (!File.Exists(_path)) return null;
            SavedLeases? saved = JsonSerializer.Deserialize(File.ReadAllBytes(_path), LeaseFileJson.Default.SavedLeases);
            if (saved is not { Format: 1, Leases: not null }) return new InvalidDataException("It has another format.");
            _leases = [.. saved.Leases.Where(static lease => lease is { Card: not null, Address: not null }).Take(MaxCards)];
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return exception;
        }
    }

    /// <summary>Gets the last address of a card.</summary>
    public DhcpLease? Find(PhysicalAddress card)
    {
        string name = ManagedCard.Format(card);
        return _leases.Find(lease => lease.Card == name)?.ToLease();
    }

    /// <summary>Saves the address of a card, if it is another one than before.</summary>
    /// <returns>Why it was not saved, or <see langword="null"/>.</returns>
    public Exception? Save(PhysicalAddress card, DhcpLease lease)
    {
        SavedLease saved = SavedLease.Create(ManagedCard.Format(card), lease);
        int index = _leases.FindIndex(other => other.Card == saved.Card);
        if (index >= 0 && _leases[index].HasContentOf(saved)) return null;

        // The last one first. Only remember a successful write, so a failed one is tried again.
        List<SavedLease> leases = [.. _leases];
        if (index >= 0) leases.RemoveAt(index);
        leases.Insert(0, saved);
        if (leases.Count > MaxCards) leases.RemoveRange(MaxCards, leases.Count - MaxCards);
        try
        {
            string temporary = _path + ".new";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new SavedLeases(1, leases), LeaseFileJson.Default.SavedLeases));
            File.Move(temporary, _path, overwrite: true);
            _leases = leases;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception;
        }
    }
}

/// <summary>The content of <c>leases.json</c>.</summary>
internal sealed record SavedLeases(int Format, List<SavedLease>? Leases);

/// <summary>One card in <c>leases.json</c>.</summary>
internal sealed record SavedLease(string Card, string Address, int PrefixLength, string? Gateway, string[]? DnsServers, string[]? TimeServers, int Mtu, string? Server)
{
    public static SavedLease Create(string card, DhcpLease lease) => new(
        card, lease.Address.ToString(), lease.PrefixLength, lease.Gateway?.ToString(), [.. lease.DnsServers.Select(static server => server.ToString())],
        [.. lease.TimeServers.Select(static server => server.ToString())], lease.Mtu, lease.Server?.ToString());

    public bool HasContentOf(SavedLease other) =>
        this with { DnsServers = null, TimeServers = null } == other with { DnsServers = null, TimeServers = null }
        && (DnsServers ?? []).AsSpan().SequenceEqual(other.DnsServers ?? []) && (TimeServers ?? []).AsSpan().SequenceEqual(other.TimeServers ?? []);

    /// <summary>Gets the lease, or <see langword="null"/> when somebody has changed the file and it makes no sense anymore.</summary>
    public DhcpLease? ToLease()
    {
        if (!IPv4.TryParse(Address, out IPv4 address) || !address.IsUnicast || PrefixLength is < 1 or > 32) return null;
        return new DhcpLease
        {
            Address = address,
            PrefixLength = PrefixLength,
            Gateway = IPv4.TryParse(Gateway, out IPv4 gateway) && DhcpLease.IsGateway(gateway, address, PrefixLength) ? gateway : null,
            DnsServers = Parse(DnsServers),
            TimeServers = Parse(TimeServers),
            Mtu = Mtu,
            Server = IPv4.TryParse(Server, out IPv4 server) && server.IsUnicast ? server : null,
        };

        static IPv4[] Parse(string[]? servers) => [.. (servers ?? []).Select(static server => IPv4.TryParse(server, out IPv4 address) ? address : default).Where(static server => server.IsUnicast)];
    }
}

/// <summary>The types of <c>leases.json</c>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SavedLeases))]
internal sealed partial class LeaseFileJson : JsonSerializerContext;
