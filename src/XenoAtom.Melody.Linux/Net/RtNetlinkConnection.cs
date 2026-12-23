using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Lists and changes the cards, addresses and routes of this network namespace. The kernel answers while a request is sent, so no
/// method waits. The lists need no right, a change needs <c>CAP_NET_ADMIN</c>. An instance is for one thread at a time.
/// </summary>
/// <remarks>
/// <see cref="RtNetlink"/> has the few calls that PID 1 needs, without the types of this class.
/// </remarks>
public sealed class RtNetlinkConnection : IDisposable
{
    /// <summary>
    /// The most objects that one list contains. Routers on the cable can create routes, so a stranger has an influence on their number.
    /// </summary>
    public const int MaxListLength = 4096;

    private const ushort NewAddress = 20;    // RTM_NEWADDR
    private const ushort DeleteAddress = 21; // RTM_DELADDR
    private const ushort GetAddress = 22;    // RTM_GETADDR
    private const ushort NewRoute = 24;      // RTM_NEWROUTE
    private const ushort DeleteRoute = 25;   // RTM_DELROUTE
    private const ushort GetRoute = 26;      // RTM_GETROUTE

    private const int MaxRequestLength = 256;
    private const int ReceiveBufferLength = 64 * 1024; // The kernel sends at most 32 KiB at once.
    private const int MaxDatagrams = 4096;             // More than any list needs, and an end for each loop.
    private const int MaxAttempts = 3;

    private readonly OwnedFd _socket;
    private uint _sequence;

    private RtNetlinkConnection(OwnedFd socket) => _socket = socket;

    /// <summary>Opens a connection to the kernel.</summary>
    /// <returns>The connection, or the error of the kernel.</returns>
    public static LinuxResult<RtNetlinkConnection> Open()
    {
        var socket = NetlinkSocket.Create(NetlinkProtocol.Route);
        return socket.IsError ? socket.Error : LinuxResult<RtNetlinkConnection>.Success(new RtNetlinkConnection(socket.Value));
    }

    /// <summary>Lists the network cards, the loopback included. A card may lose packets for a moment after it got its cable, see <see cref="GetLink"/>.</summary>
    /// <returns>The cards, or the error of the kernel.</returns>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult<RtLink[]> GetLinks() => List<RtLink, IfInfoMsg>(RtNetlink.RtmGetLink, RtNetlink.RtmNewLink, RtLink.TryParse);

