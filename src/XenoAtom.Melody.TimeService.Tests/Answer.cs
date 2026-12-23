// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>Writes an answer as RFC 4330 describes it, without the code of the service.</summary>
internal sealed record Answer
{
    internal int Leap { get; init; }

    internal int Version { get; init; } = 4;

    internal int Mode { get; init; } = 4;

    internal int Stratum { get; init; } = 2;

    internal string Reference { get; init; } = "\0\0\0\0";

    internal ulong Origin { get; init; }

    internal ulong Received { get; init; }

    internal ulong Transmitted { get; init; }

    internal byte[] ToPacket(int length = 48)
    {
        byte[] packet = new byte[Math.Max(length, 48)];
        packet[0] = (byte)(Leap << 6 | Version << 3 | Mode);
        packet[1] = (byte)Stratum;
        Encoding.ASCII.GetBytes(Reference, packet.AsSpan(12));
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(24), Origin);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(32), Received);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(40), Transmitted);
        return packet[..length];
    }

    /// <summary>Gets the random number of a question.</summary>
    internal static ulong GetRandom(ReadOnlySpan<byte> question) => BinaryPrimitives.ReadUInt64BigEndian(question[40..]);

    internal static ulong ToNtp(DateTimeOffset time)
    {
        decimal seconds = (decimal)(time - new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).Ticks / TimeSpan.TicksPerSecond;
        decimal whole = decimal.Floor(seconds);
        return (ulong)(whole % 4294967296m) << 32 | (uint)decimal.Ceiling((seconds - whole) * 4294967296m);
    }
}
