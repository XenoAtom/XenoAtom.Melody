// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What the text of a setting must look like. Each format has one spelling, in which the value is stored and given to the service. See <see cref="TextFormats"/>.</summary>
public enum TextFormat
{
    /// <summary>An IPv4 or IPv6 address, such as <c>192.168.1.1</c> or <c>fd00::1</c>, without the name of a card.</summary>
    IPAddress,

    /// <summary>An IPv4 address, such as <c>192.168.1.1</c>.</summary>
    IPv4Address,

    /// <summary>An IPv4 address that one machine can have, with the length of its prefix, such as <c>192.168.1.50/24</c>.</summary>
    IPv4Prefix,

    /// <summary>A name or an address, with a port when it is not the usual one: <c>time.example.com</c>, <c>10.0.2.2:1123</c>, <c>fd00::1</c> or <c>[fd00::1]:123</c>.</summary>
    HostAndPort,

    /// <summary>The hardware address of a network card, such as <c>52:54:00:12:34:56</c>.</summary>
    HardwareAddress,

    /// <summary>The name of a machine in its network, such as <c>lab-machine</c>.</summary>
    MachineName,

    /// <summary>The name of a time zone, such as <c>Europe/Paris</c>. Whether the machine knows it is not checked.</summary>
    TimeZone,
}