    /// <summary>
    /// Gets one network card. If it has a cable (<see cref="InterfaceFlags.LowerUp"/>), it sends what it gets. The list of <see cref="GetLinks"/> does not promise this: a driver reports a
    /// cable before the kernel opens the queue of the card, and packets in between are lost without an error. For this question, the kernel opens the queue before it answers.
    /// </summary>
    /// <param name="linkIndex">The index of the card.</param>
    /// <returns>The card, or the error of the kernel: <see cref="LinuxError.NoSuchDevice"/> when it is gone.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="linkIndex"/> is not positive.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult<RtLink> GetLink(int linkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(linkIndex);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], RtNetlink.RtmGetLink, NetlinkMessageFlags.Ack, ++_sequence);
        request.Append(new IfInfoMsg { Index = linkIndex });
        var links = new List<RtLink>(1);
        var answer = new RtNetlinkAnswer<RtLink>(_sequence, RtNetlink.RtmNewLink, links, RtLink.TryParse);
        var result = Exchange(request.Complete(), ref answer);
        return result.IsError ? result.Error : links.Count == 1 ? LinuxResult<RtLink>.Success(links[0]) : LinuxError.ProtocolError;
    }

    /// <summary>Lists the IPv4 and IPv6 addresses of all cards.</summary>
    /// <returns>The addresses, or the error of the kernel.</returns>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult<RtAddress[]> GetAddresses() => List<RtAddress, IfAddrMsg>(GetAddress, NewAddress, RtAddress.TryParse);

    /// <summary>Lists the IPv4 and IPv6 routes of the main table that lead to one card.</summary>
    /// <returns>The routes, or the error of the kernel.</returns>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult<RtRoute[]> GetRoutes() => List<RtRoute, RtMsg>(GetRoute, NewRoute, RtRoute.TryParse);

    /// <summary>Switches a card on.</summary>
    /// <param name="linkIndex">The index of the card.</param>
    /// <returns>The answer of the kernel.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="linkIndex"/> is not positive.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult SetUp(int linkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(linkIndex);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], RtNetlink.RtmNewLink, NetlinkMessageFlags.Ack, ++_sequence);
        request.Append(new IfInfoMsg { Index = linkIndex, Flags = InterfaceFlags.Up, Change = InterfaceFlags.Up });
        return Send(request.Complete());
    }

    /// <summary>
    /// Gives a card an address, or changes the lifetime of an address that it has. Connections that use the address go on.
    /// </summary>
    /// <param name="address">The address. The kernel removes it after <see cref="RtAddress.ValidSeconds"/>.</param>
    /// <returns>The answer of the kernel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="address"/> has no card, or a prefix that is too long.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult ReplaceAddress(RtAddress address)
    {
        Validate(address);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], NewAddress, NetlinkMessageFlags.Ack | NetlinkMessageFlags.Create | NetlinkMessageFlags.Replace, ++_sequence);
        AppendAddress(ref request, address);
        Span<byte> info = stackalloc byte[16];
        MemoryMarshal.Write(info, new IfaCacheInfo { Preferred = address.ValidSeconds, Valid = address.ValidSeconds });
        request.AppendAttribute(RtAddress.AttributeCacheInfo, info);
        return Send(request.Complete());
    }

    /// <summary>
    /// Removes an address from a card, and with it the routes that need it. The other IPv4 addresses of the same network go too when
    /// this was the first one.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <returns>The answer of the kernel: <see cref="LinuxError.AddressNotAvailable"/> when the card does not have the address.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="address"/> has no card, or a prefix that is too long.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult RemoveAddress(RtAddress address)
    {
        Validate(address);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], DeleteAddress, NetlinkMessageFlags.Ack, ++_sequence);
        AppendAddress(ref request, address);
        return Send(request.Complete());
    }

    /// <summary>
    /// Adds a route, or replaces the one with the same destination and the same <see cref="RtRoute.Metric"/>.
    /// </summary>
    /// <param name="route">The route.</param>
    /// <returns>The answer of the kernel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="route"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="route"/> has no card, a prefix that is too long, or addresses of two families.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult ReplaceRoute(RtRoute route)
    {
        Validate(route);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], NewRoute, NetlinkMessageFlags.Ack | NetlinkMessageFlags.Create | NetlinkMessageFlags.Replace, ++_sequence);
        AppendRoute(ref request, route, scope: route.Gateway is null ? RtRoute.ScopeLink : (byte)0);
        if (route.Source is not null) request.AppendAttribute(RtRoute.AttributeSource, GetBytes(route.Source, stackalloc byte[16]));
        if (route.Mtu > 0)
        {
            Span<byte> mtu = stackalloc byte[8];
            MemoryMarshal.Write(mtu, new RtAttr { Length = 8, Type = RtRoute.AttributeMetricsMtu });
            MemoryMarshal.Write(mtu[4..], (uint)route.Mtu);
            request.AppendAttribute(RtRoute.AttributeMetrics, mtu);
        }

        return Send(request.Complete());
    }

    /// <summary>Removes the route with the same destination, card, gateway, creator and <see cref="RtRoute.Metric"/>.</summary>
    /// <param name="route">The route, as <see cref="GetRoutes"/> has given it.</param>
    /// <returns>The answer of the kernel: <see cref="LinuxError.NoSuchProcess"/> when there is no such route.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="route"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="route"/> has no card, a prefix that is too long, or addresses of two families.</exception>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public LinuxResult RemoveRoute(RtRoute route)
    {
        Validate(route);
        var request = new RtNetlinkRequest(stackalloc byte[MaxRequestLength], DeleteRoute, NetlinkMessageFlags.Ack, ++_sequence);
        AppendRoute(ref request, route, RtRoute.ScopeNowhere);
        return Send(request.Complete());
    }

    /// <inheritdoc />
    public void Dispose() => _socket.Dispose();

    private static void Validate(RtAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.LinkIndex <= 0) throw new ArgumentException("The address has no card.", nameof(address));
        ValidatePrefix(address.Address, address.PrefixLength, nameof(address));
    }

    private static void Validate(RtRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.LinkIndex <= 0) throw new ArgumentException("The route has no card.", nameof(route));
        ValidatePrefix(route.Destination, route.PrefixLength, nameof(route));
        if ((route.Gateway ?? route.Destination).AddressFamily != route.Destination.AddressFamily || (route.Source ?? route.Destination).AddressFamily != route.Destination.AddressFamily)
            throw new ArgumentException("The addresses of a route are either all IPv4 or all IPv6.", nameof(route));
    }

    private static void ValidatePrefix(IPAddress address, int prefixLength, string parameterName)
    {
        if (prefixLength < 0 || prefixLength > RtFamily.GetAddressLength(RtFamily.Get(address)) * 8)
            throw new ArgumentException($"A prefix of {prefixLength} bits does not fit to {address}.", parameterName);
    }

    private static void AppendAddress(ref RtNetlinkRequest request, RtAddress address)
    {
        request.Append(new IfAddrMsg
        {
            Family = RtFamily.Get(address.Address),
            PrefixLength = (byte)address.PrefixLength,
            Scope = address.Scope,
            Index = (uint)address.LinkIndex,
        });

        Span<byte> buffer = stackalloc byte[16];
        var bytes = GetBytes(address.Address, buffer);
        request.AppendAttribute(RtAddress.AttributeLocal, bytes);
        request.AppendAttribute(RtAddress.AttributeAddress, bytes);
        if (bytes.Length == 4 && address.PrefixLength < 31)
        {
            // The last address of the network. The kernel does not find it by itself.
            var host = uint.MaxValue >> address.PrefixLength;
            for (var i = 0; i < 4; i++) bytes[i] |= (byte)(host >> (24 - i * 8));
            request.AppendAttribute(RtAddress.AttributeBroadcast, bytes);
        }
    }

    // What identifies a route. A route that is removed has the scope "nowhere", which stands for every scope.
    private static void AppendRoute(ref RtNetlinkRequest request, RtRoute route, byte scope)
    {
        request.Append(new RtMsg
        {
            Family = RtFamily.Get(route.Destination),
            DestinationLength = (byte)route.PrefixLength,
            Table = RtRoute.MainTable,
            Protocol = route.Protocol,
            Scope = scope,
            Type = RtRoute.TypeUnicast,
            Flags = route.IsGatewayOnLink ? RtRoute.FlagOnLink : 0,
        });

        Span<byte> buffer = stackalloc byte[16];
        if (route.PrefixLength > 0) request.AppendAttribute(RtRoute.AttributeDestination, GetBytes(route.Destination, buffer));
        request.AppendAttribute(RtRoute.AttributeLink, (uint)route.LinkIndex);
        if (route.Gateway is not null) request.AppendAttribute(RtRoute.AttributeGateway, GetBytes(route.Gateway, buffer));
        if (route.Metric != 0) request.AppendAttribute(RtRoute.AttributeMetric, route.Metric);
    }

    private static Span<byte> GetBytes(IPAddress address, Span<byte> buffer)
    {
        address.TryWriteBytes(buffer, out var length);
        return buffer[..length];
    }

    // Sends a request that has no other answer than its error code.
    private LinuxResult Send(ReadOnlySpan<byte> request)
    {
        var answer = new RtNetlinkAnswer<object>(_sequence, answerType: 0, items: null, parser: null);
        return Exchange(request, ref answer);
    }

    private LinuxResult<T[]> List<T, THeader>(ushort requestType, ushort answerType, RtPayloadParser<T> parser)
        where T : class
        where THeader : unmanaged
    {
        Span<byte> buffer = stackalloc byte[MaxRequestLength];
        for (var attempt = 1; ; attempt++)
        {
            var request = new RtNetlinkRequest(buffer, requestType, NetlinkMessageFlags.Dump, ++_sequence);
            request.Append(default(THeader));

            var items = new List<T>();
            var answer = new RtNetlinkAnswer<T>(_sequence, answerType, items, parser);
            var result = Exchange(request.Complete(), ref answer);
            if (result.IsError) return result.Error;

            // Something changed while the kernel made the list, so an object may be missing. After some attempts, take what is there:
            // the change also gives an event, and the caller asks again.
            if (!answer.IsInconsistent || attempt == MaxAttempts) return LinuxResult<T[]>.Success([.. items]);
        }
    }

    private LinuxResult Exchange<T>(ReadOnlySpan<byte> request, ref RtNetlinkAnswer<T> answer) where T : class
    {
        using var lease = _socket.Borrow();
        var buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferLength);
        try
        {
            // An answer that an earlier error left behind would fill the queue.
            RtNetlinkEvents.Drain(lease.Fd, buffer, MaxDatagrams);
            var sent = NetlinkSocket.SendToKernel(lease.Fd, request);
            if (sent.IsError) return sent.Error;

            for (var i = 0; i < MaxDatagrams; i++)
            {
                var received = NetlinkSocket.Receive(lease.Fd, buffer, out var sender);

                // Only the kernel has the port 0. What a program with CAP_NET_ADMIN sends to this socket does not count, also when it is too long.
                if (sender.Pid != 0 || received.Error == LinuxError.Interrupted) continue;
                if (received.IsError) return received.Error;
                if (answer.Read(buffer.AsSpan(0, received.Value))) return answer.Result;
            }

            return LinuxError.ProtocolError;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal delegate bool RtPayloadParser<T>(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out T? value) where T : class;

/// <summary>
/// Reads the answer to one request from the datagrams of the kernel.
/// </summary>
/// <param name="sequence">The number of the request.</param>
/// <param name="answerType">The type of the messages of a list, or 0 when the request has no list.</param>
/// <param name="items">Where the objects of the list go.</param>
/// <param name="parser">Reads one object.</param>
internal struct RtNetlinkAnswer<T>(uint sequence, ushort answerType, List<T>? items, RtPayloadParser<T>? parser) where T : class
{
    /// <summary>Gets the result, once <see cref="Read"/> has returned <see langword="true"/>.</summary>
    public LinuxResult Result { get; private set; }

    /// <summary>Gets a value indicating whether something changed while the kernel made the list.</summary>
    public bool IsInconsistent { get; private set; }

    /// <summary>Reads one datagram.</summary>
    /// <returns><see langword="true"/> when the answer is complete.</returns>
    public bool Read(ReadOnlySpan<byte> datagram)
    {
        var reader = new NetlinkMessageReader(datagram);
        while (reader.TryRead(out var header, out var payload))
        {
            if (header.Seq != sequence) continue; // The answer to an earlier request
            if ((header.Flags & NetlinkMessageFlags.DumpInterrupted) != 0) IsInconsistent = true;

            if (header.Type is NlMsgHdr.TypeError or NlMsgHdr.TypeDone)
            {
                Result = ReadStatus(payload);
                return true;
            }

            // What cannot be read is left out: a type of card or route of which this class knows nothing.
            if (header.Type == answerType && items is { Count: < RtNetlinkConnection.MaxListLength } && parser!(payload, out var item)) items.Add(item);
        }

        if (!reader.IsMalformed) return false;
        Result = LinuxError.ProtocolError;
        return true;
    }

    private static LinuxResult ReadStatus(ReadOnlySpan<byte> payload)
        => !MemoryMarshal.TryRead(payload, out int status) ? LinuxError.ProtocolError
            : status == 0 ? LinuxResult.Success
            : status is < 0 and >= -LinuxError.MaxKernelErrno ? new LinuxError(-status)
            : LinuxError.ProtocolError;
}
