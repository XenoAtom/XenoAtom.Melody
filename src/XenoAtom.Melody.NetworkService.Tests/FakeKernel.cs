// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.NetworkService.Tests;

/// <summary>
/// The network of a kernel in memory. It stays when the service starts again. It behaves like Linux where the service depends on it: an address ends by itself, takes its routes with it,
/// and a route needs an address.
/// </summary>
internal sealed class FakeKernel(TimeProvider time) : INetworkKernel
{
    private readonly Lock _gate = new();
    private readonly List<RtLink> _links = [new(1, "lo", 772, PhysicalAddress.Parse("00-00-00-00-00-00"), InterfaceFlags.Up | InterfaceFlags.Loopback | InterfaceFlags.LowerUp, 65536)];
    private readonly List<(RtAddress Address, DateTimeOffset End)> _addresses = [(new(1, IPAddress.Loopback, 8) { Scope = 254 }, DateTimeOffset.MaxValue)];
    private readonly List<RtRoute> _routes = [];
    private readonly Dictionary<string, FakeSocket> _sockets = [];
    private readonly HashSet<string> _cables = [];
    private readonly List<string> _changes = [];
    private readonly List<DhcpMessage> _received = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the servers on the cable of each card.</summary>
    public List<DhcpServer> Servers { get; } = [];

    /// <summary>Gets or sets a packet that always arrives when nothing else is there: somebody on the cable sends as fast as they can.</summary>
    public byte[]? Flood { get; set; }

    /// <summary>Gets or sets what happens while the service sends a message, on its thread.</summary>
    public Action? Sending { get; set; }

    /// <summary>Gets or sets what the kernel answers to the service that reads the network. It takes the events all the same.</summary>
    public LinuxError ReadError { get; set; }

    /// <summary>Gets how often the service could not read the network.</summary>
    public int FailedReadCount { get; private set; }

    /// <summary>Gets or sets what the kernel answers to each change, instead of doing it.</summary>
    public LinuxError Refusal { get; set; }

    /// <summary>Gets the cards that cannot be switched on, by their index, such as one for Wi-Fi without its firmware.</summary>
    public HashSet<int> DeadCards { get; } = [];

    /// <summary>Gets what the service has changed, in the order in which it did it.</summary>
    public string[] Changes
    {
        get
        {
            lock (_gate) return [.. _changes];
        }
    }

    /// <summary>Gets the DHCP messages of the service.</summary>
    public DhcpMessage[] Received
    {
        get
        {
            lock (_gate) return [.. _received];
        }
    }

    public void ClearHistory()
    {
        lock (_gate)
        {
            _changes.Clear();
            _received.Clear();
        }
    }

    /// <summary>Adds a card, which is still off.</summary>
    /// <param name="index">Its index in the kernel.</param>
    /// <param name="hasCable">Whether it is connected.</param>
    /// <param name="hardwareAddress">The last byte of its hardware address, or 0 for the index.</param>
    public void AddCard(int index, bool hasCable = true, byte hardwareAddress = 0) => Change(() =>
    {
        _links.Add(new RtLink(index, $"eth{index - 2}", RtLink.Ethernet, new PhysicalAddress([0x52, 0x54, 0, 0x12, 0x34, hardwareAddress == 0 ? (byte)index : hardwareAddress]), InterfaceFlags.None, 1500));
        if (hasCable) _cables.Add($"eth{index - 2}");
    });

    public void RemoveCard(string name) => Change(() =>
    {
        RtLink link = _links.Single(link => link.Name == name);
        _links.Remove(link);
        _addresses.RemoveAll(entry => entry.Address.LinkIndex == link.Index);
        _routes.RemoveAll(route => route.LinkIndex == link.Index);
        if (_sockets.Remove(name, out FakeSocket? socket)) socket.Fail();
    });

    public void SetCable(string name, bool hasCable) => Change(() =>
    {
        if (hasCable) _cables.Add(name);
        else _cables.Remove(name);
        UpdateCable(_links.FindIndex(link => link.Name == name));
    });

