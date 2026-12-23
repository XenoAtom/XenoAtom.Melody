// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using SocketType = System.Net.Sockets.SocketType;

namespace XenoAtom.Melody.NetworkService;

/// <summary>The kernel of this machine. The end of the process closes it. Only a test that starts the service again in the same process has to dispose it.</summary>
internal sealed class NetworkKernel(ServiceLoop loop) : INetworkKernel, IDisposable
{
    private readonly List<DhcpSocket> _sockets = [];
    private RtNetlinkConnection? _connection;
    private RtNetlinkEvents? _events;
    private LoopWatch? _watch;

    // Opened at the first use, so that creating the service cannot fail.
    private RtNetlinkConnection Connection => _connection ??= RtNetlinkConnection.Open().ThrowIfError("Open rtnetlink");

    private RtNetlinkEvents Events => _events ??= RtNetlinkEvents.Open(
        RtNetlinkGroups.Links | RtNetlinkGroups.IPv4Addresses | RtNetlinkGroups.IPv4Routes | RtNetlinkGroups.IPv6Addresses | RtNetlinkGroups.IPv6Routes).ThrowIfError("Watch rtnetlink");

    public LinuxResult<KernelNetwork> Read()
    {
        // First the events, so that a change during the lists is a new one.
        Events.Clear();
        LinuxResult<RtLink[]> links = Connection.GetLinks();
        if (links.IsError) return links.Error;
        foreach (ref RtLink link in links.Value.AsSpan())
        {
            // The list also has a cable that the kernel does not use yet, and the first question of DHCP would get lost.
            if (!ManagedCard.IsManaged(link) || !link.Flags.HasFlag(InterfaceFlags.LowerUp)) continue;
            LinuxResult<RtLink> card = Connection.GetLink(link.Index);
            if (card.IsSuccess) link = card.Value; // One that is gone has an event, which brings the next reading.
        }

        LinuxResult<RtAddress[]> addresses = Connection.GetAddresses();
        if (addresses.IsError) return addresses.Error;
        LinuxResult<RtRoute[]> routes = Connection.GetRoutes();
        if (routes.IsError) return routes.Error;
        return LinuxResult<KernelNetwork>.Success(new KernelNetwork(links.Value, addresses.Value, routes.Value));
    }

    public async Task WaitForChangeAsync(CancellationToken cancellationToken)
    {
        _watch ??= loop.Watch(Events.Socket);
        await _watch.WaitAsync(EpollEvents.In, cancellationToken);
    }

    public LinuxResult SetUp(int linkIndex) => Connection.SetUp(linkIndex);

    public LinuxResult ReplaceAddress(RtAddress address) => Connection.ReplaceAddress(address);

    public LinuxResult RemoveAddress(RtAddress address) => Connection.RemoveAddress(address);

    public LinuxResult ReplaceRoute(RtRoute route) => Connection.ReplaceRoute(route);

    public LinuxResult RemoveRoute(RtRoute route) => Connection.RemoveRoute(route);

    // RandomNumberGenerator would load OpenSSL for this, which takes 20 to 60 ms at the boot. DHCP itself often needs less.
    public uint CreateRandomNumber()
    {
        uint number = 0;
        LinuxProcess.GetRandom(MemoryMarshal.AsBytes(new Span<uint>(ref number))).ThrowIfError("Get a random number");
        return number;
    }

    public IDhcpSocket OpenDhcpSocket(string cardName)
    {
        var socket = new DhcpSocket(this, cardName);
        _sockets.Add(socket);
        return socket;
    }

    public void Dispose()
    {
        foreach (DhcpSocket socket in _sockets.ToArray()) socket.Dispose();
        _watch?.Dispose();
        _events?.Dispose();
        _connection?.Dispose();
    }

    private sealed class DhcpSocket : IDhcpSocket
    {
        private const int ClientPort = 68;
        private const int ServerPort = 67;
        private const int SolSocket = 1;       // SOL_SOCKET
        private const int BindToDevice = 25;   // SO_BINDTODEVICE

        private static readonly IPEndPoint s_anyServer = new(IPAddress.Any, 0);

        private readonly NetworkKernel _kernel;
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        public DhcpSocket(NetworkKernel kernel, string cardName)
        {
            _kernel = kernel;
            try
            {
                _socket.EnableBroadcast = true;

                // Before the port: each card has its own socket for the same port. Without an address, the kernel also knows only from this where to send.
                _socket.SetRawSocketOption(SolSocket, BindToDevice, Encoding.UTF8.GetBytes(cardName));
                _socket.Bind(new IPEndPoint(IPAddress.Any, ClientPort));
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
        }

        public void Send(ReadOnlySpan<byte> message, IPv4 destination) => _socket.SendTo(message, SocketFlags.None, new IPEndPoint(destination.ToIPAddress(), ServerPort));

        public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, s_anyServer, cancellationToken);
            return result.RemoteEndPoint is IPEndPoint { Port: ServerPort } ? result.ReceivedBytes : 0;
        }

        public void Dispose()
        {
            _socket.Dispose();
            _kernel._sockets.Remove(this);
        }
    }
}
