// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Parses QMP, serial, and virtio-serial endpoint specifications into .NET <see cref="EndPoint"/> values.
/// </summary>
public static class EndpointParser
{
    /// <summary>
    /// Parses a TCP (<c>tcp://host:port</c>, <c>host:port</c>, <c>[::1]:port</c>) or Unix domain socket
    /// (<c>unix:///path</c>, <c>unix:/path</c>, <c>/path</c>) endpoint string.
    /// </summary>
    /// <param name="endpoint">The endpoint specification string.</param>
    /// <returns>The parsed <see cref="EndPoint"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="endpoint"/> is null, empty, or malformed.</exception>
    public static EndPoint Parse(string endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        string trimmed = endpoint.Trim();

        if (trimmed.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            string path = trimmed["unix://".Length..];
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException($"Unix socket endpoint '{endpoint}' is missing a path.", nameof(endpoint));
            }

            return new UnixDomainSocketEndPoint(path);
        }

        if (trimmed.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            string path = trimmed["unix:".Length..];
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException($"Unix socket endpoint '{endpoint}' is missing a path.", nameof(endpoint));
            }

            return new UnixDomainSocketEndPoint(path);
        }

        if (trimmed.StartsWith('/'))
        {
            return new UnixDomainSocketEndPoint(trimmed);
        }

        string hostPort = trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
            ? trimmed["tcp://".Length..]
            : trimmed;

        string host;
        string portText;

        if (hostPort.StartsWith('['))
        {
            int closingBracket = hostPort.IndexOf(']');
            if (closingBracket < 0 || closingBracket + 2 > hostPort.Length || hostPort[closingBracket + 1] != ':')
            {
                throw new ArgumentException($"Invalid IPv6 TCP endpoint '{endpoint}'. Expected '[host]:port'.", nameof(endpoint));
            }

            host = hostPort[1..closingBracket];
            portText = hostPort[(closingBracket + 2)..];
        }
        else
        {
            int lastColon = hostPort.LastIndexOf(':');
            if (lastColon <= 0 || lastColon == hostPort.Length - 1)
            {
                throw new ArgumentException($"Invalid TCP endpoint '{endpoint}'. Expected 'host:port' or 'unix:/path'.", nameof(endpoint));
            }

            host = hostPort[..lastColon];
            portText = hostPort[(lastColon + 1)..];
        }

        if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
        {
            throw new ArgumentException($"Invalid TCP port '{portText}' in endpoint '{endpoint}'.", nameof(endpoint));
        }

        return IPAddress.TryParse(host, out IPAddress? ip)
            ? new IPEndPoint(ip, port)
            : new DnsEndPoint(host, port);
    }
}
