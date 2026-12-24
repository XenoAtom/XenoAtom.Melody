// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.TimeService;

/// <summary>A server to ask for the time.</summary>
/// <param name="Host">A name, or an IPv4 or IPv6 address.</param>
/// <param name="Port">The UDP port.</param>
internal sealed record TimeServer(string Host, int Port)
{
    internal const int DefaultPort = 123;

    /// <summary>Reads a <see cref="TextFormat.HostAndPort"/>. Without a port, it is the usual one.</summary>
    internal static bool TryParse(string? text, [NotNullWhen(true)] out TimeServer? server)
    {
        server = TextFormats.TryParseHostAndPort(text, out string host, out int? port) ? new TimeServer(host, port ?? DefaultPort) : null;
        return server is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Port == DefaultPort ? Host : Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}