    /// <summary>Switches a card off. It keeps its addresses.</summary>
    public void SetDown(string name) => Change(() =>
    {
        int i = _links.FindIndex(link => link.Name == name);
        _links[i] = _links[i] with { Flags = _links[i].Flags & ~InterfaceFlags.Up };
        UpdateCable(i);
    });

    /// <summary>What a router message of IPv6 does.</summary>
    public void AddIPv6(int index, RtAddressFlags flags = RtAddressFlags.None) => Change(() =>
    {
        _addresses.RemoveAll(static entry => entry.Address.Address.AddressFamily == AddressFamily.InterNetworkV6);
        _addresses.Add((new RtAddress(index, IPAddress.Parse("2001:db8::15"), 64) { Flags = flags }, DateTimeOffset.MaxValue));
        _routes.Add(new RtRoute(index, IPAddress.IPv6Any, 0, IPAddress.Parse("fe80::2")) { Metric = 1024, Protocol = RtProtocol.RouterAdvertisement });
    });

    /// <summary>Gives the card what a previous process of the service, or somebody else, has given to it.</summary>
    public void SetAddress(RtAddress address, RtRoute? route = null) => Change(() =>
    {
        _links[_links.FindIndex(link => link.Index == address.LinkIndex)] = _links.Single(link => link.Index == address.LinkIndex) with { Flags = InterfaceFlags.Up | InterfaceFlags.LowerUp };
        _addresses.Add((address, GetEnd(address)));
        if (route is not null) _routes.Add(route);
    });

    /// <summary>Sends bytes to the service, as a stranger on the cable can.</summary>
    public void SendToService(string card, byte[] packet)
    {
        lock (_gate) _sockets[card].Add(packet);
    }

    public RtAddress[] GetIPv4(int index) => [.. Read().Value.Addresses.Where(address => address.LinkIndex == index && address.Address.AddressFamily == AddressFamily.InterNetwork)];

    public RtRoute[] GetRoutes(int index) => [.. Read().Value.Routes.Where(route => route.LinkIndex == index && route.Destination.AddressFamily == AddressFamily.InterNetwork)];

    public uint CreateRandomNumber() => (uint)Random.Shared.NextInt64();

