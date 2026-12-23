// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Melody.TimeService;

/// <summary>A server to ask for the time.</summary>
/// <param name="Host">A name, or an IPv4 or IPv6 address.</param>
/// <param name="Port">The UDP port.</param>
internal sealed record TimeServer(string Host, int Port)
{
    internal const int DefaultPort = 123;

    // The longest name that DNS can have.
    private const int MaxHostLength = 253;

    /// <summary>Reads <c>host</c>, <c>host:port</c>, <c>[ipv6]:port</c>, or an IPv6 address without a port.</summary>
    internal static bool TryParse(string? text, [NotNullWhen(true)] out TimeServer? server)
    {
        server = null;
        ReadOnlySpan<char> host = text.AsSpan().Trim();
        ReadOnlySpan<char> port = [];
        bool hasPort = false;
        bool isIPv6 = false;
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            if (end < 0) return false;
            ReadOnlySpan<char> rest = host[(end + 1)..];
            if (!rest.IsEmpty)
            {
                if (rest[0] != ':') return false;
                hasPort = true;
                port = rest[1..];
            }
            host = host[1..end];
            isIPv6 = true;
        }
        else if (host.Count(':') == 1)
        {
            int colon = host.IndexOf(':');
            hasPort = true;
            port = host[(colon + 1)..];
            host = host[..colon];
        }
        else
        {
            isIPv6 = host.Contains(':');
        }

        ushort number = DefaultPort;
        if (hasPort && (!ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number == 0)) return false;
        if (isIPv6 ? !IPAddress.TryParse(host, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetworkV6 : !IsName(host)) return false;
        server = new TimeServer(host.ToString().ToLowerInvariant(), number);
        return true;
    }

    /// <summary>Gets whether this can be a name of DNS or an IPv4 address.</summary>
    private static bool IsName(ReadOnlySpan<char> host)
    {
        if (host.Length is 0 or > MaxHostLength || host[0] is '.' or '-') return false;
        foreach (char c in host)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) return false;
        }
        return host.IndexOf("..") < 0;
    }

    /// <inheritdoc />
    public override string ToString() => Port == DefaultPort ? Host : Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}
