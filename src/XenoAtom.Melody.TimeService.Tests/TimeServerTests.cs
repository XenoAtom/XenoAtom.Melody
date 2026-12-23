// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService.Tests;

[TestClass]
public sealed class TimeServerTests
{
    [TestMethod]
    [DataRow("time.example.com", "time.example.com", 123, "time.example.com")]
    [DataRow(" Time.Example.COM:1123 ", "time.example.com", 1123, "time.example.com:1123")]
    [DataRow("10.0.0.1", "10.0.0.1", 123, "10.0.0.1")]
    [DataRow("10.0.0.1:65535", "10.0.0.1", 65535, "10.0.0.1:65535")]
    [DataRow("fd00::1", "fd00::1", 123, "fd00::1")]
    [DataRow("[fd00::1]", "fd00::1", 123, "fd00::1")]
    [DataRow("[fd00::1]:1123", "fd00::1", 1123, "[fd00::1]:1123")]
    [DataRow("[fe80::1%2]:1123", "fe80::1%2", 1123, "[fe80::1%2]:1123")]
    public void RightEntry(string text, string host, int port, string expected)
    {
        Assert.IsTrue(TimeServer.TryParse(text, out TimeServer? server));
        Assert.AreEqual(new TimeServer(host, port), server);
        Assert.AreEqual(expected, server.ToString());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(":123")]
    [DataRow("host:")]
    [DataRow("host:0")]
    [DataRow("host:65536")]
    [DataRow("host:-1")]
    [DataRow("host:+1")]
    [DataRow("host:12a")]
    [DataRow("host name")]
    [DataRow("http://host")]
    [DataRow("a..b")]
    [DataRow("-host")]
    [DataRow("höst")]
    [DataRow("[fd00::1")]
    [DataRow("[fd00::1]123")]
    [DataRow("[fd00::1]:")]
    [DataRow("[10.0.0.1]")]
    [DataRow("[host]:123")]
    [DataRow("1:2:3")]
    [DataRow("[]")]
    public void WrongEntry(string? text) => Assert.IsFalse(TimeServer.TryParse(text, out _));

    [TestMethod]
    public void NameThatIsTooLong() => Assert.IsFalse(TimeServer.TryParse(new string('a', 254), out _));
}
