// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using Microsoft.AspNetCore.Connections;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Limits what somebody without the key can cost: the number of connections that have not shown it yet. They cannot keep the paired PC out either, because a new connection always gets a place.
/// When there is none, another connection without the key loses its own: one of the same address if this one has too many, otherwise any. It is chosen at random, so whoever opens many of them mostly
/// ends their own.
/// </summary>
internal sealed class ConnectionGate
{
    /// <summary>How many connections can be without the key.</summary>
    internal const int MaxUnproven = 64;

    /// <summary>How many of them can come from one address.</summary>
    internal const int MaxUnprovenOfAddress = 16;

    /// <summary>How many connections the paired PC can have. Each one needs up to two open files, and the service can have 512.</summary>
    internal const int MaxProven = 128;

    private static readonly object s_key = new();

    private readonly Lock _gate = new();
    private readonly List<Entry> _unproven = [];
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
    }

    /// <summary>Gets how many connections have not shown the key yet, and how many have.</summary>
    internal (int Unproven, int Proven) Counts
    {
        get
        {
            lock (_gate) return (_unproven.Count, _provenCount);
        }
    }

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
            if (entry.State != State.Unproven || _provenCount >= MaxProven) return Task.CompletedTask;
            entry.State = State.Proven;
            _unproven.Remove(entry);
            _provenCount++;
        }
        return next(connection);
    };

    private Entry? Add(Entry entry)
    {
        lock (_gate)
        {
            Entry[] ofAddress = [.. _unproven.Where(other => Equals(other.Address, entry.Address))];
            Entry? victim = ofAddress.Length >= MaxUnprovenOfAddress ? ofAddress[Random.Shared.Next(ofAddress.Length)]
                : _unproven.Count >= MaxUnproven ? _unproven[Random.Shared.Next(_unproven.Count)]
                : null;
            if (victim is not null)
            {
                victim.State = State.Evicted;
                _unproven.Remove(victim);
            }
            _unproven.Add(entry);
            return victim;
        }
    }
}
