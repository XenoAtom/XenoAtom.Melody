// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using Clock.Contracts;
using Clock.Tests;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A service in a process of its own, started as System does it.</summary>
[TestClass]
[DoNotParallelize] // The time of the start is measured.
public sealed class MelodyHostTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task Clock_RunsInItsProcess()
    {
        LinuxOnly.Require();
        var network = new FakeNetwork();
        await using var process = new ServiceProcess(Path.Combine(AppContext.BaseDirectory, "clock", "Clock.Service.dll"));
        process.Provide<ISampleNetwork>("sample.network", network);
        await process.StartAsync("sample.clock", ["sample.network"]);
        IClock clock = process.Connect<IClock>("sample.clock");
        Assert.IsFalse((await clock.GetStateAsync().WaitAsync(s_timeout)).IsSynchronized);

        await using (IAsyncEnumerator<ClockState> states = clock.WatchStateAsync().GetAsyncEnumerator())
        {
            Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            network.GoOnline();
            Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            Assert.IsTrue(states.Current.IsSynchronized);
        }

        // The same process also offers the second version of its contract.
        Assert.AreEqual("network", (await process.Connect<IClock2>("sample.clock").GetStateAsync().WaitAsync(s_timeout)).Source);

        await process.Process.StopAsync(default).WaitAsync(s_timeout);
        Assert.AreEqual(0, await process.WaitForExitAsync());
    }

    [TestMethod]
    public async Task Start_IsMeasured()
    {
        LinuxOnly.Require();
        foreach (bool isDevelopment in new[] { false, true })
        {
            var starts = new List<double>();
            var calls = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                long start = Stopwatch.GetTimestamp();
                await using var process = new ServiceProcess(Path.Combine(AppContext.BaseDirectory, "clock", "Clock.Service.dll"));
                process.Provide<ISampleNetwork>("sample.network", new FakeNetwork());
                await process.StartAsync("sample.clock", ["sample.network"], isDevelopment);
                starts.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);

                start = Stopwatch.GetTimestamp();
                await process.Connect<IClock>("sample.clock").GetStateAsync().WaitAsync(s_timeout);
                calls.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            TestContext.WriteLine($"{(isDevelopment ? "With" : "Without")} tracing, the clock was ready after {Describe(starts)}, and its first call took {Describe(calls)}.");
        }

        static string Describe(List<double> times)
        {
            times.Sort();
            return $"{times[times.Count / 2]:0.0} ms ({times[0]:0.0} to {times[^1]:0.0} ms)";
        }
    }

    [TestMethod]
    public async Task ProgramOfAService_HasNoneOfItsConnections()
    {
        LinuxOnly.Require();
        await using ServiceProcess process = await StartCounterAsync();
        string descriptors = await process.Connect<ICounter>("test.counter", maxAttachments: 1).DoAsync("program").WaitAsync(s_timeout);
        StringAssert.Contains(descriptors, " 1 -> pipe:");
        Assert.IsFalse(descriptors.Contains("socket:", StringComparison.Ordinal) || descriptors.Contains("anon_inode:", StringComparison.Ordinal), descriptors);
    }

    [TestMethod]
    public async Task SystemThatEnds_EndsAServiceThatHangs()
    {
        LinuxOnly.Require();
        await using ServiceProcess process = await StartCounterAsync();
        ICounter counter = process.Connect<ICounter>("test.counter", maxAttachments: 1);
        await counter.DoAsync("thread").WaitAsync(s_timeout);
        Task<string> hangs = counter.DoAsync("hang");
        // The call and the pings come over two connections, so the service can answer some pings before it hangs.
        long start = Stopwatch.GetTimestamp();
        while (await AnswersAsync(process.Process)) Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));

        start = Stopwatch.GetTimestamp();
        await process.CloseAsync();
        Assert.AreEqual(1, await process.WaitForExitAsync());
        Assert.IsLessThan(TimeSpan.FromSeconds(5), Stopwatch.GetElapsedTime(start));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => hangs.WaitAsync(s_timeout));

        static async Task<bool> AnswersAsync(IMelodyProcess process)
        {
            try
            {
                await process.PingAsync(default).WaitAsync(TimeSpan.FromMilliseconds(300));
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    [TestMethod]
    public async Task ServiceThatFails_TellsWhyAndEndsWithAnExitCode()
    {
        LinuxOnly.Require();
        await using ServiceProcess process = await StartCounterAsync();
        await process.Connect<ICounter>("test.counter", maxAttachments: 1).DoAsync("void").WaitAsync(s_timeout);
        Assert.AreEqual(1, await process.WaitForExitAsync());
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => process.Completion.WaitAsync(s_timeout));
        Assert.AreEqual(ServiceErrorCodes.Failed, exception.Code);
        Assert.AreEqual("async void", exception.Message);
    }

    [TestMethod]
    public async Task ServiceThatCannotStart_EndsWithAnExitCode()
    {
        LinuxOnly.Require();
        await using var process = new ServiceProcess(typeof(MelodyHostTests).Assembly.Location);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => process.StartAsync("test.counter", []));
        Assert.AreEqual(ServiceErrorCodes.StartFailed, exception.Code);
        Assert.AreEqual("The service 'test.counter' cannot open test.store. Either IStore is not a parameter of its constructor, or no service of this machine offers it.", exception.Message);
        Assert.AreEqual(1, await process.WaitForExitAsync());
    }

    [TestMethod]
    public async Task ProgramThatSystemDidNotStart_TellsHowToTryIt()
    {
        var start = new ProcessStartInfo(ServiceProcess.DotNetPath, [typeof(MelodyHostTests).Assembly.Location]) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        using var process = System.Diagnostics.Process.Start(start)!;
        string error = await process.StandardError.ReadToEndAsync(TestContext.CancellationToken);
        await process.WaitForExitAsync(TestContext.CancellationToken);
        Assert.AreEqual(2, process.ExitCode);
        StringAssert.StartsWith(error, "This is the service 'test.counter' of Melody. It does not run on its own: System starts it on a machine.");
    }

    private static async Task<ServiceProcess> StartCounterAsync()
    {
        var process = new ServiceProcess(typeof(MelodyHostTests).Assembly.Location);
        process.Provide<IStore>("test.store", new FakeStore());
        await process.StartAsync("test.counter", ["test.store"]);
        return process;
    }
}
