// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The packets that a process sends to the log service, on a <c>SOCK_SEQPACKET</c> socket of its own: one for each message.
/// </summary>
/// <remarks>
/// A packet is the number of messages that were lost since the packet before (4 bytes, little endian), then a <c>LogRecord</c>. It does not say who sends it: System tells the log service.
/// </remarks>
internal static class LogServiceProtocol
{
    /// <summary>The size of the count of lost messages, before the record.</summary>
    internal const int HeaderSize = sizeof(uint);

    /// <summary>The largest packet. A longer message is cut.</summary>
    internal const int MaxPacketSize = 32 * 1024;
}
