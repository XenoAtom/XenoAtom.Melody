// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;

namespace XenoAtom.Melody.TimeService.Tests;

[TestClass]
public sealed class TimeScheduleTests
{
    private static readonly TimeServer s_a = new("a", 123);
    private static readonly TimeServer s_b = new("b", 123);
    private static readonly TimeServer s_c = new("c", 123);

    private readonly FakeTimeProvider _time = new();
    private readonly TimeSchedule _schedule;

    public TimeScheduleTests() => _schedule = new TimeSchedule(_time);

    [TestMethod]
    public void WithoutANetwork_NobodyIsAsked()
    {
        AssertWaits(Timeout.InfiniteTimeSpan);
        Assert.IsTrue(_schedule.SetNetwork(false, [s_a]));
        AssertWaits(Timeout.InfiniteTimeSpan);
        Assert.IsTrue(_schedule.SetNetwork(true, [s_a]));
        AssertAsks(s_a);
        Assert.IsTrue(_schedule.SetNetwork(false, [s_a]));
        AssertWaits(Timeout.InfiniteTimeSpan);
    }

    [TestMethod]
    public void Answers_DoubleTheTime()
    {
        _schedule.SetNetwork(true, [s_a, s_b]);
        foreach (int seconds in new[] { 64, 128, 256, 512, 1024, 2048, 2048 })
        {
            AssertAsks(s_a);
            _schedule.OnAnswer(hasJumped: false);
            AssertWaitsThen(seconds);
        }
        _schedule.OnAnswer(hasJumped: true);
        AssertWaitsThen(64);
    }

    [TestMethod]
    public void Failures_GoToTheNextServerThenWaitLonger()
    {
        _schedule.SetNetwork(true, [s_a, s_b, s_c]);
        foreach (int seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            foreach (TimeServer server in new[] { s_a, s_b, s_c })
            {
                AssertAsks(server);
                _schedule.OnFailure();
            }
            AssertWaitsThen(seconds);
        }
        Assert.AreEqual(8, _schedule.PassCount);
    }

    [TestMethod]
    public void ServerThatAnswers_IsAskedAgain()
    {
        _schedule.SetNetwork(true, [s_a, s_b]);
        _schedule.OnFailure();
        AssertAsks(s_b);
        _schedule.OnAnswer(hasJumped: false);
        AssertWaitsThen(64);
        AssertAsks(s_b);

        // After a failure, the waits start again.
        _schedule.OnFailure();
        AssertAsks(s_a);
        _schedule.OnFailure();
        AssertWaitsThen(1);
    }

    [TestMethod]
    public void NetworkThatComesBack_EndsTheWait()
    {
        _schedule.SetNetwork(true, [s_a]);
        for (int i = 0; i < 5; i++)
        {
            _schedule.OnFailure();
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        _schedule.OnFailure();
        Assert.IsFalse(_schedule.SetNetwork(true, [s_a]));
        AssertWaits(TimeSpan.FromSeconds(32));
        _schedule.SetNetwork(false, [s_a]);
        _schedule.SetNetwork(true, [s_a]);
        AssertAsks(s_a);
        _schedule.OnFailure();
        AssertWaitsThen(1);
    }

    [TestMethod]
    public void OtherServers_AreAskedAtOnce()
    {
        _schedule.SetNetwork(true, [s_a]);
        _schedule.OnAnswer(hasJumped: false);
        AssertWaitsThen(64);
        _schedule.OnAnswer(hasJumped: false);
        _time.Advance(TimeSpan.FromSeconds(100));
        AssertWaits(TimeSpan.FromSeconds(28));
        Assert.IsTrue(_schedule.SetNetwork(true, [s_b, s_c]));
        AssertAsks(s_b);
    }

    [TestMethod]
    public void NetworkThatComesAndGoes_IsNoReasonToAskAllTheTime()
    {
        _schedule.SetNetwork(true, [s_a]);
        _schedule.OnAnswer(hasJumped: false);
        for (int i = 0; i < 60; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _schedule.SetNetwork(false, [s_a]);
            _schedule.SetNetwork(true, i % 2 == 0 ? [s_b] : [s_a]);
        }
        AssertWaits(TimeSpan.FromSeconds(4));

        // But a person who has set the time does not wait.
        _schedule.AskNow();
        AssertAsks(s_a);
        Assert.IsTrue(_schedule.SetNetwork(true, [s_b]));
        AssertAsks(s_b);
    }

    [TestMethod]
    public void NetworkThatComesAndGoes_IsNoFloodWithoutAnAnswerEither()
    {
        int count = 0;
        for (int i = 0; i < 6400; i++)
        {
            _schedule.SetNetwork(i % 2 == 0, i % 3 == 0 ? [s_a] : [s_b]);
            if (_schedule.GetNext(out _) is not null) count++;
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.IsInRange(10, 50, count); // In more than ten minutes

        // It is quiet again.
        _schedule.SetNetwork(true, [s_a]);
        _time.Advance(TimeSpan.FromSeconds(64));
        AssertAsks(s_a);
        _schedule.SetNetwork(false, [s_a]);
        _schedule.SetNetwork(true, [s_a]);
        AssertAsks(s_a);
    }

    [TestMethod]
    public void ServerThatRefuses_IsLeftAloneForAnHour()
    {
        _schedule.SetNetwork(true, [s_a, s_b]);
        AssertAsks(s_a);
        _schedule.OnRefusal();
        AssertAsks(s_b);
        _schedule.OnFailure();
        AssertWaitsThen(1);
        AssertAsks(s_b);

        // Also a new network does not change it.
        _schedule.SetNetwork(false, [s_a, s_b]);
        _schedule.SetNetwork(true, [s_a, s_b]);
        AssertAsks(s_b);
        _schedule.OnRefusal();
        _time.Advance(TimeSpan.FromSeconds(1));
        AssertWaits(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(2));
        _time.Advance(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(2));
        AssertAsks(s_a);
    }

    private void AssertAsks(TimeServer expected) => Assert.AreEqual(expected, _schedule.GetNext(out _));

    private void AssertWaits(TimeSpan expected)
    {
        Assert.IsNull(_schedule.GetNext(out TimeSpan delay));
        Assert.AreEqual(expected, delay);
    }

    private void AssertWaitsThen(int seconds)
    {
        AssertWaits(TimeSpan.FromSeconds(seconds));
        _time.Advance(TimeSpan.FromSeconds(seconds));
        Assert.IsNotNull(_schedule.GetNext(out _));
    }
}
