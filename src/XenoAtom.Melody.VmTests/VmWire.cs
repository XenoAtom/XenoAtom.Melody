// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Builder.Qemu;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The other end of the cable of a virtual machine with <see cref="VmNetwork.Wire"/>. The test reads what the card sends, and writes what it receives: whole Ethernet frames, without their checksum.
/// </summary>
/// <remarks>Nothing answers the machine but the test. Create it before the machine, so that it gets the first frame too.</remarks>
public sealed class VmWire : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20 };
    private readonly byte[] _buffer = new byte[64 * 1024];

    /// <summary>
    /// Creates the end of the test, and finds a port for the one of the machine.
    /// </summary>
    public VmWire()
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Ports = new QemuWire(((IPEndPoint)other.LocalEndPoint!).Port, ((IPEndPoint)_socket.LocalEndPoint!).Port);
    }

    /// <summary>
    /// Gets the ports of both ends.
    /// </summary>
    internal QemuWire Ports { get; }

    /// <summary>
    /// Waits for the next frame of the machine.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The frame: the address of the receiver, that of the sender, the type and the content.</returns>
    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                int length = await _socket.ReceiveAsync(_buffer, cancellationToken);
                return _buffer[..length];
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Windows tells here that a frame came to nobody, because the machine does not run yet or any more.
            }
        }
    }

    /// <summary>
    /// Sends a frame to the machine. It is lost when the machine does not run, as with a real cable.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken) =>
        await _socket.SendToAsync(frame, new IPEndPoint(IPAddress.Loopback, Ports.VmPort), cancellationToken);

    /// <inheritdoc />
    public void Dispose() => _socket.Dispose();
}
