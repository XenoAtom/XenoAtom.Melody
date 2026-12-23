// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;

namespace XenoAtom.Melody.NetworkService.Tests;

[TestClass]
public sealed class NetworkSettingsTests
{
    [TestMethod]
    public void Without_settings_DHCP_is_used()
    {
        NetworkSettings settings = Read();
        Assert.IsNull(settings.Address);
        Assert.IsEmpty(settings.DnsServers);
        Assert.IsNull(settings.Problem);
    }

    [TestMethod]
    public void All_settings_are_read()
    {
        NetworkSettings settings = Read(address: " 192.168.1.50/24 ", gateway: "192.168.1.1", dns: "192.168.1.1, 2606:4700:4700::1111");
        Assert.AreEqual(Ip("192.168.1.50"), settings.Address);
        Assert.AreEqual(24, settings.PrefixLength);
        Assert.AreEqual(Ip("192.168.1.1"), settings.Gateway);
        CollectionAssert.AreEqual(new[] { "192.168.1.1", "2606:4700:4700::1111" }, settings.DnsServers);
        Assert.IsNull(settings.Problem);
    }

    [TestMethod]
    [DataRow("192.168.1.50")]
    [DataRow("192.168.1.50/0")]
    [DataRow("192.168.1.50/33")]
    [DataRow("192.168.1.50/+24")]
    [DataRow("192.168.1.0/24")]
    [DataRow("192.168.1.255/24")]
    [DataRow("127.0.0.1/8")]
    [DataRow("1/24")]
    [DataRow("fd00::1/64")]
    [DataRow("dhcp")]
    public void A_wrong_address_is_reported(string address)
    {
        NetworkSettings settings = Read(address: address, gateway: "192.168.1.1");
        Assert.IsNull(settings.Address);
        Assert.IsNull(settings.Gateway);
        Assert.Contains($"'{address}'", settings.Problem!);
    }

    [TestMethod]
    [DataRow("192.168.1.50")]
    [DataRow("192.168.1.255")]
    [DataRow("router")]
    public void A_wrong_router_is_reported_and_the_address_is_used(string gateway)
    {
        NetworkSettings settings = Read(address: "192.168.1.50/24", gateway: gateway);
        Assert.IsNotNull(settings.Address);
        Assert.IsNull(settings.Gateway);
        Assert.Contains($"'{gateway}'", settings.Problem!);
    }

    [TestMethod]
    public void A_router_without_an_address_is_reported() => Assert.Contains("no effect", Read(gateway: "192.168.1.1").Problem!);

    [TestMethod]
    public void Only_addresses_go_into_the_file_for_names()
    {
        NetworkSettings settings = Read(dns: "1.1.1.1,options debug\nnameserver 6.6.6.6,fe80::1%eth0,8.8.8.8,9.9.9.9,9.9.9.10");
        CollectionAssert.AreEqual(new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" }, settings.DnsServers);
        Assert.Contains("fe80::1%eth0", settings.Problem!);
        Assert.Contains("more than 3", settings.Problem!);
    }

    private static NetworkSettings Read(string? address = null, string? gateway = null, string? dns = null) => NetworkSettings.Read(name => name switch
    {
        "address" => address,
        "gateway" => gateway,
        "dns" => dns,
        _ => throw new ArgumentException(name),
    });
}

[TestClass]
public sealed class LeaseFileTests : IDisposable
{
    private static readonly DhcpLease s_lease = new()
    {
        Address = Ip("10.0.2.15"), PrefixLength = 24, Gateway = Ip("10.0.2.2"), DnsServers = [Ip("10.0.2.3")], TimeServers = [Ip("10.0.2.4")], Mtu = 1400, Server = Ip("10.0.2.2"),
    };

    private readonly string _folder = Directory.CreateTempSubdirectory("melody-leases-").FullName;

