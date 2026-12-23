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

    private readonly Lock _gate = new();
    private readonly List<Pc> _pcs = [];
    private readonly Watched<DevlinkSession[]> _sessions = new([]);

    private sealed class Pc(string key, DevlinkSession session)
    {
        internal string Key => key;
        internal DevlinkSession Session => session;
        internal int ConnectionCount { get; set; }

        /// <summary>Ends the session, when no connection has come before it.</summary>
        internal ITimer? End { get; set; }
    }

    /// <summary>Gives the PCs now, then after each change.</summary>
    internal IAsyncEnumerable<DevlinkSession[]> WatchAsync(CancellationToken cancellationToken) => _sessions.WatchAsync(cancellationToken);

    /// <summary>Goes after the check of the key.</summary>
    internal ConnectionDelegate Track(ConnectionDelegate next) => async connection =>
    {
        X509Certificate2 certificate = connection.Features.GetRequiredFeature<ITlsConnectionFeature>().ClientCertificate!;
        Pc pc = Add(PublicKeyHash.Compute(certificate), GetName(certificate), connection.RemoteEndPoint);
        try
        {
            await next(connection).ConfigureAwait(false);
        }
        finally
        {
            Remove(pc);
        }
    };

    private Pc Add(string key, string name, EndPoint? endPoint)
    {
        lock (_gate)
        {
            Pc? pc = _pcs.Find(pc => pc.Key == key);
            if (pc is null)
            {
                IPAddress? address = (endPoint as IPEndPoint)?.Address;
                if (address is { IsIPv4MappedToIPv6: true }) address = address.MapToIPv4();
                pc = new Pc(key, new DevlinkSession(name, address?.ToString() ?? "", time.GetUtcNow()));
                _pcs.Add(pc);
                Publish();
            }

            pc.ConnectionCount++;
            pc.End?.Dispose();
            pc.End = null;
            return pc;
        }
    }

    private void Remove(Pc pc)
    {
        lock (_gate)
        {
            if (--pc.ConnectionCount > 0) return;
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

    /// <summary>Gets the name in the certificate of a PC. The dashboard shows it, so nothing in it can control a terminal.</summary>
    private static string GetName(X509Certificate2 certificate)
    {
        string name = string.Concat(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false).Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ').Take(MaxNameLength)).Trim();
        return name.Length > 0 ? name : "PC";
    }
}
