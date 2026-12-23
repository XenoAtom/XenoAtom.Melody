using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using SocketType = System.Net.Sockets.SocketType;

namespace XenoAtom.Linux.Tests;

[TestClass]
public sealed class RtNetlinkTests
{
    private const ushort NewLink = 16;
    private const ushort NewAddress = 20;
    private const ushort NewRoute = 24;
    private const uint Sequence = 7;

    [TestMethod]
    public void A_card_is_read()
    {
        Assert.IsTrue(RtLink.TryParse(Payload(WriteLink), out var link));
        Assert.AreEqual(new RtLink(2, "eth0", RtLink.Ethernet, PhysicalAddress.Parse("52-54-00-12-34-56"), InterfaceFlags.Up | InterfaceFlags.LowerUp, 1500), link);
    }

    [TestMethod]
    public void An_address_is_read()
    {
        Assert.IsTrue(RtAddress.TryParse(Payload(WriteAddress), out var address));
        Assert.AreEqual(new RtAddress(2, IPAddress.Parse("10.0.2.15"), 24) { ValidSeconds = 86400, Flags = RtAddressFlags.Secondary }, address);
    }

    [TestMethod]
    public void A_route_is_read()
    {
        Assert.IsTrue(RtRoute.TryParse(Payload(WriteRoute), out var route));
        Assert.AreEqual(new RtRoute(2, IPAddress.Any, 0, IPAddress.Parse("10.0.2.2")) { Metric = 102, Protocol = RtProtocol.Dhcp, Source = IPAddress.Parse("10.0.2.15"), Mtu = 1400 }, route);
        Assert.IsTrue(route!.IsDefault);
    }

    [TestMethod]
    public void A_route_that_is_not_for_one_card_in_the_main_table_is_left_out()
    {
        Assert.IsFalse(RtRoute.TryParse(Payload(static (ref RtNetlinkRequest request) =>
        {
            request.Append(new RtMsg { Family = 2, Table = 255, Type = 1 }); // Table "local"
            request.AppendAttribute(4, 2u);
        }), out _));
        Assert.IsFalse(RtRoute.TryParse(Payload(static (ref RtNetlinkRequest request) =>
        {
            request.Append(new RtMsg { Family = 2, Table = 254, Type = 7 }); // Unreachable
            request.AppendAttribute(4, 2u);
        }), out _));
        Assert.IsFalse(RtRoute.TryParse(Payload(static (ref RtNetlinkRequest request) => request.Append(new RtMsg { Family = 2, Table = 254, Type = 1 })), out _)); // No card
    }

    [TestMethod]
    public void A_list_is_read_from_several_datagrams()
    {
        var links = new List<RtLink>();
        var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, links, RtLink.TryParse);

        Assert.IsFalse(answer.Read([.. Message(NewLink, WriteLink), .. Message(NewLink, WriteLink)]));
        Assert.IsFalse(answer.Read(Message(NewLink, WriteLink, sequence: Sequence - 1)));                  // The answer to another request
        Assert.IsFalse(answer.Read(Message(NewAddress, WriteAddress)));                                    // Not what was asked for
        Assert.IsTrue(answer.Read([.. Message(NewLink, WriteLink), .. Status(NlMsgHdr.TypeDone, 0)]));

