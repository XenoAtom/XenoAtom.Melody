// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The process behind a stream of messages, as stated by the process that started it. The source itself never says who it is.
/// </summary>
/// <param name="Component">The component, such as <c>melody.system</c>.</param>
/// <param name="Generation">The generation of the component, or an empty string.</param>
/// <param name="Process">The name of the program.</param>
/// <param name="ProcessId">The process identifier.</param>
internal readonly record struct LogSource(string Component, string Generation, string Process, int ProcessId);

/// <summary>A request for messages of the log.</summary>
/// <param name="Id">Identifies the answer.</param>
/// <param name="Boot">0 for this boot, -1 for the one before.</param>
/// <param name="WarningsOnly">Leaves out the messages below a warning.</param>
/// <param name="Count">The maximum number of messages, the latest ones.</param>
internal readonly record struct LogQuery(int Id, int Boot, bool WarningsOnly, int Count);

/// <summary>
/// The packets between System, the sources and the log service, all on <c>SOCK_SEQPACKET</c> socket pairs.
/// </summary>
/// <remarks>
/// A source has a pair of its own and sends one message per packet: the number of messages it lost since the packet before
/// (4 bytes, little endian), then a <c>LogRecord</c>. System and the service have a control pair, whose packets start with a
/// <see cref="LogControl"/>.
/// </remarks>
internal static class LogServiceProtocol
{
    /// <summary>The size of the count of lost messages, before the record.</summary>
    internal const int HeaderSize = sizeof(uint);

    /// <summary>The largest packet. A longer message is cut.</summary>
    internal const int MaxPacketSize = 32 * 1024;

    /// <summary>The descriptor of the control socket in the service. 3 is the readiness pipe that every component gets.</summary>
    internal const int ControlFd = 4;

    /// <summary>The descriptor of <c>/dev/kmsg</c> in the service.</summary>
    internal const int KernelLogFd = 5;

    /// <summary>The descriptor of its own socket in a source.</summary>
    internal const int SourceFd = 4;

    private const int QuerySize = 14;

    internal static byte[] EncodeSource(in LogSource source) =>
        [(byte)LogControl.AddSource, .. Encoding.UTF8.GetBytes($"{source.Component}\n{source.Generation}\n{source.Process}\n{source.ProcessId}")];

    internal static bool TryDecodeSource(ReadOnlySpan<byte> packet, out LogSource source)
    {
        source = default;
        if (packet is not [(byte)LogControl.AddSource, .. var text]) return false;
        string[] parts = Encoding.UTF8.GetString(text).Split('\n');
        if (parts.Length != 4 || !int.TryParse(parts[3], out int pid)) return false;
        source = new LogSource(parts[0], parts[1], parts[2], pid);
        return true;
    }

    internal static byte[] EncodeQuery(in LogQuery query)
    {
        byte[] packet = new byte[QuerySize];
        packet[0] = (byte)LogControl.Query;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), query.Id);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(5), query.Boot);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(9), query.Count);
        packet[13] = query.WarningsOnly ? (byte)1 : (byte)0;
        return packet;
    }

    internal static bool TryDecodeQuery(ReadOnlySpan<byte> packet, out LogQuery query)
    {
        query = default;
        if (packet.Length != QuerySize || packet[0] != (byte)LogControl.Query) return false;
        query = new LogQuery(BinaryPrimitives.ReadInt32LittleEndian(packet[1..]), BinaryPrimitives.ReadInt32LittleEndian(packet[5..]),
            packet[13] != 0, BinaryPrimitives.ReadInt32LittleEndian(packet[9..]));
        return true;
    }

    /// <summary>Encodes a part of the answer to a query. An empty text ends the answer.</summary>
    internal static byte[] EncodeAnswer(int queryId, ReadOnlySpan<char> text)
    {
        byte[] packet = new byte[5 + Encoding.UTF8.GetByteCount(text)];
        packet[0] = (byte)LogControl.Answer;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), queryId);
        Encoding.UTF8.GetBytes(text, packet.AsSpan(5));
        return packet;
    }

    internal static bool TryDecodeAnswer(ReadOnlySpan<byte> packet, int queryId, out string text)
    {
        text = string.Empty;
        if (packet.Length < 5 || packet[0] != (byte)LogControl.Answer || BinaryPrimitives.ReadInt32LittleEndian(packet[1..]) != queryId) return false;
        text = Encoding.UTF8.GetString(packet[5..]);
        return true;
    }
}

/// <summary>The first byte of a packet between System and the log service.</summary>
internal enum LogControl : byte
{
    /// <summary>System adds a <see cref="LogSource"/>, whose socket comes with the packet.</summary>
    AddSource = 1,

    /// <summary>System sends a <see cref="LogQuery"/>.</summary>
    Query = 2,

    /// <summary>The service answers a query, in one or more packets.</summary>
    Answer = 3,

    /// <summary>The machine stops: the service stores what the sources sent, then ends.</summary>
    Stop = 4,
}
