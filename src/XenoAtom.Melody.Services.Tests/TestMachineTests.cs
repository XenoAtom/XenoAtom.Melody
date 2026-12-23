// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A whole service, without a machine: the host, the client and the test machine.</summary>
[TestClass]
public sealed class TestMachineTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly List<string> _output = [];
    private readonly FakeStore _store = new();

    [TestMethod]
    public async Task Calls_ReachTheService()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        Assert.AreEqual(5, await counter.AddAsync(5));
        Assert.AreEqual(7, await counter.AddAsync(2));
        Assert.AreEqual("test.counter True", await counter.DoAsync("thread"));
        Assert.AreEqual("test.counter 1.0.0 True", await counter.DoAsync("context"));
        await counter.ResetAsync();
        Assert.AreEqual(1, await counter.AddAsync(1));
    }

    [TestMethod]
    public async Task Permission_IsNeeded()
    {
        await using TestMachine machine = await StartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<ICounter>([]).ResetAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual("test.counter/reset", exception.Permission);
        await machine.Open<ICounter>(["test.counter/reset"]).ResetAsync();
        Assert.AreEqual("test 1000 True", await machine.Open<ICounter>().DoAsync("caller"));
        Assert.AreEqual("sample.app 1001 False", await machine.Open<ICounter>(new ServiceCaller("sample.app", 1001, [])).DoAsync("caller"));
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => ServiceCaller.Current).Message, "There is no caller");
    }

    [TestMethod]
    public async Task MissingService_NamesTheInterface()
    {
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => TestMachine.StartAsync<CounterService>());
        Assert.AreEqual("The service 'test.counter' cannot start: The machine has no IStore, which 'test.counter' needs. Give it an object that implements it: TestMachine.StartAsync<…>(provide: new FakeStore()).", exception.Message);
    }

    [TestMethod]
    public async Task OptionalService_IsNullWhenItIsNotThere()
    {
        await using (TestMachine machine = await StartAsync()) Assert.AreEqual("none", await machine.Open<ICounter>().DoAsync("name"));
        await using (TestMachine machine = await StartAsync(new FakeNames())) Assert.AreEqual("a name", await machine.Open<ICounter>().DoAsync("name"));
    }

    [TestMethod]
    [DataRow(null, null, "null en")]
    [DataRow("apples", null, "apples en")]
    [DataRow("", "fr", " fr", DisplayName = "An empty text is a value")]
    public async Task Settings_AreThoseOfTheTestAndTheDefaults(string? unit, string? language, string expected)
    {
        var settings = new Dictionary<string, string>();
        if (unit is not null) settings.Add("unit", unit);
        if (language is not null) settings.Add("language", language);
        await using TestMachine machine = await TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [_store], Settings = settings });
        Assert.AreEqual(expected, await machine.Open<ICounter>().DoAsync("settings"));
        await machine.RestartAsync();
        Assert.AreEqual(expected, await machine.Open<ICounter>().DoAsync("settings"));
    }

    [TestMethod]
    public async Task SettingThatTheServiceDoesNotHave_IsAnError()
    {
        var options = new TestMachineOptions { Provide = [_store], Settings = new Dictionary<string, string> { ["color"] = "red" } };
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<CounterService>(options))).Message, "The service 'test.counter' has no setting 'color'. It has: unit, language.");
        await using TestMachine machine = await StartAsync();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<ICounter>().DoAsync("wrong setting"));
        StringAssert.Contains(GetOutput(), "The service 'test.counter' has no setting 'color'. Add [UseSetting(\"color\", \"…\")] to its class.");
    }

    [TestMethod]
    public async Task ServiceThatTheTestCreates_RunsAlsoAfterARestart()
    {
        int count = 0;
        await using TestMachine machine = await TestMachine.StartAsync(new TestMachineOptions { Provide = [_store] },
            context => new CounterService(context, context.Time, context.Melody.Open<IStore>(), null) { Part = $"fake {++count} {context.Loop.IsCurrent}" });
        Assert.AreEqual("fake 1 True", await machine.Open<ICounter>().DoAsync("part"));
        await machine.RestartAsync();
        Assert.AreEqual("fake 2 True", await machine.Open<ICounter>().DoAsync("part"));
        await using TestMachine normal = await StartAsync();
        Assert.AreEqual("real", await normal.Open<ICounter>().DoAsync("part"));
    }

    [TestMethod]
    public async Task WrongUse_IsAnErrorWithAdvice()
    {
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<CounterService>("text"))).Message, "String implements no interface with a [MelodyContract].");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<CounterService>(new FakeStore(), new FakeStore()))).Message, "Two objects implement IStore.");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => TestMachine.StartAsync<FakeStore>())).Message, "has no generated code. It needs a [MelodyService]");
        await using TestMachine machine = await StartAsync();
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => machine.Open<IStore>()).Message, "The service 'test.counter' does not offer IStore, which is test.store 1. It offers: test.counter 1.");
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => machine.GetCondition("counter.empty")).Message, "It sets: counter.full.");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Open<ICounter>().DoAsync("condition"));
        Assert.AreEqual(JsonRpcErrorCodes.InternalError, exception.Code);
        StringAssert.Contains(GetOutput(), "The service 'test.counter' may not set the condition 'counter.empty'. Add [SetsCondition(\"counter.empty\")] to its class.");
    }

    [TestMethod]
    public async Task StartThatFails_GivesTheException()
    {
        _store.Value = -1;
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => StartAsync());
        Assert.AreEqual("The service 'test.counter' cannot start: The store is damaged.", exception.Message);
        Assert.IsInstanceOfType<InvalidDataException>(exception.InnerException);
        StringAssert.Contains(GetOutput(), "[FATAL] [test.counter] The service cannot start.");
    }

    [TestMethod]
    public async Task Exceptions_OfAMethod()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        JsonRpcException known = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.DoAsync("error"));
        Assert.AreEqual(7, known.Code);
        Assert.AreEqual("for the caller", known.Message);

        JsonRpcException unexpected = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.DoAsync("fail"));
        Assert.AreEqual(JsonRpcErrorCodes.InternalError, unexpected.Code);
        Assert.DoesNotContain("not for the caller", unexpected.ToString());
        StringAssert.Contains(GetOutput(), $"test.counter/do failed with an unexpected exception, reference {unexpected.Reference}.");
        StringAssert.Contains(GetOutput(), "System.FormatException: not for the caller");
        Assert.AreEqual(1, await counter.AddAsync(1));
    }

    [TestMethod]
    [DataRow("background", "background True")]
    [DataRow("void", "async void")]
    [DataRow("open group later", "A group of calls was left open, so its calls never leave. Begin a group in a 'using' without an 'await' inside.")]
    public async Task ExceptionThatNobodyCatches_EndsTheService(string what, string message)
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        await counter.DoAsync(what);
        Assert.AreEqual(message, (await machine.WaitForFailureAsync()).Message);

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.AddAsync(1));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        InvalidOperationException ended = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => machine.WaitForConditionAsync("counter.full"));
        Assert.AreEqual($"The service 'test.counter' has failed, so the condition 'counter.full' cannot become true: {message}", ended.Message);

        // System starts it again.
        await machine.RestartAsync();
        Assert.AreEqual(1, await counter.AddAsync(1));
    }

    [TestMethod]
    public async Task GroupThatAMethodLeavesOpen_FailsItsCalls()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.DoAsync("open group"));
        Assert.AreEqual(JsonRpcErrorCodes.InternalError, exception.Code);
        StringAssert.Contains(GetOutput(), "test.counter/do failed with an unexpected exception");
        StringAssert.Contains(GetOutput(), "The group was still open when the code that has begun it returned or began to wait.");
        Assert.AreEqual(1, await counter.AddAsync(1));
    }

    [TestMethod]
    public async Task Group_OfCallsWithDescriptors_LeavesTogether()
    {
        _store.Value = 3;
        await using TestMachine machine = await StartAsync(new FakeNames());
        ICounter counter = machine.Open<ICounter>();
        using OwnedFd one = CounterService.CreateFile("one", 1);
        using OwnedFd two = CounterService.CreateFile("two", 2);
        Task<string>[] names = new Task<string>[2];
        using (JsonRpcGroup.Begin())
        {
            // The contract allows one descriptor for each call.
            names[0] = counter.GetNameAsync(one);
            names[1] = counter.GetNameAsync(two);
        }
        string[] expected = OperatingSystem.IsLinux() ? ["memfd:one (deleted)", "memfd:two (deleted)"] : ["1", "2"];
        CollectionAssert.AreEqual(expected, await Task.WhenAll(names));
        Assert.AreEqual("3 a name", await counter.DoAsync("group"));
    }

    [TestMethod]
    public async Task Condition_IsSetAndEndsWithTheProcess()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        Assert.IsFalse(machine.GetCondition("counter.full"));
        Task full = machine.WaitForConditionAsync("counter.full");
        await counter.AddAsync(99);
        Assert.IsFalse(full.IsCompleted);
        await counter.AddAsync(1);
        await full;
        Assert.IsTrue(machine.GetCondition("counter.full"));

        Task empty = machine.WaitForConditionAsync("counter.full", false);
        await machine.RestartAsync();
        await empty.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task Failure_ResetsConditionsAndCompletesWaitersForFalse()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        await counter.AddAsync(100);
        Assert.IsTrue(machine.GetCondition("counter.full"));
        Task empty = machine.WaitForConditionAsync("counter.full", false);

        await counter.DoAsync("background");
        await machine.WaitForFailureAsync();
        await empty.WaitAsync(s_timeout);
        Assert.IsFalse(machine.GetCondition("counter.full"));
    }

    [TestMethod]
    public async Task Stream_GivesOnlyTheLatestValueToASlowReader()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        await using IAsyncEnumerator<int> values = counter.WatchAsync().GetAsyncEnumerator();
        Assert.IsTrue(await values.MoveNextAsync());
        Assert.AreEqual(0, values.Current);

        for (int i = 0; i < 1000; i++) await counter.AddAsync(1);
        var seen = new List<int>();
        while (seen.LastOrDefault() != 1000)
        {
            Assert.IsTrue(await values.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            seen.Add(values.Current);
        }
        CollectionAssert.AreEqual(seen.Order().ToArray(), seen);
        Assert.IsLessThan(100, seen.Count);
    }

    [TestMethod]
    public async Task Restart_WhatAClientSees()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        await counter.AddAsync(3);
        await using IAsyncEnumerator<int> values = counter.WatchAsync().GetAsyncEnumerator();
        Assert.IsTrue(await values.MoveNextAsync());
        Assert.AreEqual(3, values.Current);
        ValueTask<bool> next = values.MoveNextAsync();
        Task<string> running = counter.DoAsync("wait");
        await counter.DoAsync("thread");
        string directory = await counter.DoAsync("directory");
        await File.WriteAllTextAsync(Path.Combine(directory, "state"), "kept");
        await counter.DoAsync("keep");

        await machine.RestartAsync();

        // The call may have run. The stream has [Idempotent] and goes on with the state of the new process.
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => running.WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.IsTrue(exception.MayHaveRun);
        Assert.IsTrue(await next.AsTask().WaitAsync(s_timeout));
        Assert.AreEqual(0, values.Current);
        Assert.AreEqual(1, await counter.AddAsync(1));
        Assert.AreEqual(directory, await counter.DoAsync("directory"));
        Assert.AreEqual("kept", await File.ReadAllTextAsync(Path.Combine(directory, "state")));
        Assert.AreEqual(OperatingSystem.IsLinux() ? "memfd:kept (deleted), then nothing" : "1234, then nothing", await counter.DoAsync("take"));

        await machine.DisposeAsync();
        Assert.IsFalse(Directory.Exists(directory));
    }

    [TestMethod]
    public async Task Restart_WhileManyCallsAreUnderWay()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        for (int round = 0; round < 10; round++)
        {
            Task<int>[] calls = [.. Enumerable.Range(0, 100).Select(_ => Task.Run(() => counter.AddAsync(0)))];
            await machine.RestartAsync();
            foreach (Task<int> call in calls)
            {
                try
                {
                    Assert.AreEqual(0, await call.WaitAsync(s_timeout));
                }
                catch (JsonRpcException exception)
                {
                    Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
                }
            }
            Assert.AreEqual(0, await counter.AddAsync(0).WaitAsync(s_timeout));
        }
    }

    [TestMethod]
    public async Task Restart_DuringTheStart_KeepsTheCallsThatWait()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        _store.NeverAnswers = true;
        Task first = machine.RestartAsync();
        Task<int> call = counter.AddAsync(1);
        Assert.IsTrue(await _store.Hanging.WaitAsync(s_timeout));
        _store.NeverAnswers = false;
        await machine.RestartAsync().WaitAsync(s_timeout);

        // It has never left, so it goes to the process that starts, although it has no [Idempotent].
        Assert.AreEqual(1, await call.WaitAsync(s_timeout));
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first.WaitAsync(s_timeout));
        Assert.AreEqual("The service 'test.counter' cannot start: it was started again meanwhile.", exception.Message);
    }

    [TestMethod]
    public async Task Restart_ThatGoesOnAfterTheNextOne_LeavesTheNewProcessAlone()
    {
        await using TestMachine machine = await StartAsync();
        _ = machine.Open<ICounter>().DoAsync("block for the test");
        Assert.IsTrue(await CounterService.Blocked.WaitAsync(s_timeout));

        // The first restart waits for the blocked thread. The second one ends the process that the first one has not started yet.
        Task first = machine.RestartAsync();
        await machine.RestartAsync().WaitAsync(s_timeout);
        Assert.AreEqual(100, await machine.Open<ICounter>().AddAsync(100).WaitAsync(s_timeout));
        CounterService.Unblock.Release();

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => first.WaitAsync(s_timeout));
        Assert.AreEqual("The service 'test.counter' cannot start: it was started again meanwhile.", exception.Message);
        Assert.IsTrue(machine.GetCondition("counter.full"));
    }

    [TestMethod]
    public async Task Stop_CancelsCallsThenStopsTheService()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        await counter.AddAsync(4);
        Task<string> running = counter.DoAsync("wait");
        await counter.DoAsync("thread");
        await machine.StopAsync();

        Assert.AreEqual(1004, _store.Value);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => running.WaitAsync(s_timeout));
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.AddAsync(1));
        Assert.AreEqual("The service 'test.counter' has stopped, so it cannot be called.", exception.Message);
        Assert.DoesNotContain("WARN", GetOutput());
        StringAssert.Contains(GetOutput(), "[INFO] [test.counter] disposed");
    }

    [TestMethod]
    public async Task Stop_DoesNotWaitForACallThatIgnoresItsToken()
    {
        await using TestMachine machine = await StartAsync();
        ICounter counter = machine.Open<ICounter>();
        Task<string> running = counter.DoAsync("ignore");
        await counter.DoAsync("thread");
        long start = Stopwatch.GetTimestamp();
        await machine.StopAsync();
        Assert.IsLessThan(TimeSpan.FromSeconds(6), Stopwatch.GetElapsedTime(start));
        Assert.AreEqual(1000, _store.Value);
        StringAssert.Contains(GetOutput(), "Something still runs 2 seconds after its CancellationToken was cancelled.");
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => running.WaitAsync(s_timeout));
    }

    [TestMethod]
    [DataRow(true, "test.counter/do blocked the service for ")]
    [DataRow(false, "Something blocked the service for ")]
    public async Task BlockedLoop_IsInTheOutput(bool isDevelopment, string message)
    {
        await using TestMachine machine = await TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [_store], IsDevelopment = isDevelopment, Output = Write });
        await machine.Open<ICounter>().DoAsync("block");
        await machine.StopAsync();
        StringAssert.Contains(GetOutput(), $"[WARN] [test.counter] {message}");
    }

    [TestMethod]
    public async Task Clock_CanBeMovedByTheTest()
    {
        var time = new FakeTimeProvider();
        await using TestMachine machine = await TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [_store], Time = time, Output = Write });
        ICounter counter = machine.Open<ICounter>();
        Task<string> hour = counter.DoAsync("hour");
        await counter.DoAsync("thread");
        time.Advance(TimeSpan.FromMinutes(59));
        await counter.DoAsync("thread");
        Assert.IsFalse(hour.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual("over", await hour.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task Log_IsInTheOutput()
    {
        _store.Value = 42;
        await using TestMachine machine = await StartAsync();
        StringAssert.Contains(GetOutput(), "[INFO] [test.counter] started with 42");
    }

    [TestMethod]
    public async Task Log_OfAnotherThread_IsInTheOutputOfItsMachine()
    {
        var others = new ConcurrentQueue<string>();
        await using TestMachine machine = await StartAsync(), other = await TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [_store], Output = others.Enqueue });
        await machine.Open<ICounter>().DoAsync("log elsewhere");
        await machine.RestartAsync();
        Assert.IsTrue(SpinWait.SpinUntil(() => Count(GetOutput().Split('\n'), "the background") == 2 && Count(others, "the background") == 1, s_timeout), GetOutput());
        Assert.AreEqual(1, Count(GetOutput().Split('\n'), "a call"));
        Assert.AreEqual(0, Count(others, "a call"));

        static int Count(IEnumerable<string> lines, string origin) => lines.Count(line => line == $"[INFO] [test.counter] slow work of {origin}");
    }

    [TestMethod]
    public async Task ManyMachines_AtTheSameTime()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            await using TestMachine machine = await TestMachine.StartAsync<CounterService>(provide: new FakeStore { Value = i });
            Assert.AreEqual(i + 1, await machine.Open<ICounter>().AddAsync(1));
        })).WaitAsync(s_timeout);
    }

    private Task<TestMachine> StartAsync(params object[] provide) => TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [_store, .. provide], Output = Write });

    private void Write(string line)
    {
        lock (_output) _output.Add(line);
    }

    private string GetOutput()
    {
        lock (_output) return string.Join("\n", _output);
    }
}
