// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;

namespace XenoAtom.Melody.NetworkService.Tests;

[TestClass]
public sealed class DhcpMessageTests
{
    private static readonly DhcpMessage s_question = new() { Type = DhcpMessageType.Discover, TransactionId = 0x12345678, HardwareAddress = Card };

    [TestMethod]
    public void A_message_is_read_as_it_was_written()
    {
        DhcpMessage message = new DhcpMessage
        {
            Type = DhcpMessageType.Request,
            TransactionId = 0xFEDCBA98,
            Seconds = 7,
            IsBroadcast = true,
            ClientAddress = Ip("10.0.2.15"),
            HardwareAddress = Card,
        }.With(DhcpOption.HostName, "melody-vm"u8).With(DhcpOption.Server, Ip("10.0.2.2"));

        byte[] bytes = message.ToBytes();
        Assert.HasCount(300, bytes); // Some servers drop a shorter one.
        Assert.IsTrue(DhcpMessage.TryParse(bytes, out DhcpMessage? read));
        Assert.IsFalse(read.IsFromServer);
        Assert.AreEqual(DhcpMessageType.Request, read.Type);
        Assert.AreEqual(0xFEDCBA98, read.TransactionId);
        Assert.AreEqual(7, read.Seconds);
        Assert.IsTrue(read.IsBroadcast);
        Assert.AreEqual(Ip("10.0.2.15"), read.ClientAddress);
        Assert.AreEqual(default, read.YourAddress);
        Assert.AreEqual(Card, read.HardwareAddress);
        Assert.IsTrue(read.GetOption(DhcpOption.HostName).SequenceEqual("melody-vm"u8));
        Assert.IsTrue(read.TryGetAddress(DhcpOption.Server, out IPv4 server));
        Assert.AreEqual(Ip("10.0.2.2"), server);
        Assert.IsFalse(read.TryGetAddress(DhcpOption.Router, out _));
    }

    [TestMethod]
    public void An_answer_becomes_a_lease()
    {
        var server = new DhcpServer { TimeServers = [Ip("10.0.2.4"), Ip("127.0.0.1"), Ip("10.0.2.4")], Change = static answer => answer.With(DhcpOption.Mtu, [0x05, 0x78]) };
        Assert.IsTrue(DhcpMessage.TryParse(server.Answer(s_question)!.ToBytes(), out DhcpMessage? answer));
        Assert.IsTrue(DhcpLease.TryCreate(answer, out DhcpLease? lease, out _));
        Assert.AreEqual(new DhcpLease
        {
            Address = Ip("10.0.2.15"),
            PrefixLength = 24,
            Gateway = Ip("10.0.2.2"),
            DnsServers = [Ip("10.0.2.3")],
            TimeServers = [Ip("10.0.2.4")],
            Mtu = 1400,
            Server = Ip("10.0.2.2"),
            Seconds = 86400,
            RenewalSeconds = 43200,
            RebindingSeconds = 75600,
        }, lease);
    }

    [TestMethod]
    public void A_message_that_is_cut_is_refused()
    {
        byte[] bytes = Trim(new DhcpServer().Answer(s_question)!.ToBytes());
        Assert.IsTrue(DhcpMessage.TryParse(bytes, out _));
        for (int length = 0; length < bytes.Length; length++) Assert.IsFalse(DhcpMessage.TryParse(bytes.AsSpan(0, length), out _), $"{length} bytes");
    }

    [TestMethod]
    [DataRow(0, 3)]    // Neither a question nor an answer
    [DataRow(1, 6)]    // Not an Ethernet card
    [DataRow(2, 16)]   // A hardware address that is longer than its field
    [DataRow(236, 0)]  // Not DHCP
    [DataRow(241, 200)] // An option that is longer than the message
    [DataRow(242, 0)]  // No type
    [DataRow(242, 99)]
    public void A_message_with_a_wrong_field_is_refused(int offset, int value)
    {
        byte[] bytes = Trim(new DhcpServer().Answer(s_question)!.ToBytes());
        bytes[offset] = (byte)value;
        Assert.IsFalse(DhcpMessage.TryParse(bytes, out _));
    }

    [TestMethod]
    public void A_message_that_is_too_long_is_refused()
    {
        byte[] bytes = new DhcpServer().Answer(s_question)!.ToBytes();
        Array.Resize(ref bytes, DhcpMessage.MaxLength);
        Assert.IsTrue(DhcpMessage.TryParse(bytes, out _));
        Array.Resize(ref bytes, DhcpMessage.MaxLength + 1);
        Assert.IsFalse(DhcpMessage.TryParse(bytes, out _));
    }

    [TestMethod]
    public void Options_can_be_in_the_fields_of_the_file_and_of_the_server()
    {
        byte[] bytes = new DhcpMessage { IsFromServer = true, Type = DhcpMessageType.Offer, HardwareAddress = Card }.With(DhcpOption.Overload, [3]).ToBytes();
        new byte[] { 3, 4, 10, 0, 2, 2, 255 }.CopyTo(bytes, 108);
        new byte[] { 0, 0, 54, 4, 10, 0, 2, 9, 255 }.CopyTo(bytes, 44);
        Assert.IsTrue(DhcpMessage.TryParse(bytes, out DhcpMessage? message));
        Assert.IsTrue(message.TryGetAddress(DhcpOption.Router, out IPv4 router) && router == Ip("10.0.2.2"));
        Assert.IsTrue(message.TryGetAddress(DhcpOption.Server, out IPv4 server) && server == Ip("10.0.2.9"));

        bytes[45] = 54;
        bytes[46] = 200; // Longer than the field
        Assert.IsFalse(DhcpMessage.TryParse(bytes, out _));
    }

