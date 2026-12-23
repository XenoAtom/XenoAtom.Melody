// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;

namespace XenoAtom.Melody.NetworkService.Tests;

[TestClass]
public sealed class DhcpClientTests
{
    private readonly DhcpServer _server = new();
    private readonly List<(double Seconds, DhcpMessage Message, IPv4 Destination)> _sent = [];
    private DhcpClient _client;
    private TimeSpan _now;
    private uint _transactionId = 100;

    public DhcpClientTests() => _client = CreateClient();

    [TestMethod]
    public void A_card_with_a_cable_gets_an_address()
    {
        Assert.AreEqual(DhcpState.NoCable, _client.State);
        Assert.IsNull(_client.NextStep);

        _client.Connect(_now);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Run(seconds: 0);

        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.AreEqual(Ip("10.0.2.15"), _client.Lease!.Address);
        Assert.IsNull(_client.Problem);
        AssertSent((0, DhcpMessageType.Discover), (0, DhcpMessageType.Request));
        (_, DhcpMessage discover, IPv4 destination) = _sent[0];
        Assert.AreEqual(IPv4.Broadcast, destination);
        Assert.IsTrue(discover.IsBroadcast);
        Assert.IsTrue(discover.GetOption(DhcpOption.HostName).SequenceEqual("melody-vm"u8));
        Assert.IsTrue(discover.GetOption(DhcpOption.RequestedOptions).SequenceEqual(new byte[] { 1, 3, 6, 26, 42, 51, 54, 58, 59 }));

        (_, DhcpMessage request, destination) = _sent[1];
        Assert.AreEqual(IPv4.Broadcast, destination);
        Assert.AreEqual(discover.TransactionId, request.TransactionId);
        Assert.IsTrue(request.TryGetAddress(DhcpOption.RequestedAddress, out IPv4 asked) && asked == Ip("10.0.2.15"));
        Assert.IsTrue(request.TryGetAddress(DhcpOption.Server, out IPv4 server) && server == Ip("10.0.2.2"));
        Assert.AreEqual(default, request.ClientAddress);
    }

    [TestMethod]
    public void Without_an_answer_it_asks_again_and_again()
    {
        _server.IsSilent = true;
        _client.Connect(_now);
        Run(seconds: 6);
        Assert.IsNull(_client.Problem);
        Run(seconds: 115);
        CollectionAssert.AreEqual(new double[] { 0, 1, 3, 7, 15, 31, 61, 91, 121 }, _sent.Select(static sent => sent.Seconds).ToArray());
        Assert.IsTrue(_sent.All(sent => sent.Message.Type == DhcpMessageType.Discover && sent.Message.TransactionId == _sent[0].Message.TransactionId));
        Assert.AreEqual("No DHCP server answers.", _client.Problem);

        _server.IsSilent = false;
        Run(seconds: 30);
        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.IsNull(_client.Problem);
    }

