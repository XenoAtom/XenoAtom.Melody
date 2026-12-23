// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;

namespace XenoAtom.Melody.TimeService.Tests;

[TestClass]
public sealed class ClockFilterTests
{
    private static readonly DateTimeOffset s_imageTime = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset s_right = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The clock of the machine is wrong, and the filter must not look at it.
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly ClockFilter _filter;
    private readonly long _start;

    public ClockFilterTests()
    {
        _filter = new ClockFilter(_time, s_imageTime);
        _start = _time.GetTimestamp();
    }

    /// <summary>Gets the time of a server that is right.</summary>
    private DateTimeOffset Now => s_right + _time.GetElapsedTime(_start);

    [TestMethod]
    public void AnswerWithTheShortestWay_Counts()
    {
        foreach (int way in new[] { 40, 10, 30, 20 })
        {
            // The clock of this server is wrong by the way, so that the result tells which answer it was.
            Ask(way, answer => answer, wrong: way);
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.IsTrue(_filter.IsOver);
        Assert.AreEqual(TimeSpan.FromMilliseconds(10), _filter.Best!.Value.RoundTrip);
        Assert.IsNull(_filter.Problem);
        AssertTime(TimeSpan.FromMilliseconds(10));
    }

    [TestMethod]
    public void TimeInTheServer_IsNotPartOfTheWay()
    {
        ulong random = Answer.GetRandom(_filter.CreateQuestion());
        _time.Advance(TimeSpan.FromMilliseconds(500));
        _filter.Read(new Answer { Origin = random, Received = Answer.ToNtp(s_right.AddMilliseconds(-480)), Transmitted = Answer.ToNtp(s_right.AddMilliseconds(-10)) }.ToPacket());
        Assert.AreEqual(30, _filter.Best!.Value.RoundTrip.TotalMilliseconds, 0.01);
        Assert.AreEqual(5, (_filter.Best!.Value.Time - s_right).TotalMilliseconds, 0.01);
    }

    [TestMethod]
    [DataRow(60_000)] // Longer than the whole way.
    [DataRow(-60_000)]
    public void ImpossibleTimeInTheServer_IsIgnored(int milliseconds)
    {
        ulong random = Answer.GetRandom(_filter.CreateQuestion());
        _time.Advance(TimeSpan.FromMilliseconds(20));
        _filter.Read(new Answer { Origin = random, Received = Answer.ToNtp(s_right.AddMilliseconds(-milliseconds)), Transmitted = Answer.ToNtp(s_right) }.ToPacket());
        Assert.AreEqual(TimeSpan.FromMilliseconds(20), _filter.Best!.Value.RoundTrip);
    }

    [TestMethod]
    public void WayOfMoreThanASecond_IsRefused()
    {
        Ask(1001, answer => answer);
        Assert.IsNull(_filter.Best);
        Assert.AreEqual("its answers take longer than a second", _filter.Problem);
        Ask(1000, answer => answer);
        Assert.IsNotNull(_filter.Best);
    }

    [TestMethod]
    [DataRow("stratum 0")]
    [DataRow("stratum 16")]
    [DataRow("leap 3")]
    [DataRow("no time")]
    public void ServerThatDoesNotKnowTheTime_IsRefused(string what)
    {
        Ask(10, answer => what switch
        {
            "stratum 0" => answer with { Stratum = 0, Reference = "INIT" },
            "stratum 16" => answer with { Stratum = 16 },
            "leap 3" => answer with { Leap = 3 },
            _ => answer with { Transmitted = 0 },
        });
        Assert.IsNull(_filter.Best);
        Assert.IsFalse(_filter.IsRefusal);
        Assert.AreEqual("it does not know the time itself", _filter.Problem);
    }

    [TestMethod]
    public void TimeBeforeTheBuildOfTheImage_IsRefused()
    {
        Ask(0, answer => answer with { Transmitted = Answer.ToNtp(s_imageTime.AddSeconds(-1)) });
        Assert.IsNull(_filter.Best);
        Assert.AreEqual("its time is before the build of this Melody", _filter.Problem);
        Ask(0, answer => answer with { Transmitted = Answer.ToNtp(s_imageTime.AddSeconds(1)) });
        Assert.IsNotNull(_filter.Best);
    }

    [TestMethod]
    public void PacketsOfAStranger_AreDropped()
    {
        byte[] question = _filter.CreateQuestion();
        var right = new Answer { Origin = Answer.GetRandom(question), Received = Answer.ToNtp(s_right), Transmitted = Answer.ToNtp(s_right) };
        _filter.Read([]);
        _filter.Read(question);
        _filter.Read(right.ToPacket(47));
        _filter.Read((right with { Origin = right.Origin + 1 }).ToPacket());
        _filter.Read((right with { Origin = 0 }).ToPacket());
        _filter.Read((right with { Mode = 5 }).ToPacket());

        // Without the number, nobody can keep the service away from its server.
        _filter.Read(new Answer { Stratum = 0, Reference = "DENY" }.ToPacket());
        Assert.IsNull(_filter.Best);
        Assert.IsNull(_filter.Problem);
        Assert.IsFalse(_filter.IsRefusal);

        // The right answer still counts.
        _filter.Read(right.ToPacket());
        Assert.IsNotNull(_filter.Best);
    }

    [TestMethod]
    public void SecondAnswerToAQuestion_IsDropped()
    {
        ulong random = Answer.GetRandom(_filter.CreateQuestion());
        _time.Advance(TimeSpan.FromMilliseconds(10));
        _filter.Read(new Answer { Origin = random, Transmitted = Answer.ToNtp(s_right) }.ToPacket());
        ClockAnswer? first = _filter.Best;
        _filter.Read(new Answer { Origin = random, Transmitted = Answer.ToNtp(s_right.AddYears(1)) }.ToPacket());
        Assert.AreEqual(first, _filter.Best);
    }

    [TestMethod]
    [DataRow("RATE")]
    [DataRow("DENY")]
    [DataRow("RSTR")]
    public void Refusal_EndsTheRound(string code)
    {
        Ask(10, answer => answer with { Stratum = 0, Reference = code });
        Assert.IsTrue(_filter.IsRefusal);
        Assert.IsTrue(_filter.IsOver);
    }

    [TestMethod]
    public void Flood_EndsTheRound()
    {
        _filter.CreateQuestion();
        for (int i = 0; i < ClockFilter.MaxPacketCount; i++)
        {
            Assert.IsFalse(_filter.IsOver);
            _filter.Read(new byte[48]);
        }
        Assert.IsTrue(_filter.IsOver);
    }

    [TestMethod]
    public void Questions_AreAllDifferent()
    {
        var numbers = new HashSet<ulong>();
        for (int i = 0; i < 100; i++) Assert.IsTrue(numbers.Add(Answer.GetRandom(_filter.CreateQuestion())));
    }

    private void Ask(int roundTrip, Func<Answer, Answer> change, int wrong = 0)
    {
        ulong random = Answer.GetRandom(_filter.CreateQuestion());
        _time.Advance(TimeSpan.FromMilliseconds(roundTrip / 2.0));
        ulong now = Answer.ToNtp(Now.AddMilliseconds(wrong));
        _time.Advance(TimeSpan.FromMilliseconds(roundTrip / 2.0));
        _filter.Read(change(new Answer { Origin = random, Received = now, Transmitted = now }).ToPacket());
    }

    private void AssertTime(TimeSpan wrong)
    {
        _time.Advance(TimeSpan.FromSeconds(5));
        TimeSpan error = _filter.Best!.Value.GetNow(_time) - (Now + wrong);
        Assert.AreEqual(0, error.TotalMilliseconds, 0.01);
    }
}
