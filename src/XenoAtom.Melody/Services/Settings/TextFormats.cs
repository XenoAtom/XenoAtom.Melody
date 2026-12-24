// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Melody.Services;

/// <summary>Reads the texts of a <see cref="TextFormat"/>. The result is the same in every culture and on every machine.</summary>
public static class TextFormats
{
    // The longest name that DNS can have.
    private const int MaxHostLength = 253;

    // The longest part of a name that DNS can have.
    private const int MaxMachineNameLength = 63;

    private const int MaxTimeZoneLength = 64;

    // The longest name of a card in Linux.
    private const int MaxCardNameLength = 15;

    /// <summary>Checks a text, and gets the one spelling of its value.</summary>
    /// <param name="format">The format.</param>
    /// <param name="text">The text. Spaces around it are left out.</param>
    /// <param name="normalized">The usual spelling, such as the one with small letters of a hardware address, or an empty text.</param>
    /// <returns><see langword="true"/> if the text has the format.</returns>
    public static bool TryNormalize(TextFormat format, string? text, out string normalized)
    {
        string value = text?.Trim() ?? string.Empty;
        normalized = format switch
        {
            TextFormat.IPAddress => (ParseIPv4(value) ?? ParseIPv6(value))?.ToString(),
            TextFormat.IPv4Address => ParseIPv4(value)?.ToString(),
            TextFormat.IPv4Prefix => TryParseIPv4Prefix(value, out IPAddress? address, out int prefixLength) ? string.Format(CultureInfo.InvariantCulture, "{0}/{1}", address, prefixLength) : null,
            TextFormat.HostAndPort => TryParseHostAndPort(value, out string host, out int? port) ? WriteHostAndPort(host, port) : null,
            TextFormat.HardwareAddress => NormalizeHardwareAddress(value),
            TextFormat.MachineName => IsMachineName(value.ToLowerInvariant()) ? value.ToLowerInvariant() : null,
            TextFormat.TimeZone => IsTimeZone(value) ? value : null,
            _ => null,
        } ?? string.Empty;
        return normalized.Length > 0;
    }