    [TestMethod]
    public void The_lease_is_renewed_at_its_half_with_its_server()
    {
        Connect();
        Run(seconds: 43199);
        Assert.IsEmpty(_sent);
        Assert.AreEqual(43201u, _client.GetRemainingSeconds(_now));

        int confirmations = _client.Confirmations;
        Run(seconds: 1);
        AssertSent((43200, DhcpMessageType.Request));
        (_, DhcpMessage request, IPv4 destination) = _sent[0];
        Assert.AreEqual(Ip("10.0.2.2"), destination);
        Assert.AreEqual(Ip("10.0.2.15"), request.ClientAddress);
        Assert.IsFalse(request.IsBroadcast);
        Assert.IsTrue(request.GetOption(DhcpOption.RequestedAddress).IsEmpty); // RFC 2131: must not be there
        Assert.IsTrue(request.GetOption(DhcpOption.Server).IsEmpty);
        Assert.AreEqual(86400u, _client.GetRemainingSeconds(_now));
        Assert.AreEqual(confirmations + 1, _client.Confirmations);
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void The_times_of_the_server_are_used()
    {
        _server.Change = static answer => answer.With(DhcpOption.RenewalTime, 100u).With(DhcpOption.RebindingTime, 200u);
        Connect();
        _server.IsSilent = true;
        Run(seconds: 250);
        AssertSent((100, DhcpMessageType.Request), (150, DhcpMessageType.Request), (175, DhcpMessageType.Request), (187.5, DhcpMessageType.Request), (197.5, DhcpMessageType.Request), (200, DhcpMessageType.Request));
        Assert.IsTrue(_sent.SkipLast(1).All(static sent => sent.Destination == Ip("10.0.2.2")));
        Assert.AreEqual(IPv4.Broadcast, _sent[^1].Destination);
        Assert.AreEqual(Ip("10.0.2.15"), _sent[^1].Message.ClientAddress);
    }

    [TestMethod]
    public void A_lease_that_nobody_renews_ends()
    {
        _server.LeaseSeconds = 100;
        Connect();
        _server.IsSilent = true;
        Run(seconds: 99);
        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.IsTrue(_sent.All(static sent => sent.Message.Type == DhcpMessageType.Request));

        Run(seconds: 1);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Assert.IsNull(_client.Lease);
        Assert.AreEqual(DhcpMessageType.Discover, _sent[^1].Message.Type);
        Assert.IsTrue(_sent[^1].Message.TryGetAddress(DhcpOption.RequestedAddress, out IPv4 asked) && asked == Ip("10.0.2.15"));
    }

    [TestMethod]
    public void A_lease_that_never_ends_needs_nothing()
    {
        _server.LeaseSeconds = uint.MaxValue;
        Connect();
        Assert.IsNull(_client.NextStep);
        Assert.AreEqual(DhcpLease.Forever, _client.GetRemainingSeconds(_now));
    }

    [TestMethod]
    public void A_refused_renewal_gives_the_address_back_at_once()
    {
        _server.LeaseSeconds = 100;
        Connect();
        _server.Address = Ip("10.0.2.16");
        Run(seconds: 50);
        Assert.AreEqual(Ip("10.0.2.16"), _client.Lease!.Address);
        AssertSent((50, DhcpMessageType.Request), (50, DhcpMessageType.Discover), (50, DhcpMessageType.Request));
    }

    [TestMethod]
    public void Only_the_first_server_counts()
    {
        _client.Connect(_now);
        DhcpMessage discover = Step()!.Value.Message;
        Assert.IsTrue(_client.Receive(_server.Answer(discover)!, _now));

        var second = new DhcpServer { Id = Ip("10.0.2.99"), Address = Ip("10.0.2.77") };
        Assert.IsFalse(_client.Receive(second.Answer(discover)!, _now));
        DhcpMessage request = Step()!.Value.Message;
        Assert.IsNull(second.Answer(request));
        Assert.IsFalse(_client.Receive(second.Create(request, DhcpMessageType.Nak), _now));
        Assert.IsFalse(_client.Receive(second.Create(request, DhcpMessageType.Ack), _now));

        Assert.IsTrue(_client.Receive(_server.Answer(request)!, _now));
        Assert.AreEqual(Ip("10.0.2.15"), _client.Lease!.Address);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_server_that_offers_and_then_refuses_or_does_nothing_does_not_keep_the_others_away(bool isRefusing)
    {
        var liar = new DhcpServer { Id = Ip("10.0.2.99"), Address = Ip("10.0.2.77"), IsRefusing = isRefusing };
        _client.Connect(_now);
        for (int i = 0; i < 20 && _client.State != DhcpState.Online; i++)
        {
            while (Step() is { } sent)
            {
                // The liar is always the first.
                if ((sent.Message.Type == DhcpMessageType.Discover || isRefusing) && liar.Answer(sent.Message) is { } lie) _client.Receive(lie, _now);
                if (_server.Answer(sent.Message) is { } answer) _client.Receive(answer, _now);
            }

            if (_client.State != DhcpState.Online) _now = _client.NextStep!.Value;
        }

        Assert.AreEqual(Ip("10.0.2.15"), _client.Lease!.Address);
        Assert.IsLessThan(TimeSpan.FromSeconds(10), _now);
    }

    [TestMethod]
    public void A_server_that_has_failed_once_is_still_good_enough_when_it_is_the_only_one()
    {
        _client.Connect(_now);
        _server.IsRefusing = true;
        Run(seconds: 1);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        _server.IsRefusing = false;
        DhcpSend? sent;
        while ((sent = Step())?.Message.Type != DhcpMessageType.Discover) _now = _client.NextStep!.Value;

        // The others have a second. The offer waits as long, and a flood of them is only one.
        DhcpMessage offer = _server.Answer(sent!.Value.Message)!;
        Assert.IsTrue(_client.Receive(offer, _now));
        Assert.IsFalse(_client.Receive(offer, _now));
        Assert.AreEqual(_now + TimeSpan.FromSeconds(1), _client.NextStep);
        Assert.IsNull(Step());
        Run(seconds: 1);
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void A_server_that_refuses_its_own_offer_is_not_asked_at_full_speed()
    {
        _server.IsRefusing = true;
        _client.Connect(_now);
        Run(seconds: 60);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Assert.IsLessThan(20, _sent.Count);

        _server.IsRefusing = false;
        Run(seconds: 60);
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void A_lease_is_good_until_its_last_moment()
    {
        _server.IsSilent = true;
        _client.Adopt(new DhcpLease { Address = Ip("10.0.2.15"), PrefixLength = 24, Seconds = 1, RenewalSeconds = 0, RebindingSeconds = 0 }, _now);
        _client.Connect(_now);
        Run(seconds: 0.9);
        Assert.AreEqual(Ip("10.0.2.15"), _client.Lease!.Address);
        Assert.AreEqual(1u, _client.GetRemainingSeconds(_now));
        Run(seconds: 0.1);
        Assert.IsNull(_client.Lease);
        Assert.AreEqual(0u, _client.GetRemainingSeconds(_now));
    }

    [TestMethod]
    public void It_asks_first_for_the_address_that_it_had()
    {
        _client.Remember(Ip("10.0.2.15"));
        _client.Connect(_now);
        Run(seconds: 0);
        AssertSent((0, DhcpMessageType.Request));
        Assert.IsTrue(_sent[0].Message.TryGetAddress(DhcpOption.RequestedAddress, out IPv4 asked) && asked == Ip("10.0.2.15"));
        Assert.IsTrue(_sent[0].Message.GetOption(DhcpOption.Server).IsEmpty);
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void When_nobody_knows_the_address_that_it_had_it_asks_for_another_one()
    {
        _server.IsSilent = true;
        _client.Remember(Ip("192.168.1.7"));
        _client.Connect(_now);
        Run(seconds: 0.5);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Assert.IsNull(_client.Lease);
        _server.IsSilent = false;
        Run(seconds: 0.5);
        AssertSent((0, DhcpMessageType.Request), (1, DhcpMessageType.Discover), (1, DhcpMessageType.Request));
        Assert.AreEqual(Ip("10.0.2.15"), _client.Lease!.Address);
    }

    [TestMethod]
    public void An_address_from_before_a_restart_is_used_at_once_and_confirmed()
    {
        Adopt(seconds: 1000);
        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.IsFalse(_client.IsConfirmed);
        Run(seconds: 0);
        AssertSent((0, DhcpMessageType.Request));
        Assert.IsTrue(_client.IsConfirmed);
        Assert.AreEqual(86400u, _client.GetRemainingSeconds(_now));
    }

    [TestMethod]
    public void An_address_from_before_a_restart_stays_when_nobody_answers()
    {
        _server.IsSilent = true;
        Adopt(seconds: 1000);
        Run(seconds: 499);
        AssertSent((0, DhcpMessageType.Request), (1, DhcpMessageType.Request), (3, DhcpMessageType.Request));
        Assert.AreEqual(DhcpState.Online, _client.State);

        // Then as with any other lease
        _server.IsSilent = false;
        Run(seconds: 1);
        Assert.AreEqual(Ip("10.0.2.2"), _sent[^1].Destination);
        Assert.AreEqual(86400u, _client.GetRemainingSeconds(_now));
    }

    [TestMethod]
    public void An_address_from_before_a_restart_that_is_wrong_is_given_back()
    {
        _server.Address = Ip("10.0.2.16");
        Adopt(seconds: 1000);
        Run(seconds: 0);
        Assert.AreEqual(Ip("10.0.2.16"), _client.Lease!.Address);
    }

    [TestMethod]
    public void After_the_cable_comes_back_the_address_is_confirmed()
    {
        Connect();
        _client.Disconnect();
        Assert.AreEqual(DhcpState.NoCable, _client.State);
        Assert.IsNotNull(_client.Lease);
        Run(seconds: 60);
        Assert.IsEmpty(_sent);

        _client.Connect(_now);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Run(seconds: 0);
        AssertSent((60, DhcpMessageType.Request));
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void After_the_cable_comes_back_and_nobody_answers_the_address_is_used_but_it_asks_everybody()
    {
        Connect();
        _client.Disconnect();
        _server.IsSilent = true;
        _client.Connect(_now);
        Run(seconds: 6);
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Run(seconds: 1);
        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.AreEqual(DhcpMessageType.Discover, _sent[^1].Message.Type);

        // The cable leads to another network, whose server does not say that the old address is wrong.
        _server.IsSilent = false;
        _server.Address = Ip("192.168.1.7");
        Run(seconds: 1);
        Assert.AreEqual(Ip("192.168.1.7"), _client.Lease!.Address);
        Assert.AreEqual(DhcpState.Online, _client.State);
    }

    [TestMethod]
    public void A_lease_also_ends_without_a_cable()
    {
        _server.LeaseSeconds = 100;
        Connect();
        _client.Disconnect();
        Assert.AreEqual(TimeSpan.FromSeconds(100), _client.NextStep);
        Run(seconds: 100);
        Assert.IsNull(_client.Lease);
        Assert.IsNull(_client.NextStep);
        Assert.IsEmpty(_sent);
    }

    [TestMethod]
    public void An_answer_that_is_not_for_it_changes_nothing()
    {
        _client.Connect(_now);
        DhcpMessage discover = Step()!.Value.Message;
        DhcpMessage[] answers =
        [
            _server.Answer(new DhcpMessage { Type = DhcpMessageType.Discover, TransactionId = discover.TransactionId + 1, HardwareAddress = Card })!,
            _server.Answer(new DhcpMessage { Type = DhcpMessageType.Discover, TransactionId = discover.TransactionId, HardwareAddress = System.Net.NetworkInformation.PhysicalAddress.Parse("52-54-00-12-34-57") })!,
            _server.Create(discover, DhcpMessageType.Ack), // Nobody has asked for it yet.
            _server.Create(discover, DhcpMessageType.Nak),
            _server.Create(discover, DhcpMessageType.Discover),
            discover,
        ];
        foreach (DhcpMessage answer in answers) Assert.IsFalse(_client.Receive(answer, _now));
        Assert.AreEqual(DhcpState.Asking, _client.State);
        Assert.IsNull(_client.Problem);
    }

    [TestMethod]
    public void A_confirmation_of_another_address_is_refused()
    {
        _client.Connect(_now);
        Assert.IsTrue(_client.Receive(_server.Answer(Step()!.Value.Message)!, _now));
        DhcpMessage request = Step()!.Value.Message;
        _server.Address = Ip("10.0.2.16");
        _client.Receive(_server.Create(request, DhcpMessageType.Ack), _now);
        Assert.IsNull(_client.Lease);
        Assert.Contains("another address", _client.Problem!);
    }

    [TestMethod]
    public void Only_the_first_wrong_answer_is_reported()
    {
        _client.Connect(_now);
        DhcpMessage discover = Step()!.Value.Message;
        _server.Address = Ip("127.0.0.1");
        Assert.IsTrue(_client.Receive(_server.Answer(discover)!, _now));
        string problem = _client.Problem!;
        Assert.Contains("127.0.0.1", problem);

        _server.Address = Ip("127.0.0.2");
        Assert.IsFalse(_client.Receive(_server.Answer(discover)!, _now));
        Assert.AreEqual(problem, _client.Problem);

        // An honest server still gets its turn.
        _server.Address = Ip("10.0.2.15");
        Assert.IsTrue(_client.Receive(_server.Answer(discover)!, _now));
        Run(seconds: 0);
        Assert.AreEqual(DhcpState.Online, _client.State);
        Assert.IsNull(_client.Problem);
    }

    [TestMethod]
    public void It_never_waits_for_a_moment_that_is_over()
    {
        // Whatever a server and the cable do, there is an end to each step, and the next one is later.
        var random = new Random(20261223);
        for (int round = 0; round < 300; round++)
        {
            _now = TimeSpan.Zero;
            _client = CreateClient();
            _client.Connect(_now);
            for (int i = 0; i < 100; i++)
            {
                _server.IsSilent = random.Next(3) == 0;
                _server.IsRefusing = random.Next(4) == 0;
                _server.LeaseSeconds = random.Next(5) == 0 ? uint.MaxValue : (uint)random.Next(0, 200);
                _server.Address = Ip(random.Next(6) == 0 ? "127.0.0.1" : $"10.0.2.{random.Next(15, 18)}");
                int steps = 0;
                while (Step() is { } sent)
                {
                    Assert.IsLessThan(50, ++steps);
                    if (_server.Answer(sent.Message) is { } answer) _client.Receive(answer, _now);
                }

                Assert.IsTrue(_client.NextStep is null || _client.NextStep > _now, $"{_client.NextStep} after {_now}");
                if (_client.State == DhcpState.Online) Assert.IsNotNull(_client.Lease);
                _now = random.Next(4) == 0 || _client.NextStep is null ? _now + TimeSpan.FromSeconds(random.Next(100)) : _client.NextStep.Value;
                if (random.Next(20) == 0) _client.Disconnect();
                else if (random.Next(10) == 0 || _client.State == DhcpState.NoCable) _client.Connect(_now);
            }
        }
    }

    private DhcpClient CreateClient() => new(Card, "melody-vm", () => _transactionId++);

    /// <summary>Gives the card its first address, and forgets the messages.</summary>
    private void Connect()
    {
        _client.Connect(_now);
        Run(seconds: 0);
        Assert.AreEqual(DhcpState.Online, _client.State);
        _sent.Clear();
    }

    private void Adopt(uint seconds)
    {
        _client.Adopt(new DhcpLease { Address = Ip("10.0.2.15"), PrefixLength = 24, Gateway = Ip("10.0.2.2"), Server = Ip("10.0.2.2"), Seconds = seconds, RenewalSeconds = seconds / 2, RebindingSeconds = seconds * 7 / 8 }, _now);
    }

    /// <summary>Runs the client with its server for some time.</summary>
    private void Run(double seconds)
    {
        TimeSpan end = _now + TimeSpan.FromSeconds(seconds);
        while (true)
        {
            while (Step() is { } sent)
            {
                if (_server.Answer(sent.Message) is { } answer) _client.Receive(answer, _now);
            }

            if (_client.NextStep is not { } next || next > end) break;
            _now = next;
        }

        _now = end;
    }

    private DhcpSend? Step()
    {
        DhcpSend? sent = _client.Step(_now);
        if (sent is null) return null;

        // As it comes over the cable
        Assert.IsTrue(DhcpMessage.TryParse(sent.Value.Message.ToBytes(), out DhcpMessage? message));
        _sent.Add((_now.TotalSeconds, message, sent.Value.Destination));
        return sent;
    }

    private void AssertSent(params (double Seconds, DhcpMessageType Type)[] expected) =>
        CollectionAssert.AreEqual(expected, _sent.Select(static sent => (sent.Seconds, sent.Message.Type)).ToArray(), string.Join(", ", _sent.Select(static sent => (sent.Seconds, sent.Message.Type))));
}