    private string FilePath => Path.Combine(_folder, "leases.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void A_lease_is_read_as_it_was_saved_without_its_time()
    {
        var file = new LeaseFile(FilePath);
        Assert.IsNull(file.Load());
        Assert.IsNull(file.Find(Card));
        Assert.IsNull(file.Save(Card, s_lease with { Seconds = 100, RenewalSeconds = 50, RebindingSeconds = 87 }));

        var next = new LeaseFile(FilePath);
        Assert.IsNull(next.Load());
        Assert.AreEqual(s_lease, next.Find(Card));
        CollectionAssert.AreEqual(new[] { FilePath }, Directory.GetFiles(_folder));
    }

    [TestMethod]
    public void A_renewal_writes_nothing()
    {
        var file = new LeaseFile(FilePath);
        file.Save(Card, s_lease);
        File.Delete(FilePath);
        file.Save(Card, s_lease with { Seconds = 5000 });
        Assert.IsFalse(File.Exists(FilePath));
        file.Save(Card, s_lease with { Address = Ip("10.0.2.16") });
        Assert.IsTrue(File.Exists(FilePath));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void A_failed_save_is_retried_with_the_same_lease(bool hasPreviousLease)
    {
        var file = new LeaseFile(FilePath);
        if (hasPreviousLease) Assert.IsNull(file.Save(Card, s_lease with { Address = Ip("10.0.2.16") }));

        // A temporary write failure must not make an unchanged lease count as saved.
        Directory.CreateDirectory(FilePath + ".new");
        Assert.IsNotNull(file.Save(Card, s_lease));
        Directory.Delete(FilePath + ".new");

        Assert.IsNull(file.Save(Card, s_lease));
        var next = new LeaseFile(FilePath);
        Assert.IsNull(next.Load());
        Assert.AreEqual(s_lease, next.Find(Card));
    }

    [TestMethod]
    public void Old_cards_are_forgotten()
    {
        var file = new LeaseFile(FilePath);
        for (byte i = 0; i < 20; i++) file.Save(new([2, 0, 0, 0, 0, i]), s_lease);
        var next = new LeaseFile(FilePath);
        next.Load();
        Assert.IsNull(next.Find(new([2, 0, 0, 0, 0, 3])));
        Assert.IsNotNull(next.Find(new([2, 0, 0, 0, 0, 4])));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{")]
    [DataRow("{ \"format\": 2, \"leases\": [] }")]
    [DataRow("{ \"format\": 1 }")]
    public void A_damaged_file_is_reported(string content)
    {
        File.WriteAllText(FilePath, content);
        var file = new LeaseFile(FilePath);
        Assert.IsNotNull(file.Load());
        Assert.IsNull(file.Find(Card));
        Assert.IsNull(file.Save(Card, s_lease));
        Assert.AreEqual(s_lease, file.Find(Card));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{ \"card\": \"52:54:00:12:34:56\" }")]
    [DataRow("{ \"card\": \"52:54:00:12:34:56\", \"address\": \"127.0.0.1\", \"prefixLength\": 24 }")]
    [DataRow("{ \"card\": \"52:54:00:12:34:56\", \"address\": \"10.0.2.15\", \"prefixLength\": 99 }")]
    public void A_wrong_lease_is_left_out(string lease)
    {
        File.WriteAllText(FilePath, $"{{ \"format\": 1, \"leases\": [ {lease} ] }}");
        var file = new LeaseFile(FilePath);
        Assert.IsNull(file.Load());
        Assert.IsNull(file.Find(Card));
    }
}

[TestClass]
public sealed class NetworkContractTests
{
    [TestMethod]
    public void States_with_the_same_content_are_equal()
    {
        Assert.AreEqual(Create(), Create());
        Assert.AreEqual(Create().GetHashCode(), Create().GetHashCode());
        Assert.AreNotEqual(Create(), Create() with { IsOnline = false });
        Assert.AreNotEqual(Create(), Create() with { DnsServers = [] });
        Assert.AreNotEqual(Create(), Create() with { TimeServers = ["10.0.2.5"] });
        Assert.AreNotEqual(Create(), Create() with { Cards = [] });
        Assert.AreNotEqual(Create(), Create() with { Cards = [Create().Cards[0] with { Addresses = ["10.0.2.16/24"] }] });

        static NetworkState Create() => new(true, [new("eth0", "52:54:00:12:34:56", true, ["10.0.2.15/24"], "10.0.2.2", "dhcp", null)], ["10.0.2.3"], ["10.0.2.4"]);
    }
}
