// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>An app in a test machine, and in a process of its own.</summary>
[TestClass]
public sealed class AppTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly FakeStore _store = new() { Value = 4 };

    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task App_UsesWhatTheTestProvides()
    {
        await using TestMachine machine = await TestMachine.StartAsync(_store, new FakeOtherLibrary());
        await using MelodyClient melody = await machine.ConnectAppAsync();
        await AppProgram.UseStoreAsync(melody);
        Assert.AreEqual(5, _store.Value);
        await using (IOtherBook book = await melody.Open<IOtherLibrary>().OpenAsync("Momo")) Assert.AreEqual("the other Momo", await book.ReadAsync());
        Assert.IsTrue(Directory.Exists(melody.StateDirectory));

        Assert.IsNull(melody.OpenIfAvailable<INames>());
        Assert.AreEqual("The machine has no INames, which 'test.app' needs. Give it an object that implements it: TestMachine.StartAsync<…>(provide: new FakeNames()).",
            Assert.ThrowsExactly<InvalidOperationException>(() => melody.Open<INames>()).Message);
    }

    [TestMethod]
    public async Task Stop_LetsTheAppSave()
    {
        await using TestMachine machine = await TestMachine.StartAsync(_store);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        Task app = AppProgram.SaveAtTheEndAsync(melody);
        Assert.IsFalse(melody.Stopping.IsCancellationRequested);
        await machine.StopAsync();
        await app.WaitAsync(s_timeout);
        Assert.AreEqual(1000, _store.Value);

        await melody.DisposeAsync();
        await melody.DisposeAsync();
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => melody.Open<IStore>().ReadAsync())).Code);
    }

    [TestMethod]
    public async Task App_UsesTheServiceOfTheMachine()
    {
        await using TestMachine machine = await TestMachine.StartAsync<CounterService>(_store);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        ICounter counter = melody.Open<ICounter>();
        Assert.AreEqual(5, await counter.AddAsync(1));
        Assert.AreEqual("test.app 1000 True", await counter.DoAsync("caller"));
        await counter.ResetAsync();

        // The client of the app goes on with the next process.
        _store.Value = 8;
        await machine.RestartAsync();
        Assert.AreEqual(9, await counter.AddAsync(1).WaitAsync(s_timeout));

        await using MelodyClient visitor = await machine.ConnectAppAsync(new ServiceCaller("test.visitor", 1001, []));
        Assert.AreEqual("test.visitor 1001 False", await visitor.Open<ICounter>().DoAsync("caller"));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => visitor.Open<ICounter>().ResetAsync())).Code);

        await counter.DoAsync("background");
        await machine.WaitForFailureAsync();

        // As on a machine: the reason of System is behind the error of the call.
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => counter.AddAsync(1).WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        StringAssert.StartsWith(exception.InnerException!.Message, "The service 'test.counter' has failed, so it cannot be called");
    }

    [TestMethod]
    [DataRow("end", 0)]
    [DataRow("fail", 7)]
    [DataRow("throw", 128 + 6)]
    [DataRow("cancel", 128 + 6)]
    public async Task Process_EndsByItself(string what, int exitCode)
    {
        await using ServiceProcess process = await StartAsync(what);
        Assert.AreEqual(exitCode, await process.WaitForExitAsync());
        Assert.AreEqual(5, _store.Value);
    }

    [TestMethod]
    public async Task Process_EndsWhenSystemWantsIt()
    {
        await using ServiceProcess process = await StartAsync("wait");
        while (_store.Value != 5) await Task.Delay(10);
        await process.Process.PingAsync(default).WaitAsync(s_timeout);

        // An app offers nothing.
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => process.Connect<IStore>("test.store").ReadAsync().WaitAsync(s_timeout));
        Assert.AreEqual("The app 'test.app' offers no contract.", exception.Message);

        await process.Process.StopAsync(default).WaitAsync(s_timeout);
        Assert.AreEqual(0, await process.WaitForExitAsync());
        Assert.AreEqual(1000, _store.Value);
    }

    [TestMethod]
    public async Task Process_ThatWaitsWithTheToken_EndsNormally()
    {
        await using ServiceProcess process = await StartAsync("loop");
        await process.Process.StopAsync(default).WaitAsync(s_timeout);
        Assert.AreEqual(0, await process.WaitForExitAsync());
    }

    [TestMethod]
    public async Task ProcessThatHangs_AnswersAndEndsWithSystem()
    {
        await using ServiceProcess process = await StartAsync("hang");
        while (_store.Value != 5) await Task.Delay(10);

        // What the app does with its own threads is its own matter.
        await process.Process.PingAsync(default).WaitAsync(s_timeout);
        long start = Stopwatch.GetTimestamp();
        await process.CloseAsync();
        Assert.AreEqual(1, await process.WaitForExitAsync());
        Assert.IsLessThan(TimeSpan.FromSeconds(5), Stopwatch.GetElapsedTime(start));
    }

    [TestMethod]
    public async Task ProgramThatSystemDidNotStart_TellsWhy() =>
        StringAssert.StartsWith((await Assert.ThrowsExactlyAsync<InvalidOperationException>(MelodyClient.ConnectAsync)).Message, "This program is an app of Melody. It does not run on its own: System starts it on a machine.");

    private async Task<ServiceProcess> StartAsync(string what)
    {
        LinuxOnly.Require();
        var process = new ServiceProcess(typeof(AppTests).Assembly.Location, $"{AppProgram.Variable}={what}");
        process.Provide<IStore>("test.store", _store);
        await process.StartAsync("test.app", process.Contracts);
        return process;
    }
}