    LinuxResult<KernelNetwork> INetworkKernel.Read()
    {
        lock (_gate)
        {
            if (_changed.Task.IsCompleted) _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ReadError == default) return Read();
            FailedReadCount++;
            return ReadError;
        }
    }

    public LinuxResult<KernelNetwork> Read()
    {
        lock (_gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            foreach ((RtAddress address, DateTimeOffset end) in _addresses.ToArray())
            {
                if (end <= now) Remove(address);
            }

            return LinuxResult<KernelNetwork>.Success(new KernelNetwork(
                [.. _links],
                [.. _addresses.Select(entry => entry.End == DateTimeOffset.MaxValue ? entry.Address : entry.Address with { ValidSeconds = (uint)(entry.End - now).TotalSeconds })],
                [.. _routes]));
        }
    }

    public async Task WaitForChangeAsync(CancellationToken cancellationToken)
    {
        Task changed;
        lock (_gate) changed = _changed.Task;
        await changed.WaitAsync(cancellationToken);
    }

    public LinuxResult SetUp(int linkIndex) => TryChange($"up {linkIndex}", () =>
    {
        if (DeadCards.Contains(linkIndex)) return LinuxError.OperationNotPermitted;
        int i = _links.FindIndex(link => link.Index == linkIndex);
        _links[i] = _links[i] with { Flags = _links[i].Flags | InterfaceFlags.Up };
        UpdateCable(i);
        return default;
    });

    public LinuxResult ReplaceAddress(RtAddress address) => TryChange($"set {address.Address}/{address.PrefixLength}", () =>
    {
        int i = _addresses.FindIndex(entry => IsSame(entry.Address, address));
        if (i >= 0) _addresses[i] = (address, GetEnd(address));
        else _addresses.Add((address, GetEnd(address)));
        return default;
    });

    public LinuxResult RemoveAddress(RtAddress address) => TryChange($"remove {address.Address}/{address.PrefixLength}", () => Remove(address) ? default : LinuxError.AddressNotAvailable);

    public LinuxResult ReplaceRoute(RtRoute route) => TryChange($"route {route.Gateway}", () =>
    {
        if (!_addresses.Any(entry => entry.Address.LinkIndex == route.LinkIndex && entry.Address.Address.Equals(route.Source))) return LinuxError.InvalidArgument;
        _routes.RemoveAll(other => other.IsDefault && other.Metric == route.Metric);
        _routes.Add(route);
        return default;
    });

    public LinuxResult RemoveRoute(RtRoute route) => TryChange($"remove route {route.Gateway}", () => _routes.Remove(route) ? default : LinuxError.NoSuchProcess);

    public IDhcpSocket OpenDhcpSocket(string cardName)
    {
        lock (_gate)
        {
            // Only the last process of the service has one.
            if (_sockets.Remove(cardName, out FakeSocket? previous)) previous.Dispose();
            return _sockets[cardName] = new FakeSocket(this, cardName);
        }
    }

    private static bool IsSame(RtAddress one, RtAddress two) => one.LinkIndex == two.LinkIndex && one.Address.Equals(two.Address) && one.PrefixLength == two.PrefixLength;

    private DateTimeOffset GetEnd(RtAddress address) => address.ValidSeconds == RtAddress.Forever ? DateTimeOffset.MaxValue : time.GetUtcNow().AddSeconds(address.ValidSeconds);

    private bool Remove(RtAddress address)
    {
        _routes.RemoveAll(route => address.Address.Equals(route.Source));
        return _addresses.RemoveAll(entry => IsSame(entry.Address, address)) > 0;
    }

    private void UpdateCable(int i)
    {
        bool hasCable = _cables.Contains(_links[i].Name) && _links[i].Flags.HasFlag(InterfaceFlags.Up);
        _links[i] = _links[i] with { Flags = hasCable ? _links[i].Flags | InterfaceFlags.LowerUp : _links[i].Flags & ~InterfaceFlags.LowerUp };
    }

    private void Change(Action change)
    {
        lock (_gate)
        {
            change();
            _changed.TrySetResult();
        }
    }

    private LinuxResult TryChange(string name, Func<LinuxError> change)
    {
        lock (_gate)
        {
            if (Refusal != default) return Refusal;
            LinuxError error = change();
            if (error != default) return error;
            _changes.Add(name);
            _changed.TrySetResult();
            return LinuxResult.Success;
        }
    }

    private void Receive(string card, DhcpMessage message)
    {
        lock (_gate)
        {
            if (!_cables.Contains(card)) throw new SocketException((int)SocketError.NetworkDown);
            _received.Add(message);
            foreach (DhcpServer server in Servers)
            {
                if (server.Answer(message) is { } answer) _sockets[card].Add(answer.ToBytes());
            }
        }
    }

    private sealed class FakeSocket(FakeKernel kernel, string card) : IDhcpSocket
    {
        private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
        private volatile bool _hasFailed;

        public void Add(byte[] packet) => _packets.Writer.TryWrite(packet);

        public void Fail()
        {
            _hasFailed = true;
            _packets.Writer.TryComplete();
        }

        public void Send(ReadOnlySpan<byte> message, IPv4 destination)
        {
            if (!DhcpMessage.TryParse(message, out DhcpMessage? request)) throw new InvalidDataException("The service has sent a wrong message.");
            kernel.Receive(card, request);
            kernel.Sending?.Invoke();
        }

        public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            try
            {
                if (!_packets.Reader.TryRead(out byte[]? packet)) packet = kernel.Flood ?? await _packets.Reader.ReadAsync(cancellationToken);
                int length = Math.Min(packet.Length, buffer.Length); // The kernel cuts what is longer.
                packet.AsMemory(0, length).CopyTo(buffer);
                return length;
            }
            catch (ChannelClosedException)
            {
                throw _hasFailed ? new SocketException((int)SocketError.NetworkDown) : new ObjectDisposedException(nameof(FakeSocket));
            }
        }

        public void Dispose() => _packets.Writer.TryComplete();
    }
}
