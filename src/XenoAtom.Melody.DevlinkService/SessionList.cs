// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>Which PCs are connected. Any thread can use it.</summary>
/// <param name="time">The clock.</param>
internal sealed class SessionList(TimeProvider time)
{
    /// <summary>How long a PC stays after its last connection. A command of <c>melody</c> connects only for a moment, and two of them follow each other.</summary>
    internal static readonly TimeSpan Linger = TimeSpan.FromSeconds(4);

    private const int MaxNameLength = 64;

    private static readonly object s_key = new();

    private readonly Lock _gate = new();
    private readonly List<Pc> _pcs = [];
    private readonly Watched<DevlinkSession[]> _sessions = new([]);

    private sealed class Pc(string key, DevlinkSession session)
    {
        internal string Key => key;
        internal DevlinkSession Session => session;
        internal List<ConnectionContext> Connections { get; } = [];

        /// <summary>Ends the session, when no connection has come before it.</summary>
        internal ITimer? End { get; set; }
    }

    /// <summary>Gives the PCs now, then after each change.</summary>
    internal IAsyncEnumerable<DevlinkSession[]> WatchAsync(CancellationToken cancellationToken) => _sessions.WatchAsync(cancellationToken);

    /// <summary>Goes after the check of the key.</summary>
    /// <param name="pcs">The PCs that the machine lets in.</param>
    /// <param name="next">What does the work of the connection.</param>
    internal ConnectionDelegate Track(PairedPcs pcs, ConnectionDelegate next) => async connection =>
    {
        X509Certificate2 certificate = connection.Features.GetRequiredFeature<ITlsConnectionFeature>().ClientCertificate!;
        string key = PublicKeyHash.Compute(certificate);
        string name = pcs.Find(key)?.Name ?? GetName(certificate);
        connection.Items[s_key] = new RelayedPc(key, name);
        Pc pc = Add(key, name, connection);
        try
        {
            // The PC can have been removed since its key was checked. Whoever does it afterwards finds this connection in the list.
            if (pcs.Find(key) is not null) await next(connection).ConfigureAwait(false);
        }
        finally
        {
            Remove(pc, connection);
        }
    };

    /// <summary>Gets the PC at the other end of a connection. It has proven its key.</summary>
    /// <param name="items">The <see cref="ConnectionContext.Items"/> of the connection.</param>
    internal static RelayedPc GetPc(IDictionary<object, object?> items) => (RelayedPc)items[s_key]!;

    /// <summary>Ends all connections of a PC that is no longer in <see cref="PairedPcs"/>.</summary>
    /// <param name="key">The <see cref="PublicKeyHash"/> of the PC.</param>
    internal void Abort(string key)
    {
        ConnectionContext[] connections;
        lock (_gate) connections = _pcs.Find(pc => pc.Key == key)?.Connections.ToArray() ?? [];
        foreach (ConnectionContext connection in connections) connection.Abort(new ConnectionAbortedException("The PC was removed."));
    }

    private Pc Add(string key, string name, ConnectionContext connection)
    {
        lock (_gate)
        {
            Pc? pc = _pcs.Find(pc => pc.Key == key);
            if (pc is null)
            {
                IPAddress? address = (connection.RemoteEndPoint as IPEndPoint)?.Address;
                if (address is { IsIPv4MappedToIPv6: true }) address = address.MapToIPv4();
                pc = new Pc(key, new DevlinkSession(name, address?.ToString() ?? "", time.GetUtcNow()));
                _pcs.Add(pc);
                Publish();
            }

            pc.Connections.Add(connection);
            pc.End?.Dispose();
            pc.End = null;
            return pc;
        }
    }

    private void Remove(Pc pc, ConnectionContext connection)
    {
        lock (_gate)
        {
            pc.Connections.Remove(connection);
            if (pc.Connections.Count > 0) return;
            ITimer? end = null;
            // It can fire before the next line has given it its name, but not before this lock is free.
            end = time.CreateTimer(_ =>
            {
                lock (_gate)
                {
                    if (pc.End != end) return; // Another connection came at this moment.
                    pc.End = null;
                    _pcs.Remove(pc);
                    Publish();
                }
                end!.Dispose();
            }, null, Linger, Timeout.InfiniteTimeSpan);
            pc.End = end;
        }
    }

    private void Publish() => _sessions.Value = [.. _pcs.Select(static pc => pc.Session)];

    /// <summary>Gets the name in the certificate of the PC that has paired the machine. The dashboard shows it, so nothing in it can control a terminal.</summary>
    private static string GetName(X509Certificate2 certificate)
    {
        string name = string.Concat(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false).Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ').Take(MaxNameLength)).Trim();
        return name.Length > 0 ? name : "PC";
    }
}