        Assert.IsTrue(answer.Result.IsSuccess);
        Assert.IsFalse(answer.IsInconsistent);
        Assert.HasCount(3, links);
    }

    [TestMethod]
    public void A_list_that_changed_meanwhile_is_reported()
    {
        var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, [], RtLink.TryParse);
        Assert.IsTrue(answer.Read([.. Message(NewLink, WriteLink, flags: NetlinkMessageFlags.Multi | NetlinkMessageFlags.DumpInterrupted), .. Status(NlMsgHdr.TypeDone, 0)]));
        Assert.IsTrue(answer.IsInconsistent);
    }

    [TestMethod]
    public void A_list_has_an_end()
    {
        var links = new List<RtLink>();
        var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, links, RtLink.TryParse);
        var message = Message(NewLink, WriteLink);
        for (var i = 0; i < RtNetlinkConnection.MaxListLength + 10; i++) Assert.IsFalse(answer.Read(message));
        Assert.HasCount(RtNetlinkConnection.MaxListLength, links);
    }

    [TestMethod]
    [DataRow(NlMsgHdr.TypeError, 0, 0)]
    [DataRow(NlMsgHdr.TypeError, -17, 17)]
    [DataRow(NlMsgHdr.TypeDone, -4, 4)]
    [DataRow(NlMsgHdr.TypeError, 5, 71)] // Not an error of the kernel
    [DataRow(NlMsgHdr.TypeError, int.MinValue, 71)]
    public void The_status_ends_an_answer(ushort type, int status, int expected)
    {
        var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, [], RtLink.TryParse);
        Assert.IsTrue(answer.Read(Status(type, status)));
        Assert.AreEqual(new LinuxError(expected), answer.Result.Error);
    }

    [TestMethod]
    public void A_message_with_a_wrong_length_is_an_error()
    {
        foreach (var length in new uint[] { 0, 15, 200, uint.MaxValue })
        {
            var message = Message(NewLink, WriteLink);
            MemoryMarshal.Write(message, length);
            var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, [], RtLink.TryParse);
            Assert.IsTrue(answer.Read(message), length.ToString());
            Assert.AreEqual(LinuxError.ProtocolError, answer.Result.Error);
        }
    }

    [TestMethod]
    public void A_message_that_is_cut_or_changed_never_throws()
    {
        var random = new Random(20261223);
        foreach (var write in new WriteMessage[] { WriteLink, WriteAddress, WriteRoute })
        {
            var payload = Payload(write);
            for (var length = 0; length < payload.Length; length++) ParseAll(payload.AsSpan(0, length));

            for (var i = 0; i < 20_000; i++)
            {
                var changed = payload.ToArray();
                for (var n = random.Next(1, 5); n > 0; n--) changed[random.Next(changed.Length)] = (byte)random.Next(256);
                ParseAll(changed);
            }
        }

        static void ParseAll(ReadOnlySpan<byte> payload)
        {
            RtLink.TryParse(payload, out _);
            RtAddress.TryParse(payload, out _);
            RtRoute.TryParse(payload, out _);

            var answer = new RtNetlinkAnswer<RtLink>(Sequence, NewLink, [], RtLink.TryParse);
            answer.Read(payload);
        }
    }

    [TestMethod]
    public void Wrong_arguments_are_refused_before_the_kernel_is_asked()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux live integration test skipped on non-Linux host platform.");

        using var connection = RtNetlinkConnection.Open().ThrowIfError();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => connection.GetLink(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => connection.SetUp(0));
        Assert.ThrowsExactly<ArgumentException>(() => connection.ReplaceAddress(new RtAddress(0, IPAddress.Loopback, 8)));
        Assert.ThrowsExactly<ArgumentException>(() => connection.ReplaceAddress(new RtAddress(1, IPAddress.Loopback, 33)));
        Assert.ThrowsExactly<ArgumentException>(() => connection.ReplaceRoute(new RtRoute(1, IPAddress.Any, 0, IPAddress.IPv6Loopback)));
    }

    [TestMethod]
    public void Linux_RtNetlink_AddsListsAndRemovesAddressesAndRoutes() => NetworkNamespace.Run(static () =>
    {
        NetworkNamespace.Ip("link add v0 type veth");
        using var connection = RtNetlinkConnection.Open().ThrowIfError();
        using var events = RtNetlinkEvents.Open(RtNetlinkGroups.Links | RtNetlinkGroups.IPv4Addresses).ThrowIfError();

        var links = connection.GetLinks().ThrowIfError();
        var card = links.Single(static link => link.Name == "v0");
        Assert.AreEqual(RtLink.Ethernet, card.HardwareType);
        Assert.AreEqual(6, card.HardwareAddress.GetAddressBytes().Length);
        Assert.AreEqual(InterfaceFlags.None, card.Flags & (InterfaceFlags.Up | InterfaceFlags.LowerUp));
        Assert.IsTrue(links.Any(static link => (link.Flags & InterfaceFlags.Loopback) != 0));
        Assert.AreEqual(card, connection.GetLink(card.Index).ThrowIfError());
        Assert.AreEqual(LinuxError.NoSuchDevice, connection.GetLink(int.MaxValue).Error);

        // The cable is there when both ends are on.
        Assert.IsTrue(events.Clear());
        connection.SetUp(card.Index).ThrowIfError();
        Assert.IsTrue(CanRead(events));
        connection.SetUp(links.Single(static link => link.Name == "veth0").Index).ThrowIfError();
        Assert.AreNotEqual(InterfaceFlags.None, connection.GetLinks().ThrowIfError().Single(static link => link.Name == "v0").Flags & InterfaceFlags.LowerUp);

        Assert.IsTrue(events.Clear());
        Assert.IsFalse(CanRead(events));
        var address = new RtAddress(card.Index, IPAddress.Parse("192.0.2.10"), 24) { ValidSeconds = 600 };
        connection.ReplaceAddress(address).ThrowIfError();
        Assert.IsTrue(CanRead(events));
        AssertAddress(connection, address);

        // The same address again changes only its lifetime.
        connection.ReplaceAddress(address with { ValidSeconds = 1200 }).ThrowIfError();
        AssertAddress(connection, address with { ValidSeconds = 1200 });
        connection.ReplaceAddress(address with { ValidSeconds = RtAddress.Forever }).ThrowIfError();
        AssertAddress(connection, address with { ValidSeconds = RtAddress.Forever });

        var route = new RtRoute(card.Index, IPAddress.Any, 0, IPAddress.Parse("192.0.2.1")) { Metric = 102, Protocol = RtProtocol.Dhcp, Source = address.Address, Mtu = 1400 };
        connection.ReplaceRoute(route with { Gateway = IPAddress.Parse("192.0.2.254") }).ThrowIfError();
        connection.ReplaceRoute(route).ThrowIfError();
        connection.ReplaceRoute(route).ThrowIfError();
        Assert.AreEqual(route, connection.GetRoutes().ThrowIfError().Single(static other => other.IsDefault));

        // A router that is not in the network of the address, as some providers have it.
        var far = route with { Gateway = IPAddress.Parse("198.51.100.1"), Metric = 103 };
        Assert.IsTrue(connection.ReplaceRoute(far).IsError);
        far = far with { IsGatewayOnLink = true };
        connection.ReplaceRoute(far).ThrowIfError();
        Assert.AreEqual(far, connection.GetRoutes().ThrowIfError().Single(static other => other.Metric == 103));
        connection.RemoveRoute(far).ThrowIfError();

        Assert.AreEqual(LinuxError.NoSuchProcess, connection.RemoveRoute(far).Error);
        connection.RemoveRoute(route).ThrowIfError();
        Assert.IsFalse(connection.GetRoutes().ThrowIfError().Any(static other => other.IsDefault));

        // An address takes its routes with it.
        connection.ReplaceRoute(route).ThrowIfError();
        connection.RemoveAddress(address).ThrowIfError();
        Assert.IsFalse(connection.GetRoutes().ThrowIfError().Any(static other => other.IsDefault));
        Assert.IsFalse(connection.GetAddresses().ThrowIfError().Any(other => other.Address.Equals(address.Address)));
        Assert.AreEqual(LinuxError.AddressNotAvailable, connection.RemoveAddress(address).Error);
    });

    [TestMethod]
    public void Linux_RtNetlink_ACardWithACableLosesNothing() => NetworkNamespace.Run(static () =>
    {
        NetworkNamespace.Ip("link add v0 type veth");
        using var connection = RtNetlinkConnection.Open().ThrowIfError();
        var card = connection.GetLinks().ThrowIfError().Single(static link => link.Name == "v0").Index;
        connection.SetUp(card).ThrowIfError();
        using var sender = OpenSocket("v0", 0);
        using var receiver = OpenSocket("veth0", 5000);
        var everybody = new IPEndPoint(IPAddress.Broadcast, 5000);
        Span<byte> buffer = stackalloc byte[8];

        // The cable is there when both ends are on. This thread looks at one end while another one switches the other end on.
        for (var i = 0; i < 100; i++)
        {
            NetworkNamespace.Ip("link set veth0 down");
            var plugging = new Thread(static () => NetworkNamespace.Ip("link set veth0 up"));
            plugging.Start();
            while (!connection.GetLink(card).ThrowIfError().Flags.HasFlag(InterfaceFlags.LowerUp))
            {
            }

            sender.SendTo([(byte)i], everybody);
            plugging.Join();
            Assert.AreEqual(1, receiver.Receive(buffer), $"Packet {i}");
            Assert.AreEqual((byte)i, buffer[0]);
        }

        static Socket OpenSocket(string card, int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true, ReceiveTimeout = 2000 };
            socket.SetRawSocketOption(1, 25, Encoding.ASCII.GetBytes(card)); // SO_BINDTODEVICE
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            return socket;
        }
    });

    [TestMethod]
    public void Linux_RtNetlink_TheKernelRemovesAnAddressWhoseTimeIsOver() => NetworkNamespace.Run(static () =>
    {
        NetworkNamespace.Ip("link add v0 type veth");
        using var connection = RtNetlinkConnection.Open().ThrowIfError();
        using var events = RtNetlinkEvents.Open(RtNetlinkGroups.IPv4Addresses).ThrowIfError();
        var card = connection.GetLinks().ThrowIfError().Single(static link => link.Name == "v0");
        connection.SetUp(card.Index).ThrowIfError();
        connection.ReplaceAddress(new RtAddress(card.Index, IPAddress.Parse("192.0.2.10"), 24) { ValidSeconds = 1 }).ThrowIfError();

        events.Clear();
        Assert.IsTrue(CanRead(events, milliseconds: 10_000));
        Assert.IsFalse(connection.GetAddresses().ThrowIfError().Any(other => other.LinkIndex == card.Index && other.Address.AddressFamily == AddressFamily.InterNetwork));
    });

    [TestMethod]
    public void Linux_RtNetlink_ReadsAListOfSeveralDatagrams() => NetworkNamespace.Run(static () =>
    {
        NetworkNamespace.Ip("link add v0 type veth");
        using var connection = RtNetlinkConnection.Open().ThrowIfError();
        using var events = RtNetlinkEvents.Open(RtNetlinkGroups.IPv4Addresses).ThrowIfError();
        var card = connection.GetLinks().ThrowIfError().Single(static link => link.Name == "v0");
        const int count = 3000;
        for (var i = 0; i < count; i++) connection.ReplaceAddress(new RtAddress(card.Index, new IPAddress([10, 1, (byte)(i >> 8), (byte)i]), 32)).ThrowIfError();

        Assert.HasCount(count, connection.GetAddresses().ThrowIfError().Where(other => other.LinkIndex == card.Index));

        // The queue was too small for so many events. This is not an error: the socket still tells that something has changed.
        Assert.IsTrue(CanRead(events));
        Assert.IsTrue(events.Clear());
        Assert.IsFalse(CanRead(events));
    });

    private static void AssertAddress(RtNetlinkConnection connection, RtAddress expected)
    {
        var address = connection.GetAddresses().ThrowIfError().Single(other => other.Address.Equals(expected.Address));
        var state = address.Flags & (RtAddressFlags.Permanent | RtAddressFlags.Secondary);
        Assert.AreEqual(expected.ValidSeconds == RtAddress.Forever ? RtAddressFlags.Permanent : RtAddressFlags.None, state);
        if (expected.ValidSeconds != RtAddress.Forever)
        {
            Assert.IsInRange(expected.ValidSeconds - 5, expected.ValidSeconds, address.ValidSeconds);
            address = address with { ValidSeconds = expected.ValidSeconds };
        }

        Assert.AreEqual(expected, address with { Flags = expected.Flags });
    }

    private static bool CanRead(RtNetlinkEvents events, int milliseconds = 0)
    {
        using var lease = events.Socket.Borrow();
        Span<PollFd> descriptors = [new PollFd(lease.Fd, PollEvents.In)];
        return Poll.Wait(descriptors, TimeSpan.FromMilliseconds(milliseconds)).ThrowIfError() > 0;
    }

    private delegate void WriteMessage(ref RtNetlinkRequest message);

    private static void WriteLink(ref RtNetlinkRequest message)
    {
        message.Append(new IfInfoMsg { Type = RtLink.Ethernet, Index = 2, Flags = InterfaceFlags.Up | InterfaceFlags.LowerUp });
        message.AppendAttribute(3, "eth0\0"u8);
        message.AppendAttribute(4, 1500u);
        message.AppendAttribute(1, [0x52, 0x54, 0x00, 0x12, 0x34, 0x56]);
        message.AppendAttribute(0x8000 | 18, [4, 0, 1, 0]); // IFLA_LINKINFO, which is not read
    }

    private static void WriteAddress(ref RtNetlinkRequest message)
    {
        message.Append(new IfAddrMsg { Family = 2, PrefixLength = 24, Index = 2 });
        message.AppendAttribute(1, [10, 0, 2, 2]); // The other end
        message.AppendAttribute(2, [10, 0, 2, 15]);
        message.AppendAttribute(6, [0x80, 0x51, 1, 0, 0x80, 0x51, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        message.AppendAttribute(8, 1u);
    }

    private static void WriteRoute(ref RtNetlinkRequest message)
    {
        message.Append(new RtMsg { Family = 2, Table = 254, Protocol = RtProtocol.Dhcp, Type = 1 });
        message.AppendAttribute(15, 254u);
        message.AppendAttribute(4, 2u);
        message.AppendAttribute(6, 102u);
        message.AppendAttribute(5, [10, 0, 2, 2]);
        message.AppendAttribute(7, [10, 0, 2, 15]);
        message.AppendAttribute(8, [8, 0, 2, 0, 0x78, 5, 0, 0]);
    }

    private static byte[] Message(ushort type, WriteMessage write, uint sequence = Sequence, NetlinkMessageFlags flags = NetlinkMessageFlags.Multi)
    {
        var message = new RtNetlinkRequest(new byte[512], type, flags, sequence);
        write(ref message);
        return message.Complete().ToArray();
    }

    private static byte[] Payload(WriteMessage write) => Message(0, write)[16..];

    private static byte[] Status(ushort type, int status) => Message(type, (ref RtNetlinkRequest message) => message.Append(status));
}
