// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Globalization;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The whole service, with a kernel, a network and servers of the test. No test waits for real time, except for the disk.</summary>
[TestClass]
public sealed class TimeServiceTests
{
    private const string Condition = "time.synchronized";
    private const string A = "10.0.0.1";
    private const string B = "10.0.0.2";

    private static readonly DateTimeOffset s_imageTime = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset s_start = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan s_step = TimeSpan.FromMilliseconds(250);

    private readonly FakeNetwork _network = new();
    private readonly ConcurrentQueue<string> _output = [];
    private readonly string _directory = Directory.CreateTempSubdirectory("melody-time-").FullName;
    private MachineClock _clock = null!;
    private FakePlatform _platform = null!;
    private TestMachine _machine = null!;
    private ITime _time = null!;

    public TestContext TestContext { get; set; } = null!;

    private string LastTimePath => Path.Combine(_directory, "last-time");

    [TestInitialize]
    public void Initialize() => SetClock(s_start);

    [TestCleanup]
    public async Task CleanupAsync()
    {
        if (_machine is not null) await _machine.DisposeAsync();
        foreach (string line in _output) TestContext.WriteLine(line);
        Directory.Delete(_directory, recursive: true);
    }

    // The table of the situations.

    [TestMethod]
    [DataRow("2001-01-01", null, "2026-12-01")]
    [DataRow("2001-01-01", "2028-05-06T07:08:09.0000000Z\n", "2028-05-06T07:08:09")]
    [DataRow("2001-01-01", "2020-01-01T00:00:00.0000000Z\n", "2026-12-01")]
    [DataRow("2001-01-01", "2028-05-06T07:0", "2026-12-01")]
    [DataRow("2001-01-01", "", "2026-12-01")]
    [DataRow("2001-01-01", "9999-01-01T00:00:00.0000000Z\n", "2026-12-01")]
    [DataRow("2029-01-01", "2028-05-06T07:08:09.0000000Z\n", "2029-01-01")]
    public async Task Start_SetsTheClockToTheLastKnownTime(string clock, string? lastTime, string expected)
    {
        SetClock(Parse(clock));
        if (lastTime is not null) await File.WriteAllTextAsync(LastTimePath, lastTime);
        await StartAsync();
        ClockState state = await _time.GetStateAsync();
        Assert.AreEqual(Parse(expected), state.Now);
        Assert.IsFalse(state.IsSynchronized);
        Assert.IsNull(state.LastAnswer);
        Assert.IsFalse(_machine.GetCondition(Condition));
    }

    [TestMethod]
    public async Task HugeLastTime_IsNotRead()
    {
        SetClock(Parse("2001-01-01"));
        await File.WriteAllBytesAsync(LastTimePath, new byte[1 << 20]);
        await StartAsync();
        Assert.AreEqual(s_imageTime, _clock.GetUtcNow());
    }

