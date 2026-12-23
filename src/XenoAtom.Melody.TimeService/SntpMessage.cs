// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;

namespace XenoAtom.Melody.TimeService;

/// <summary>
/// A message of SNTP (RFC 4330), without what this service does not use. Its times are numbers with 32 bits for the seconds since 1900 and 32 bits for the rest.
/// </summary>
/// <param name="LeapIndicator">3 when the server does not know the time.</param>
/// <param name="Mode">4 in an answer.</param>
/// <param name="Stratum">The number of servers between this one and a real clock. 0 when the server refuses to answer.</param>
/// <param name="ReferenceId">With the stratum 0, four letters that tell why.</param>
/// <param name="OriginTime">The transmit time of the question.</param>
/// <param name="ReceiveTime">When the question arrived.</param>
/// <param name="TransmitTime">When the answer left.</param>
internal readonly record struct SntpMessage(int LeapIndicator, int Mode, int Stratum, uint ReferenceId, ulong OriginTime, ulong ReceiveTime, ulong TransmitTime)
{
    internal const int Size = 48;
    internal const int ServerMode = 4;
    internal const int UnknownTime = 3;
    internal const int MaxStratum = 15;

    // Version 4, from a client.
    private const byte QuestionHeader = (4 << 3) | 3;

    private static readonly DateTimeOffset s_epoch = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Gets whether the server does not want to be asked. Other codes, such as <c>INIT</c>, only mean that it does not know the time yet.</summary>
    internal bool IsRefusal => Stratum == 0 && ReferenceId is 0x52415445 /* RATE */ or 0x44454E59 /* DENY */ or 0x52535452 /* RSTR */;

    /// <summary>Creates a question.</summary>
    /// <param name="random">What the answer has to repeat. The time of this machine is nobody's business.</param>
    internal static byte[] CreateQuestion(ulong random)
    {
        byte[] packet = new byte[Size];
        packet[0] = QuestionHeader;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(40), random);
        return packet;
    }

    /// <summary>Reads a packet of a stranger.</summary>
    /// <param name="packet">The packet. What comes after the message, such as a signature, is not read.</param>
    /// <param name="message">The message. All its values are possible.</param>
    /// <returns><see langword="false"/> if the packet is too short.</returns>
    internal static bool TryRead(ReadOnlySpan<byte> packet, out SntpMessage message)
    {
        if (packet.Length < Size)
        {
            message = default;
            return false;
        }
        message = new SntpMessage(packet[0] >> 6, packet[0] & 7, packet[1], BinaryPrimitives.ReadUInt32BigEndian(packet[12..]),
            BinaryPrimitives.ReadUInt64BigEndian(packet[24..]), BinaryPrimitives.ReadUInt64BigEndian(packet[32..]), BinaryPrimitives.ReadUInt64BigEndian(packet[40..]));
        return true;
    }

    /// <summary>Converts a time of a message.</summary>
    /// <param name="time">The time.</param>
    /// <param name="near">The seconds start again at 0 every 136 years, for the first time in 2036. The result is the possible time that is the nearest to this one.</param>
    internal static DateTimeOffset ToTime(ulong time, DateTimeOffset near)
    {
        long nearSeconds = (near.UtcTicks - s_epoch.Ticks) / TimeSpan.TicksPerSecond;
        long seconds = nearSeconds + unchecked((int)((uint)(time >> 32) - (uint)nearSeconds));
        return s_epoch.AddTicks(seconds * TimeSpan.TicksPerSecond + ToTicks((uint)time));
    }

    /// <summary>Gets how long the server had the question. Negative when its clock jumped back meanwhile.</summary>
    internal TimeSpan GetServerTime()
    {
        // Also right when the seconds start again in between.
        long time = unchecked((long)(TransmitTime - ReceiveTime));
        return new TimeSpan((time >> 32) * TimeSpan.TicksPerSecond + ToTicks((uint)time));
    }

    private static long ToTicks(uint fraction) => (long)(((ulong)fraction * TimeSpan.TicksPerSecond) >> 32);
}
