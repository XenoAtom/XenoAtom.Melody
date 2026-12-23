// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.TimeService;

/// <summary>What the service needs of the kernel and of the network. A test replaces it.</summary>
internal interface ITimePlatform
{
    /// <summary>Sets the clock at once.</summary>
    LinuxResult SetClock(DateTimeOffset time);

    /// <summary>Corrects the clock slowly, and tells the kernel that it is right.</summary>
    LinuxResult AdjustClock(TimeSpan offset, TimeSpan maxError);

    /// <summary>Gets what an earlier process of this boot has kept, or <see langword="null"/> after a start of the machine.</summary>
    byte[]? ReadKept();

    /// <summary>Keeps something for the next process of this boot. It is lost when the machine stops.</summary>
    Task KeepAsync(ReadOnlyMemory<byte> content);

    /// <summary>Finds the addresses of a name. It can take many seconds and cannot be cancelled, but it never blocks the caller.</summary>
    /// <exception cref="System.Net.Sockets.SocketException">There is no such name, or nobody who knows it.</exception>
    Task<IPAddress[]> FindAddressesAsync(string host);

    /// <summary>Opens a socket with a new port, to which only the given server can send.</summary>
    /// <exception cref="System.Net.Sockets.SocketException">There is no way to the address.</exception>
    ITimeConnection Connect(IPAddress address, int port);
}

/// <summary>A connected UDP socket.</summary>
internal interface ITimeConnection : IDisposable
{
    /// <summary>Sends a packet.</summary>
    Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken);

    /// <summary>Waits for a packet and gets its length. What does not fit in the buffer is lost.</summary>
    Task<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}