    [TestMethod]
    public async Task Online_AsksFourTimesAndUsesTheShortestWay()
    {
        FakeServer server = _platform.AddServer(A, s_start.AddHours(1));
        int count = 0;
        server.Reply = answer =>
        {
            // The answer to the third question comes at once. The others are a minute wrong.
            bool isBest = ++count == 3;
            server.Way = isBest ? TimeSpan.Zero : TimeSpan.FromMilliseconds(250);
            return [(isBest ? answer : answer with { Transmitted = answer.Transmitted + (60ul << 32) }).ToPacket()];
        };
        server.Way = TimeSpan.FromMilliseconds(250);
        await StartAsync();
        _network.Change(true, A);
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));

        TimeSpan first = server.Questions.First();
        CollectionAssert.AreEqual(new[] { 0.0, 250, 500, 750 }, server.Questions.Select(time => (time - first).TotalMilliseconds).ToArray());
        Assert.IsLessThan(300, Math.Abs((_clock.GetUtcNow() - server.Now).TotalMilliseconds));
    }

    [TestMethod]
    public async Task LargeOffset_IsAJump()
    {
        FakeServer server = _platform.AddServer(A, s_start.AddYears(3));
        await StartAsync();
        await SynchronizeAsync();

        CollectionAssert.AreEqual(new[] { "set", "adjust 0" }, _platform.Changes);
        AssertClock(server);
        ClockState state = await _time.GetStateAsync();
        Assert.IsTrue(state.IsSynchronized);
        Assert.AreEqual(A, state.Server);
        Assert.AreEqual((s_start.AddYears(3) - s_start).TotalMilliseconds, state.OffsetMilliseconds, 1);
        Assert.IsLessThan(2, Math.Abs((state.Now - state.LastAnswer!.Value).TotalSeconds));
        AssertLogged("The clock was set from 2027-01-01 00:00:0", "to 2030-01-01 00:00:0", A);
        await WaitForLastTimeAsync(server.Now);
    }

    [TestMethod]
    [DataRow(128)]
    [DataRow(-128)]
    [DataRow(3)]
    public async Task SmallOffset_IsCorrectedSlowly(int milliseconds)
    {
        FakeServer server = _platform.AddServer(A, s_start.AddMilliseconds(milliseconds));
        await StartAsync();
        await SynchronizeAsync();
        CollectionAssert.AreEqual(new[] { $"adjust {milliseconds}" }, _platform.Changes);
        AssertClock(server);
        Assert.AreEqual(milliseconds, (await _time.GetStateAsync()).OffsetMilliseconds, 0.01);
    }

    [TestMethod]
    [DataRow(129)]
    [DataRow(-129)]
    public async Task OffsetOverTheLimit_IsAJump(int milliseconds)
    {
        _platform.AddServer(A, s_start.AddMilliseconds(milliseconds));
        await StartAsync();
        await SynchronizeAsync();
        CollectionAssert.AreEqual(new[] { "set", "adjust 0" }, _platform.Changes);
    }

    [TestMethod]
    public async Task MaxError_IsHalfOfTheWay()
    {
        _platform.AddServer(A, s_start).Way = TimeSpan.FromMilliseconds(500);
        await StartAsync();
        await SynchronizeAsync();
        Assert.AreEqual(250, _platform.MaxErrors.Single().TotalMilliseconds, 0.01);
    }

    [TestMethod]
    public async Task NextQuestion_ComesAfter64SecondsThen128()
    {
        FakeServer server = _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        await AdvanceUntilAsync(() => server.Questions.Count >= 12, TimeSpan.FromMinutes(5));
        TimeSpan[] rounds = [.. server.Questions.Chunk(4).Select(static round => round[0])];
        Assert.AreEqual(64, (rounds[1] - rounds[0]).TotalSeconds, 2);
        Assert.AreEqual(128, (rounds[2] - rounds[1]).TotalSeconds, 2);
    }

    [TestMethod]
    public async Task WithoutANetwork_TheClockStaysSynchronized()
    {
        _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        _network.Change(false);
        await AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
        Assert.IsTrue((await _time.GetStateAsync()).IsSynchronized);
        Assert.IsTrue(_machine.GetCondition(Condition));
    }

    [TestMethod]
    public async Task ServerWithoutAnAnswer_IsFollowedByTheNextOne()
    {
        FakeServer silent = _platform.AddServer(A, s_start);
        silent.Reply = static _ => [];
        FakeServer server = _platform.AddServer(B, s_start.AddHours(1));
        await StartAsync();
        await SynchronizeAsync(A, B);
        Assert.HasCount(4, silent.Questions);
        AssertClock(server);
        AssertLogged(A, "it does not answer");
    }

    [TestMethod]
    public async Task NetworkThatComesBack_IsUsedAtOnce()
    {
        FakeServer server = _platform.AddServer(A, s_start);
        server.Reply = static _ => [];
        await StartAsync();
        _network.Change(true, A);
        await AdvanceAsync(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(1));
        _network.Change(false, A);
        await AdvanceAsync(TimeSpan.FromSeconds(3), s_step);
        int count = server.Questions.Count;
        await AdvanceAsync(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(1));
        Assert.HasCount(count, server.Questions);

        // Without more time.
        _network.Change(true, A);
        await WaitUntilAsync(() => server.Questions.Count == count + 1);
        Assert.AreEqual(1, _output.Count(static line => line.Contains("it does not answer")));
    }

    // What is refused.

    [TestMethod]
    [DataRow(9)]
    [DataRow(-9)]
    [DataRow(11)]
    [DataRow(-11)]
    public async Task LaterJumpOfMoreThanTenMinutes_IsRefused(int minutes)
    {
        FakeServer server = _platform.AddServer(A, s_start.AddYears(1));
        await StartAsync();
        await SynchronizeAsync();
        DateTimeOffset right = server.Now;
        TimeSpan uptime = _clock.Uptime;

        server.Now = right.AddMinutes(minutes);
        int count = server.Questions.Count;
        await AdvanceUntilAsync(() => server.Questions.Count > count, TimeSpan.FromMinutes(2));
        await AdvanceAsync(TimeSpan.FromSeconds(3), s_step);
        bool isRefused = Math.Abs(minutes) > 10;
        TimeSpan change = _clock.GetUtcNow() - (right + (_clock.Uptime - uptime));
        Assert.AreEqual(isRefused ? 0 : minutes, change.TotalMinutes, 0.01);
        Assert.IsTrue((await _time.GetStateAsync()).IsSynchronized);
        if (isRefused) AssertLogged(A, "more than 10 minutes away");
    }

    [TestMethod]
    public async Task WrongPackets_AreNoReasonToStop()
    {
        var random = new Random(1);
        FakeServer server = _platform.AddServer(A, s_start.AddHours(1));
        server.Reply = answer =>
        {
            byte[] noise = new byte[random.Next(0, 3000)];
            random.NextBytes(noise);
            return [[], noise, answer.ToPacket(47), (answer with { Origin = answer.Origin ^ 1, Transmitted = 1ul << 63 }).ToPacket(), answer.ToPacket(100), answer.ToPacket()];
        };
        await StartAsync();
        await SynchronizeAsync();
        AssertClock(server);
    }

    [TestMethod]
    public async Task Flood_DoesNotHoldUpTheService()
    {
        FakeServer flood = _platform.AddServer(A, s_start);
        flood.Reply = static _ => Enumerable.Repeat(new byte[48], 100_000);
        _platform.AddServer(B, s_start);
        await StartAsync();
        await SynchronizeAsync(A, B);
        Assert.HasCount(1, flood.Questions);
    }

    [TestMethod]
    public async Task ServerThatRefuses_IsLeftAlone()
    {
        FakeServer server = _platform.AddServer(A, s_start);
        server.Reply = static answer => [(answer with { Stratum = 0, Reference = "RATE" }).ToPacket()];
        await StartAsync();
        _network.Change(true, A);
        await AdvanceAsync(TimeSpan.FromMinutes(59), TimeSpan.FromSeconds(10));
        Assert.HasCount(1, server.Questions);
        AssertLogged(A, "does not want to be asked");
        await AdvanceAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10));
        Assert.HasCount(2, server.Questions);
    }

    [TestMethod]
    public async Task ClosedPort_IsFollowedByTheNextServerAtOnce()
    {
        _platform.AddServer(A, s_start).IsPortClosed = true;
        FakeServer server = _platform.AddServer(B, s_start);
        await StartAsync();
        _network.Change(true, A, B);
        await WaitUntilAsync(() => server.Questions.Count == 1);
    }

    // The restart of the service.

    [TestMethod]
    public async Task Restart_IsNotSeen()
    {
        FakeServer server = _platform.AddServer(A, s_start.AddYears(1));
        await StartAsync();
        await SynchronizeAsync();
        ClockState before = await _time.GetStateAsync();
        int count = _platform.Changes.Count;
        _network.Change(false);

        // The file is a trap: its time must not count in the same boot.
        await WaitForLastTimeAsync(server.Now);
        await File.WriteAllTextAsync(LastTimePath, "2050-01-01T00:00:00.0000000Z\n");
        await _machine.RestartAsync();
        await _machine.WaitForConditionAsync(Condition);
        ClockState after = await _time.GetStateAsync();
        Assert.AreEqual(before with { Now = after.Now }, after);
        Assert.HasCount(count, _platform.Changes);
        AssertClock(server);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LimitOfTenMinutes_IsForgottenByABootAndNotByARestart(bool isBoot)
    {
        FakeServer server = _platform.AddServer(A, s_start.AddYears(1));
        await StartAsync();
        await SynchronizeAsync();
        await WaitForLastTimeAsync(server.Now);
        _network.Change(false);
        await SettleAsync();
        if (isBoot) _platform.Kept = null;
        await _machine.RestartAsync();
        Assert.AreEqual(!isBoot, (await _time.GetStateAsync()).IsSynchronized);

        server.Now = server.Now.AddHours(1);
        int count = server.Questions.Count;
        _network.Change(true, A);
        await AdvanceUntilAsync(() => server.Questions.Count >= count + 4);
        await AdvanceAsync(TimeSpan.FromSeconds(1), s_step);
        Assert.AreEqual(isBoot ? 0 : 60, (server.Now - _clock.GetUtcNow()).TotalMinutes, 0.01);
    }

    [TestMethod]
    [DataRow("damaged")]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("[1]")]
    public async Task DamagedKeptState_IsIgnored(string content)
    {
        _platform.Kept = System.Text.Encoding.UTF8.GetBytes(content);
        _platform.AddServer(A, s_start);
        await StartAsync();
        Assert.IsFalse((await _time.GetStateAsync()).IsSynchronized);
        await SynchronizeAsync();
    }

    [TestMethod]
    public async Task StateThatCannotBeKept_IsOnlyAWarning()
    {
        _platform.IsKeepBroken = true;
        _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        await SettleAsync();
        AssertLogged("The next process of this service will not know");
    }

    // The last known time.

    [TestMethod]
    public async Task LastTimeInTheFuture_DoesNotRefuseTheRightTime()
    {
        SetClock(Parse("2001-01-01"));
        await File.WriteAllTextAsync(LastTimePath, "2099-01-01T00:00:00.0000000Z\n");
        FakeServer server = _platform.AddServer(A, s_start);
        await StartAsync();
        Assert.AreEqual(2099, _clock.GetUtcNow().Year);
        await SynchronizeAsync();
        AssertClock(server);
        await WaitForLastTimeAsync(server.Now);
    }

    [TestMethod]
    public async Task LastTime_IsWrittenEachHourAndAtTheStop()
    {
        FakeServer server = _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        await WaitForLastTimeAsync(server.Now);
        DateTimeOffset first = ReadLastTime();

        // An answer alone is no reason to write.
        await AdvanceAsync(TimeSpan.FromMinutes(50), TimeSpan.FromSeconds(10));
        Assert.AreEqual(first, ReadLastTime());
        await AdvanceAsync(TimeSpan.FromMinutes(11), TimeSpan.FromSeconds(10));
        await WaitForLastTimeAsync(first.AddHours(1));

        await AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
        await _machine.StopAsync();
        Assert.AreEqual(_clock.GetUtcNow(), ReadLastTime());
    }

    [TestMethod]
    public async Task TimeThatNobodyKnows_IsNotWritten()
    {
        await StartAsync();
        await AdvanceAsync(TimeSpan.FromHours(3), TimeSpan.FromMinutes(1));
        await _machine.StopAsync();
        Assert.IsFalse(File.Exists(LastTimePath));
    }

    [TestMethod]
    public async Task LastTimeThatCannotBeWritten_IsOnlyAWarning()
    {
        Directory.CreateDirectory(LastTimePath);
        _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        await WaitUntilAsync(() => _output.Any(static line => line.Contains("The last known time cannot be written")));
        await _time.GetStateAsync();
    }

    // A person sets the time.

    [TestMethod]
    public async Task SetTime_CountsUntilTheNextAnswer()
    {
        FakeServer server = _platform.AddServer(A, s_start.AddYears(1));
        await StartAsync();
        await SynchronizeAsync();
        _network.Change(false);
        await SettleAsync();
        _platform.Changes.Clear();

        DateTimeOffset time = Parse("2027-06-01T12:00:00");
        await _time.SetTimeAsync(time);
        ClockState state = await _time.GetStateAsync();
        Assert.AreEqual(new ClockState(time, false, null, 0, null), state);
        await _machine.WaitForConditionAsync(Condition, false);
        CollectionAssert.AreEqual(new[] { "set", "adjust 0" }, _platform.Changes);
        AssertLogged("to 2027-06-01 12:00:00.000Z by test");
        await WaitForLastTimeAsync(time);

        // The next process knows it too: it does not go back to a synchronized clock, and does not touch the time.
        await _machine.RestartAsync();
        Assert.AreEqual(state, await _time.GetStateAsync());
        Assert.IsFalse(_machine.GetCondition(Condition));

        // The answer is months away.
        await SynchronizeAsync();
        AssertClock(server);
    }

    [TestMethod]
    public async Task SetTime_AsksTheServerAtOnce()
    {
        FakeServer server = _platform.AddServer(A, s_start);
        await StartAsync();
        await SynchronizeAsync();
        await SettleAsync();
        int count = server.Questions.Count;
        await _time.SetTimeAsync(s_start.AddDays(3));
        await WaitUntilAsync(() => server.Questions.Count > count);
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));
        AssertClock(server);
    }

    [TestMethod]
    [DataRow("2026-11-30T23:59:59", "before the build of this Melody")]
    [DataRow("9999-01-01", "cannot have the time")]
    public async Task SetTime_RefusesAnImpossibleTime(string time, string message)
    {
        await StartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => _time.SetTimeAsync(Parse(time)));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, exception.Code);
        Assert.Contains(message, exception.Message);
        Assert.AreEqual(s_start, _clock.GetUtcNow());
    }

    [TestMethod]
    public async Task SetTime_NeedsThePermission()
    {
        await StartAsync();
        ITime visitor = _machine.Open<ITime>(permissions: []);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => visitor.SetTimeAsync(s_start));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual("melody.time/set", exception.Permission);
        Assert.AreEqual(s_start, (await visitor.GetStateAsync()).Now);
    }

    [TestMethod]
    public async Task Watch_GivesEachAnswerAndEachChangeByHand()
    {
        _platform.AddServer(A, s_start);
        await StartAsync();
        await using IAsyncEnumerator<ClockState> states = _time.WatchStateAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.IsFalse(states.Current.IsSynchronized);

        // The time alone is no change.
        Task<bool> next = states.MoveNextAsync().AsTask();
        await AdvanceAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1));
        Assert.IsFalse(next.IsCompleted);

        await SynchronizeAsync();
        Assert.IsTrue(await next);
        Assert.IsTrue(states.Current.IsSynchronized);
        DateTimeOffset? first = states.Current.LastAnswer;

        next = states.MoveNextAsync().AsTask();
        await AdvanceUntilAsync(() => next.IsCompleted, TimeSpan.FromMinutes(2));
        Assert.AreEqual(64, (states.Current.LastAnswer - first)!.Value.TotalSeconds, 3);

        // Two states that differ only in the time.
        _network.Change(false);
        await SettleAsync();
        for (int day = 1; day <= 2; day++)
        {
            await _time.SetTimeAsync(s_start.AddDays(day));
            Assert.IsTrue(await states.MoveNextAsync());
            Assert.AreEqual(s_start.AddDays(day), states.Current.Now);
        }
    }

    // Servers and names.

    [TestMethod]
    public async Task Setting_WinsOverDhcpAndLeavesOutWrongEntries()
    {
        FakeServer own = _platform.AddServer(A, s_start);
        FakeServer dhcp = _platform.AddServer(B, s_start);
        await StartAsync($"http://wrong, {A}:1123,, {A}:1123");
        await SynchronizeAsync(B);
        Assert.IsNotEmpty(own.Questions);
        Assert.IsEmpty(dhcp.Questions);
        Assert.AreEqual($"{A}:1123", (await _time.GetStateAsync()).Server);
        AssertLogged("'http://wrong' in the setting 'servers' is not a time server");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("::::")]
    public async Task WithoutAServer_TheDefaultOneIsUsed(string setting)
    {
        _platform.Names["time.cloudflare.com"] = [A];
        _platform.AddServer(A, s_start);
        await StartAsync(setting);
        _network.Change(true);
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));
        Assert.AreEqual("time.cloudflare.com", (await _time.GetStateAsync()).Server);
    }

    [TestMethod]
    public async Task AddressWithoutAWay_IsSkipped()
    {
        _platform.Names["time.example.com"] = ["fd00::1", A];
        _platform.AddServer(A, s_start);
        await StartAsync("time.example.com");
        await SynchronizeAsync();
    }

    [TestMethod]
    public async Task AddressWithoutAnAnswer_IsFollowedByTheNextOne()
    {
        _platform.Names["time.example.com"] = ["fd00::1", A];
        _platform.AddServer("fd00::1", s_start).Reply = static _ => [];
        _platform.AddServer(A, s_start);
        await StartAsync("time.example.com");
        await SynchronizeAsync();
    }

    [TestMethod]
    public async Task NameThatNobodyKnows_IsFollowedByTheNextServer()
    {
        // The lookup of the first one never ends, and the one of the second one fails.
        _platform.Names["missing.example.com"] = [];
        _platform.AddServer(A, s_start);
        await StartAsync($"slow.example.com, missing.example.com, {A}");
        _network.Change(true);
        await AdvanceAsync(TimeSpan.FromSeconds(14), TimeSpan.FromSeconds(1));
        Assert.IsFalse(_machine.GetCondition(Condition));
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));
        AssertLogged("slow.example.com is not used: nobody knows the address");
        AssertLogged("missing.example.com is not used");
    }

    [TestMethod]
    public async Task Stop_DoesNotWaitForALookup()
    {
        await StartAsync("slow.example.com");
        _network.Change(true);
        await SettleAsync();
        long start = TimeProvider.System.GetTimestamp();
        await _machine.StopAsync();
        Assert.IsLessThan(1500, TimeProvider.System.GetElapsedTime(start).TotalMilliseconds);
        Assert.IsFalse(_output.Any(static line => line.Contains("Something still runs")));
    }

    // Others fail.

    [TestMethod]
    public async Task NetworkServiceThatFails_IsAskedAgain()
    {
        _network.IsBroken = true;
        _platform.AddServer(A, s_start);
        await StartAsync();
        await AdvanceAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, _output.Count(static line => line.Contains("The state of the network is not known")));
        _network.IsBroken = false;
        await SynchronizeAsync();
    }

    [TestMethod]
    public async Task KernelThatRefuses_IsOnlyAWarning()
    {
        SetClock(Parse("2001-01-01"));
        _platform.ClockError = LinuxError.OperationNotPermitted;
        _platform.AddServer(A, s_start);
        await StartAsync();
        _network.Change(true, A);
        await AdvanceAsync(TimeSpan.FromSeconds(10), s_step);
        Assert.IsFalse((await _time.GetStateAsync()).IsSynchronized);
        AssertLogged("the kernel does not correct the clock");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => _time.SetTimeAsync(s_start));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);

        _platform.ClockError = default;
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));
    }

    private void SetClock(DateTimeOffset time)
    {
        _clock = new MachineClock(time);
        _platform = new FakePlatform(_clock);
    }

    private async Task StartAsync(string? servers = null)
    {
        var options = new TestMachineOptions
        {
            Provide = [_network],
            Time = _clock,
            StateDirectory = _directory,
            Settings = servers is null ? new Dictionary<string, string>() : new() { ["servers"] = servers },
            Output = _output.Enqueue,
        };
        _machine = await TestMachine.StartAsync(options, context => new TimeService(context, context.Time, context.Melody.Open<INetwork>()) { Platform = _platform, ImageTime = s_imageTime });
        _time = _machine.Open<ITime>();
    }

    /// <summary>Goes online, and waits for the first answer that counts.</summary>
    private async Task SynchronizeAsync(params string[] servers)
    {
        _network.Change(true, servers.Length == 0 ? [A] : servers);
        await AdvanceUntilAsync(() => _machine.GetCondition(Condition));
        await SettleAsync();
    }

    private async Task AdvanceUntilAsync(Func<bool> condition, TimeSpan? limit = null)
    {
        await SettleAsync();
        TimeSpan end = _clock.Uptime + (limit ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            Assert.IsLessThan(end, _clock.Uptime, "It did not happen.");
            _clock.Advance(s_step);
            await SettleAsync();
        }
    }

    private async Task AdvanceAsync(TimeSpan time, TimeSpan step)
    {
        await SettleAsync();
        for (TimeSpan end = _clock.Uptime + time; _clock.Uptime < end;)
        {
            _clock.Advance(step);
            await SettleAsync();
        }
    }

    /// <summary>Lets the service do what it can do without more time. Each call is a turn of its loop, and of the one of the machine.</summary>
    private async Task SettleAsync()
    {
        for (int i = 0; i < 8; i++) await _time.GetStateAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Assert.IsTrue(condition());
    }

    private Task WaitForLastTimeAsync(DateTimeOffset expected) => WaitUntilAsync(() => File.Exists(LastTimePath) && (ReadLastTime() - expected).Duration() < TimeSpan.FromSeconds(30));

    private DateTimeOffset ReadLastTime()
    {
        using var file = new FileStream(LastTimePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return Parse(reader.ReadToEnd().Trim());
    }

    private void AssertClock(FakeServer server) => Assert.IsLessThan(0.1, Math.Abs((_clock.GetUtcNow() - server.Now).TotalMilliseconds));

    private void AssertLogged(params string[] parts) => Assert.IsTrue(_output.Any(line => parts.All(line.Contains)), string.Join(" … ", parts));

    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