    /// <summary>Reads a <see cref="TextFormat.IPv4Prefix"/>.</summary>
    /// <param name="text">The text, such as <c>192.168.1.50/24</c>.</param>
    /// <param name="address">The address, or <see langword="null"/>.</param>
    /// <param name="prefixLength">The length of the prefix, from 1 to 32.</param>
    /// <returns><see langword="true"/> if one machine can have the address in a network of this size.</returns>
    public static bool TryParseIPv4Prefix(string? text, out IPAddress? address, out int prefixLength)
    {
        address = null;
        prefixLength = 0;
        string[] parts = (text ?? string.Empty).Trim().Split('/');
        if (parts.Length != 2 || ParseIPv4(parts[0]) is not { } parsed) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length is < 1 or > 32 || !IsHost(parsed.GetAddressBytes(), length)) return false;
        address = parsed;
        prefixLength = length;
        return true;
    }

    /// <summary>Reads a <see cref="TextFormat.HostAndPort"/>.</summary>
    /// <param name="text">The text, such as <c>time.example.com:123</c> or <c>[fd00::1]:123</c>.</param>
    /// <param name="host">A name with small letters, or an address without brackets.</param>
    /// <param name="port">The port, or <see langword="null"/> when the text has none.</param>
    /// <returns><see langword="true"/> if the text has the format.</returns>
    public static bool TryParseHostAndPort(string? text, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        string name = text?.Trim() ?? string.Empty;
        string? number = null;
        bool isIPv6;
        int colon = name.IndexOf(':');
        if (name.Length > 0 && name[0] == '[')
        {
            int end = name.IndexOf(']');
            if (end < 0 || (end + 1 < name.Length && name[end + 1] != ':')) return false;
            if (end + 1 < name.Length) number = name.Substring(end + 2);
            name = name.Substring(1, end - 1);
            isIPv6 = true;
        }
        else
        {
            // With one colon, a port is behind it. An address of IPv6 has at least two.
            isIPv6 = colon >= 0 && name.IndexOf(':', colon + 1) >= 0;
            if (colon >= 0 && !isIPv6)
            {
                number = name.Substring(colon + 1);
                name = name.Substring(0, colon);
            }
        }

        ushort value = 0;
        if (number is not null && (!ushort.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value == 0)) return false;
        string? parsed = isIPv6 ? NormalizeIPv6(name) : IsHostName(name) ? name.ToLowerInvariant() : null;
        if (parsed is null) return false;
        host = parsed;
        port = number is null ? null : value;
        return true;
    }

    /// <summary>Says what a text of a format looks like, for error messages such as "This is not …".</summary>
    internal static string Describe(TextFormat format) => format switch
    {
        TextFormat.IPAddress => "an address such as 192.168.1.1 or fd00::1",
        TextFormat.IPv4Address => "an IPv4 address such as 192.168.1.1",
        TextFormat.IPv4Prefix => "the IPv4 address of a machine with the length of its prefix, such as 192.168.1.50/24",
        TextFormat.HostAndPort => "a name or an address, with or without a port, such as time.example.com, 10.0.2.2:1123 or [fd00::1]:123",
        TextFormat.HardwareAddress => "a hardware address such as 52:54:00:12:34:56",
        TextFormat.MachineName => "the name of a machine such as lab-machine: at most 63 letters from a to z, digits and hyphens, without a hyphen at the start or at the end",
        TextFormat.TimeZone => "the name of a time zone such as Europe/Paris",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private static string WriteHostAndPort(string host, int? port) => port switch
    {
        null => host,
        _ when host.IndexOf(':') >= 0 => string.Format(CultureInfo.InvariantCulture, "[{0}]:{1}", host, port),
        _ => string.Format(CultureInfo.InvariantCulture, "{0}:{1}", host, port),
    };

    // Four decimal numbers and nothing else: .NET also takes 10.1 and 0x0a.0.0.1.
    private static IPAddress? ParseIPv4(string text) => IPAddress.TryParse(text, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == text ? address : null;

    // .NET also takes brackets, a port and the name of a card.
    private static IPAddress? ParseIPv6(string text) =>
        text.IndexOf(':') >= 0 && text.All(static c => IsHexDigit(c) || c is ':' or '.') && IPAddress.TryParse(text, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6 ? address : null;

    /// <summary>Gets the usual spelling of an IPv6 address. An address that only counts on one cable has the card behind it, as in <c>fe80::1%eth0</c>. .NET would look for the card in this computer.</summary>
    private static string? NormalizeIPv6(string text)
    {
        int percent = text.IndexOf('%');
        if (percent < 0) return ParseIPv6(text)?.ToString();
        string card = text.Substring(percent + 1);
        bool isCard = card.Length is > 0 and <= MaxCardNameLength && card.All(static c => IsLetter(c) || IsDigit(c) || c is '.' or '-' or '_');
        return isCard && ParseIPv6(text.Substring(0, percent)) is { } address ? $"{address}%{card}" : null;
    }

    /// <summary>Gets whether one machine can have an address. The first and the last address of a network stand for the whole network.</summary>
    private static bool IsHost(byte[] address, int prefixLength)
    {
        // Not 0.x.x.x, not the loopback, and below the multicast addresses.
        if (address[0] is 0 or 127 or >= 224) return false;
        if (prefixLength >= 31) return true;
        uint value = ((uint)address[0] << 24) | ((uint)address[1] << 16) | ((uint)address[2] << 8) | address[3];
        uint hostMask = uint.MaxValue >> prefixLength;
        return (value & hostMask) != 0 && (value & hostMask) != hostMask;
    }

    /// <summary>Gets whether this can be a name of DNS or an IPv4 address.</summary>
    private static bool IsHostName(string name) =>
        name.Length is > 0 and <= MaxHostLength && name[0] is not ('.' or '-') && name.IndexOf("..", StringComparison.Ordinal) < 0 && name.All(static c => IsLetter(c) || IsDigit(c) || c is '.' or '-' or '_');

    private static string? NormalizeHardwareAddress(string text)
    {
        // Windows writes hyphens.
        string value = text.Replace('-', ':').ToLowerInvariant();
        string[] parts = value.Split(':');
        return parts.Length == 6 && parts.All(static part => part.Length == 2 && IsHexDigit(part[0]) && IsHexDigit(part[1])) ? value : null;
    }

    /// <summary>Gets whether a network accepts the name of a machine. <c>localhost</c> is every machine for itself, so it is no name.</summary>
    internal static bool IsMachineName(string name) =>
        name.Length is > 0 and <= MaxMachineNameLength && name[0] != '-' && name[name.Length - 1] != '-' && name.All(static c => IsLetter(c) || IsDigit(c) || c == '-') &&
        !name.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    // It is also a path below /usr/share/zoneinfo.
    private static bool IsTimeZone(string name) =>
        name.Length is > 0 and <= MaxTimeZoneLength && name.Split('/').All(static part => part.Length > 0 && IsLetter(part[0]) && part.All(static c => IsLetter(c) || IsDigit(c) || c is '_' or '-' or '+'));

    private static bool IsLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsHexDigit(char c) => IsDigit(c) || c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
}
