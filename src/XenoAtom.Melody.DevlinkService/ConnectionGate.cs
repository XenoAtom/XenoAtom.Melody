// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using Microsoft.AspNetCore.Connections;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Limits what somebody without the key can cost: the number of connections that have not shown it yet. They cannot keep the paired PC out either, because a new connection always gets a place.
/// When there is none, another connection without the key loses its own: one of the same address if this one has too many, otherwise one of the address with the most connections. An address that has
/// shown the key before loses none to the others.
/// </summary>
/// <remarks>
/// The addresses with the key are only remembered as long as the service runs. Before the first connection of the paired PC, somebody with more than <see cref="MaxUnproven"/> addresses who opens
/// thousands of connections per second can delay it, until one of its attempts is fast enough. A whole IPv6 network does not count as one address, because the paired PC can be in the same one.
/// </remarks>
internal sealed class ConnectionGate
{
    /// <summary>How many connections can be without the key.</summary>
    internal const int MaxUnproven = 64;

    /// <summary>How many of them can come from one address.</summary>
    internal const int MaxUnprovenOfAddress = 16;

    /// <summary>How many connections the paired PC can have. Each one needs up to two open files, and the service can have 512.</summary>
    internal const int MaxProven = 128;

    private const int MaxTrusted = 8;

    private static readonly object s_key = new();

    private readonly Lock _gate = new();
    private readonly List<Entry> _unproven = [];

    // The addresses that have shown the key, the last one at the end. This gives no rights, only a place.
    private readonly List<IPAddress> _trusted = [];
    private int _provenCount;

    private enum State
    {
        Unproven,
        Proven,
        Evicted,
    }

    private sealed class Entry(ConnectionContext connection)
    {
        internal ConnectionContext Connection => connection;
        internal IPAddress? Address { get; } = (connection.RemoteEndPoint as IPEndPoint)?.Address;
        internal State State { get; set; }
        internal bool IsOverLimit { get; set; }
    }

    /// <summary>Gets how many connections have not shown the key yet, and how many have.</summary>
    internal (int Unproven, int Proven) Counts
    {
        get
        {
            lock (_gate) return (_unproven.Count, _provenCount);
        }
    }


    /// <summary>Tells whether a connection of the paired PC is one too many. It gets an answer that says so, because without an answer the PC would believe that its key is wrong.</summary>
    /// <param name="items">The <see cref="ConnectionContext.Items"/> of the connection.</param>
    internal static bool IsOverLimit(IDictionary<object, object?> items) => ((Entry)items[s_key]!).IsOverLimit;

    /// <summary>Goes before TLS.</summary>
    internal ConnectionDelegate Enter(ConnectionDelegate next) => async connection =>
    {
        var entry = new Entry(connection);
        Add(entry)?.Connection.Abort(new ConnectionAbortedException("Too many connections have not shown their key."));
        connection.Items[s_key] = entry;
        try
        {
            await next(connection).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (entry.State == State.Proven) _provenCount--;
                else _unproven.Remove(entry);
            }
        }
    };

    /// <summary>Goes after TLS, which only the paired PC passes.</summary>
    internal ConnectionDelegate Pass(ConnectionDelegate next) => connection =>
    {
        var entry = (Entry)connection.Items[s_key]!;
        lock (_gate)
        {
            // One that lost its place at this moment is closed already.
            if (entry.State != State.Unproven) return Task.CompletedTask;
            entry.State = State.Proven;
            entry.IsOverLimit = ++_provenCount > MaxProven;
            _unproven.Remove(entry);
            if (entry.Address is not null)
            {
                _trusted.Remove(entry.Address);
                _trusted.Add(entry.Address);
                if (_trusted.Count > MaxTrusted) _trusted.RemoveAt(0);
            }
        }
        return next(connection);
    };

    private Entry? Add(Entry entry)
    {
        lock (_gate)
        {
            Entry[] candidates = [.. _unproven.Where(other => Equals(other.Address, entry.Address))];
            if (candidates.Length < MaxUnprovenOfAddress) candidates = _unproven.Count < MaxUnproven ? [] : FindLargestAddress();
            Entry? victim = candidates.Length == 0 ? null : candidates[Random.Shared.Next(candidates.Length)];
            if (victim is not null)
            {
                victim.State = State.Evicted;
                _unproven.Remove(victim);
            }
            _unproven.Add(entry);
            return victim;
        }
    }

    /// <summary>Finds the connections of the address with the most of them, or of one of these addresses. Those with the key only count when there are no others.</summary>
    private Entry[] FindLargestAddress()
    {
        IGrouping<IPAddress?, Entry>[] addresses = [.. _unproven.GroupBy(static entry => entry.Address)];
        if (addresses.Where(address => address.Key is null || !_trusted.Contains(address.Key)).ToArray() is { Length: > 0 } strangers) addresses = strangers;
        int count = addresses.Max(static address => address.Count());
        return [.. addresses.Where(address => address.Count() == count).SelectMany(static address => address)];
    }
}
