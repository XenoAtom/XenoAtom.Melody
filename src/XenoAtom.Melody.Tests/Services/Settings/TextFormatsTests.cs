// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class TextFormatsTests
{
    [TestMethod]
    [DataRow(TextFormat.IPAddress, "192.168.1.1", "192.168.1.1")]
    [DataRow(TextFormat.IPAddress, " FD00:0:0::1 ", "fd00::1")]
    [DataRow(TextFormat.IPAddress, "::ffff:10.0.0.1", "::ffff:10.0.0.1")]
    [DataRow(TextFormat.IPv4Address, "10.0.2.2", "10.0.2.2")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/24", "192.168.1.50/24")]
    [DataRow(TextFormat.IPv4Prefix, "10.0.0.0/31", "10.0.0.0/31")]
    [DataRow(TextFormat.IPv4Prefix, "10.0.0.1/8", "10.0.0.1/8")]
    [DataRow(TextFormat.HostAndPort, "Time.Example.com", "time.example.com")]
    [DataRow(TextFormat.HostAndPort, "time.example.com:123", "time.example.com:123")]
    [DataRow(TextFormat.HostAndPort, "10.0.2.2:01123", "10.0.2.2:1123")]
    [DataRow(TextFormat.HostAndPort, "FD00::1", "fd00::1")]
    [DataRow(TextFormat.HostAndPort, "[fd00::1]", "fd00::1")]
    [DataRow(TextFormat.HostAndPort, "[FD00::1]:123", "[fd00::1]:123")]
    [DataRow(TextFormat.HostAndPort, "FE80:0::1%Eth0", "fe80::1%Eth0")]
    [DataRow(TextFormat.HostAndPort, "[fe80::1%2]:1123", "[fe80::1%2]:1123")]
    [DataRow(TextFormat.HardwareAddress, "52:54:00:AB:cd:EF", "52:54:00:ab:cd:ef")]
    [DataRow(TextFormat.HardwareAddress, "52-54-00-AB-cd-EF", "52:54:00:ab:cd:ef")]
    [DataRow(TextFormat.MachineName, "Lab-2", "lab-2")]
    [DataRow(TextFormat.TimeZone, "America/Argentina/Buenos_Aires", "America/Argentina/Buenos_Aires")]
    [DataRow(TextFormat.TimeZone, "Etc/GMT+1", "Etc/GMT+1")]
    [DataRow(TextFormat.TimeZone, "UTC", "UTC")]
    public void OneSpelling(TextFormat format, string text, string expected)
    {
        Assert.IsTrue(TextFormats.TryNormalize(format, text, out string normalized));
        Assert.AreEqual(expected, normalized);
        Assert.IsTrue(TextFormats.TryNormalize(format, normalized, out string again));
        Assert.AreEqual(normalized, again);
    }

    [TestMethod]
    [DataRow(TextFormat.IPAddress, "10.1")]
    [DataRow(TextFormat.IPAddress, "0x0a.0.0.1")]
    [DataRow(TextFormat.IPAddress, "010.0.0.1")]
    [DataRow(TextFormat.IPAddress, "fe80::1%2")]
    [DataRow(TextFormat.IPAddress, "[fd00::1]")]
    [DataRow(TextFormat.IPAddress, "[fd00::1]:80")]
    [DataRow(TextFormat.IPAddress, "fd00::1/64")]
    [DataRow(TextFormat.IPAddress, "example.com")]
    [DataRow(TextFormat.IPv4Address, "fd00::1")]
    [DataRow(TextFormat.IPv4Address, "10.0.0.256")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/0")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/33")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/+24")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.50/24/1")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.0/24")]
    [DataRow(TextFormat.IPv4Prefix, "192.168.1.255/24")]
    [DataRow(TextFormat.IPv4Prefix, "127.0.0.1/8")]
    [DataRow(TextFormat.IPv4Prefix, "224.0.0.1/24")]
    [DataRow(TextFormat.HostAndPort, "")]
    [DataRow(TextFormat.HostAndPort, "a b")]
    [DataRow(TextFormat.HostAndPort, "-a")]
    [DataRow(TextFormat.HostAndPort, "a..b")]
    [DataRow(TextFormat.HostAndPort, "a:0")]
    [DataRow(TextFormat.HostAndPort, "a:65536")]
    [DataRow(TextFormat.HostAndPort, "a:-1")]
    [DataRow(TextFormat.HostAndPort, "a:")]
    [DataRow(TextFormat.HostAndPort, ":123")]
    [DataRow(TextFormat.HostAndPort, "[fd00::1")]
    [DataRow(TextFormat.HostAndPort, "[fd00::1]123")]
    [DataRow(TextFormat.HostAndPort, "[10.0.0.1]:123")]
    [DataRow(TextFormat.HostAndPort, "fe80::1%")]
    [DataRow(TextFormat.HostAndPort, "fe80::1%a/b")]
    [DataRow(TextFormat.HostAndPort, "fe80::1%2%3")]
    [DataRow(TextFormat.HostAndPort, "fe80::1%abcdefghijklmnop")]
    [DataRow(TextFormat.HostAndPort, "10.0.0.1%2")]
    [DataRow(TextFormat.HardwareAddress, "52:54:00:12:34")]
    [DataRow(TextFormat.HardwareAddress, "52:54:00:12:34:5g")]
    [DataRow(TextFormat.HardwareAddress, "52:54:00:12:34:056")]
    [DataRow(TextFormat.HardwareAddress, "525400123456")]
    [DataRow(TextFormat.MachineName, "a_b")]
    [DataRow(TextFormat.MachineName, "-a")]
    [DataRow(TextFormat.MachineName, "a-")]
    [DataRow(TextFormat.MachineName, "localhost")]
    [DataRow(TextFormat.TimeZone, "../etc/passwd")]
    [DataRow(TextFormat.TimeZone, "/UTC")]
    [DataRow(TextFormat.TimeZone, "Europe/")]
    [DataRow(TextFormat.TimeZone, "Europe Paris")]
    public void WrongTexts(TextFormat format, string text)
    {
        Assert.IsFalse(TextFormats.TryNormalize(format, text, out string normalized));
        Assert.AreEqual("", normalized);
    }

    [TestMethod]
    public void NullIsNoText()
    {
        foreach (TextFormat format in Enum.GetValues<TextFormat>())
        {
            Assert.IsFalse(TextFormats.TryNormalize(format, null, out _));
            Assert.IsNotEmpty(TextFormats.Describe(format));
        }
    }

    [TestMethod]
    public void PartsOfAText()
    {
        Assert.IsTrue(TextFormats.TryParseHostAndPort("[FD00::1]:123", out string host, out int? port));
        Assert.AreEqual(("fd00::1", 123), (host, port));
        Assert.IsTrue(TextFormats.TryParseHostAndPort("Example.com", out host, out port));
        Assert.AreEqual(("example.com", null), (host, port));
        Assert.IsTrue(TextFormats.TryParseIPv4Prefix("10.0.2.50/24", out IPAddress? address, out int length));
        Assert.AreEqual((IPAddress.Parse("10.0.2.50"), 24), (address, length));
        Assert.IsFalse(TextFormats.TryParseIPv4Prefix("10.0.2.0/24", out address, out length));
        Assert.AreEqual((null, 0), (address, length));
    }

    [TestMethod]
    [DataRow("nameServers", "nameServers")]
    [DataRow("cards/52:54:00:12:34:56/address", "cards|52:54:00:12:34:56|address")]
    [DataRow("a/b~1c~0d~01", "a|b/c~d~1")]
    public void Paths(string path, string names)
    {
        CollectionAssert.AreEqual(names.Split('|'), SettingPath.Parse(path));
        Assert.AreEqual(path, SettingPath.Join(names.Split('|')));
        Assert.AreEqual(path, names.Split('|').Aggregate("", SettingPath.Append));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/a")]
    [DataRow("a/")]
    [DataRow("a//b")]
    [DataRow("a~")]
    [DataRow("a~2")]
    [DataRow("a=b")]
    [DataRow("a\nb")]
    public void WrongPaths(string path) => Assert.IsNull(SettingPath.Parse(path));

    [TestMethod]
    public void LengthOfAName()
    {
        Assert.IsTrue(SettingPath.IsName(new string('a', 64)));
        Assert.IsFalse(SettingPath.IsName(new string('a', 65)));
        Assert.IsTrue(SettingPath.IsName("ü 😀"));
    }

    [TestMethod]
    public void HalfOfACharacterIsNoName()
    {
        foreach (string name in new[] { "a\uD83D", "a\uDE00b", "\uD83Da" }) Assert.IsFalse(SettingPath.IsName(name));
    }
}
