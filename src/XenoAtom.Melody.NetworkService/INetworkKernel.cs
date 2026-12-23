// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.NetworkService;

/// <summary>The cards, addresses and routes of the machine at one moment.</summary>
internal sealed record KernelNetwork(RtLink[] Links, RtAddress[] Addresses, RtRoute[] Routes)
{
    /// <summary>A machine without a card.</summary>
    public static KernelNetwork Empty { get; } = new([], [], []);
}

/// <summary>What the service needs from the kernel. Everything that decides is outside of it, so a test replaces it.</summary>
internal interface INetworkKernel
{
    /// <summary>Reads the network as it is now. A managed card with a cable (<see cref="InterfaceFlags.LowerUp"/>) sends what it gets.</summary>
    LinuxResult<KernelNetwork> Read();

    /// <summary>Waits until something has changed since the last <see cref="Read"/>.</summary>
    Task WaitForChangeAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="RtNetlinkConnection.SetUp"/>
    LinuxResult SetUp(int linkIndex);

    /// <inheritdoc cref="RtNetlinkConnection.ReplaceAddress"/>
    LinuxResult ReplaceAddress(RtAddress address);

    /// <inheritdoc cref="RtNetlinkConnection.RemoveAddress"/>
    LinuxResult RemoveAddress(RtAddress address);

    /// <inheritdoc cref="RtNetlinkConnection.ReplaceRoute"/>
    LinuxResult ReplaceRoute(RtRoute route);

    /// <inheritdoc cref="RtNetlinkConnection.RemoveRoute"/>
    LinuxResult RemoveRoute(RtRoute route);

    /// <summary>Creates a number that nobody can guess.</summary>
    uint CreateRandomNumber();

    /// <summary>Opens the port of DHCP clients on one card.</summary>
    /// <exception cref="System.Net.Sockets.SocketException">The kernel refused it, for example because the card is gone.</exception>
    IDhcpSocket OpenDhcpSocket(string cardName);
}

/// <summary>Sends and receives the DHCP messages of one card, also when the card has no address.</summary>
internal interface IDhcpSocket : IDisposable
{
    /// <summary>Sends a message.</summary>
    /// <exception cref="System.Net.Sockets.SocketException">It was not sent, for example because the card has no cable.</exception>
    void Send(ReadOnlySpan<byte> message, IPv4 destination);

    /// <summary>Waits for a packet.</summary>
    /// <returns>Its length, or 0 when it does not come from the port of DHCP servers. The caller counts it, so that a flood of them does not go on in here.</returns>
    /// <exception cref="System.Net.Sockets.SocketException">The card is off, or gone.</exception>
    /// <exception cref="ObjectDisposedException">The socket was closed.</exception>
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}