    [TestMethod]
    [DataRow("address", "127.0.0.1")]
    [DataRow("address", "0.0.0.0")]
    [DataRow("address", "224.0.0.1")]
    [DataRow("address", "255.255.255.255")]
    [DataRow("address", "10.0.2.0")]    // The network itself
    [DataRow("address", "10.0.2.255")]  // Everybody in it
    [DataRow("mask", "255.0.255.0")]
    [DataRow("mask", "0.0.0.0")]        // The whole world would be on this cable.
    [DataRow("mask", "128.0.0.0")]
    [DataRow("server", "0.0.0.0")]
    [DataRow("seconds", "0")]
    [DataRow("seconds", "19")]
    public void An_answer_that_cannot_be_used_is_refused_with_the_reason(string field, string value)
    {
        var server = new DhcpServer();
        if (field == "address") server.Address = Ip(value);
        if (field == "mask") server.Mask = Ip(value);
        if (field == "server") server.Id = Ip(value);
        if (field == "seconds") server.LeaseSeconds = uint.Parse(value);
        Assert.IsFalse(DhcpLease.TryCreate(server.Answer(s_question)!, out _, out string? problem));
        Assert.Contains("DHCP server", problem);
    }

    [TestMethod]
    public void A_wrong_value_that_is_not_needed_is_left_out()
    {
        var server = new DhcpServer
        {
            Router = Ip("127.0.0.1"),
            DnsServers = [Ip("0.0.0.0"), Ip("255.255.255.255"), Ip("1.1.1.1"), Ip("8.8.8.8"), Ip("9.9.9.9"), Ip("9.9.9.10")],
            Change = static answer => answer.With(DhcpOption.RenewalTime, 90000u).With(DhcpOption.RebindingTime, 5u).With(DhcpOption.Mtu, [1]).With(DhcpOption.TimeServers, [1, 2, 3]),
        };
        Assert.IsTrue(DhcpLease.TryCreate(server.Answer(s_question)!, out DhcpLease? lease, out _));
        Assert.IsNull(lease.Gateway);
        CollectionAssert.AreEqual(new[] { Ip("1.1.1.1"), Ip("8.8.8.8"), Ip("9.9.9.9") }, lease.DnsServers);
        Assert.IsEmpty(lease.TimeServers);
        Assert.AreEqual(0, lease.Mtu);
        Assert.AreEqual(43200u, lease.RenewalSeconds);
        Assert.AreEqual(75600u, lease.RebindingSeconds);
    }

    [TestMethod]
    [DataRow("10.0.2.15", "10.0.2.15", false)]  // The card itself
    [DataRow("10.0.2.15", "10.0.2.255", false)]
    [DataRow("10.0.2.15", "10.0.2.1", true)]
    [DataRow("10.0.2.15", "192.168.7.1", true)] // Some providers have the router in another network.
    public void A_router_is_another_computer(string address, string gateway, bool expected) => Assert.AreEqual(expected, DhcpLease.IsGateway(Ip(gateway), Ip(address), 24));

    [TestMethod]
    public void A_changed_message_never_throws()
    {
        var random = new Random(20261223);
        byte[] original = new DhcpServer { TimeServers = [Ip("10.0.2.4")] }.Answer(s_question)!.ToBytes();
        for (int i = 0; i < 100_000; i++)
        {
            byte[] bytes = original.AsSpan(0, random.Next(10) == 0 ? random.Next(original.Length) : original.Length).ToArray();
            for (int n = random.Next(1, 6); n > 0 && bytes.Length > 0; n--) bytes[random.Next(4) == 0 ? random.Next(bytes.Length) : random.Next(bytes.Length * 4 / 5, bytes.Length)] = (byte)random.Next(256);
            if (DhcpMessage.TryParse(bytes, out DhcpMessage? message)) DhcpLease.TryCreate(message, out _, out _);
        }
    }

    [TestMethod]
    [DataRow("10.0.2.15", true)]
    [DataRow("0.0.0.0", true)]
    [DataRow("10.2.15", false)]
    [DataRow("0x0a.0.2.15", false)]
    [DataRow("010.0.2.15", false)]
    [DataRow(" 10.0.2.15", false)]
    [DataRow("fe80::1", false)]
    [DataRow("::ffff:10.0.2.15", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void Only_the_usual_notation_is_an_address(string? text, bool expected)
    {
        Assert.AreEqual(expected, IPv4.TryParse(text, out IPv4 address));
        if (expected) Assert.AreEqual(text, address.ToString());
    }

    // Without the zeros that fill a short message, so that each byte counts.
    private static byte[] Trim(byte[] message) => message[..(Array.LastIndexOf(message, (byte)255) + 1)];
}
