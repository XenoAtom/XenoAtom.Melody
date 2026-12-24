// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.TimeService.Tests;

[TestClass]
public sealed class SntpMessageTests
{
    private static readonly DateTimeOffset s_now = new(2027, 3, 4, 5, 6, 7, 890, TimeSpan.Zero);

    [TestMethod]
    public void Question_HasOnlyARandomNumber()
    {
        byte[] question = SntpMessage.CreateQuestion(0x0123456789ABCDEF);
        Assert.HasCount(48, question);
        Assert.AreEqual(0x23, question[0]);
        Assert.IsTrue(question.AsSpan(1, 39).IndexOfAnyExcept((byte)0) < 0);
        Assert.AreEqual(0x0123456789ABCDEFul, Answer.GetRandom(question));
    }

    [TestMethod]
    [DataRow(48)]
    [DataRow(68)]
    [DataRow(1024)]
    public void Answer_IsRead(int length)
    {
        byte[] packet = new Answer { Leap = 1, Stratum = 3, Origin = 5, Received = 6, Transmitted = 7, Reference = "ABCD" }.ToPacket(length);
        Assert.IsTrue(SntpMessage.TryRead(packet, out SntpMessage message));
        Assert.AreEqual(new SntpMessage(1, 4, 3, 0x41424344, 5, 6, 7), message);
    }

    [TestMethod]
    public void EachShortPacket_IsRefused()
    {
        for (int length = 0; length < 48; length++) Assert.IsFalse(SntpMessage.TryRead(new Answer().ToPacket(length), out _));
    }

    [TestMethod]
    public void AnyContent_IsNoException()
    {
        var random = new Random(1);
        byte[] packet = new byte[48];
        for (int i = 0; i < 100_000; i++)
        {
            random.NextBytes(packet);
            Assert.IsTrue(SntpMessage.TryRead(packet, out SntpMessage message));
            message.GetServerTime();
            TimeSpan distance = SntpMessage.ToTime(message.TransmitTime, s_now) - s_now;
            Assert.IsLessThan(69 * 366, Math.Abs(distance.TotalDays));
        }
    }

    [TestMethod]
    [DataRow(0, "RATE", true)]
    [DataRow(0, "DENY", true)]
    [DataRow(0, "RSTR", true)]
    [DataRow(0, "INIT", false)]
    [DataRow(1, "RATE", false)]
    public void Refusal(int stratum, string code, bool expected)
    {
        Assert.IsTrue(SntpMessage.TryRead(new Answer { Stratum = stratum, Reference = code }.ToPacket(), out SntpMessage message));
        Assert.AreEqual(expected, message.IsRefusal);
    }

    [TestMethod]
    [DataRow("2026-12-01T00:00:00Z")]
    [DataRow("2036-02-07T06:28:15.5Z")]
    [DataRow("2036-02-07T06:28:16Z")]
    [DataRow("2036-02-07T06:28:17.25Z")]
    [DataRow("2094-01-01T00:00:00Z")]
    [DataRow("1970-01-01T00:00:00Z")]
    public void Time_IsRightBeforeAndAfter2036(string text)
    {
        DateTimeOffset time = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        TimeSpan error = SntpMessage.ToTime(Answer.ToNtp(time), near: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)) - time;
        Assert.IsLessThanOrEqualTo(10, Math.Abs(error.Ticks));
    }

    [TestMethod]
    [DataRow("2027-01-01T00:00:00Z", 250)]
    [DataRow("2027-01-01T00:00:00Z", -250)]
    [DataRow("2036-02-07T06:28:15.9Z", 250)] // The seconds start again at 0.
    public void ServerTime_IsTheDifference(string text, int milliseconds)
    {
        DateTimeOffset received = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        byte[] packet = new Answer { Received = Answer.ToNtp(received), Transmitted = Answer.ToNtp(received.AddMilliseconds(milliseconds)) }.ToPacket();
        Assert.IsTrue(SntpMessage.TryRead(packet, out SntpMessage message));
        Assert.AreEqual(milliseconds, message.GetServerTime().TotalMilliseconds, 0.01);
    }
}
