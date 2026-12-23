// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The services of the test image, called from the PC: what they may do, and what happens when they or System fail.
/// </summary>
[TestClass]
public sealed class ServiceTests : VmTest
{
    [TestMethod]
    public async Task A_service_gets_only_what_was_granted()
    {
        using var disk = VmDisk.CreateBlank();
        await using var vm = await StartAsync(disk);
        IServices services = vm.Open<IServices>();
        IProbe probe = vm.Open<IProbe>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();

        // The log is a service like the others.
        await probe.LogAsync("A message of the probe", 1, 1);
        List<LogEntry> entries = await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: "test.probe"));
        LogEntry entry = entries.Single(static entry => entry.Text == "A message of the probe 1");
        ProbeProcess process = await probe.GetProcessAsync();
        Assert.AreEqual(process.ProcessId, entry.ProcessId);
        ServiceStatus log = (await services.ListAsync()).Single(static service => service.Id == "melody.log");
        Assert.AreEqual(ServiceState.Ready, log.State);
        Assert.AreEqual(0, log.Restarts);

        Assert.Contains("Uid:\t992\t992\t992\t992", process.Status);
        Assert.Contains("CapEff:\t0000000000000000", process.Status);
        Assert.Contains("Uid:\t993\t993\t993\t993", (await granted.GetProcessAsync()).Status);

        // Each of them is allowed with the grant, so the refusal is not only a mistake of the probe.
        (string Action, string Argument)[] actions = [("list", "/dev/input"), ("bind-tcp", "8080"), ("set-clock", ""), ("open", "melody.services 1")];
        foreach ((string action, string argument) in actions)
        {
            Assert.StartsWith("refused: ", await probe.TryAsync(action, argument), $"{action} {argument}");
            Assert.AreEqual("allowed", await granted.TryAsync(action, argument), $"{action} {argument}");
        }
        Assert.AreEqual("allowed", await granted.TryAsync("create", "{state}/file"));
        CollectionAssert.Contains(await granted.ListServicesAsync(), "test.granted");

        // Nobody has granted these.
        foreach ((string action, string argument) in ((string, string)[])[("list", "/melody/state/melody.log"), ("list", "/melody/state/test.granted"), ("list", "/melody/bin"), ("write", "/melody/file"), ("raw-socket", "")])
        {
            Assert.StartsWith("refused: ", await probe.TryAsync(action, argument), $"{action} {argument}");
            if (argument != "/melody/state/test.granted") Assert.StartsWith("refused: ", await granted.TryAsync(action, argument), $"{action} {argument}");
        }
        Assert.StartsWith("refused: ", await probe.TryAsync("connect", "10.0.2.2:53"));
        Assert.StartsWith("refused: ", await granted.TryAsync("bind-tcp", "8081"));
        Assert.AreEqual($"refused: {JsonRpcErrorCodes.Denied}: melody.services/control", await granted.TryAsync("stop-service", "test.probe"));

        // The figure of the plan: a service is ready soon after its start, also with the load of a boot.
        BootTrace trace = await services.GetBootTraceAsync();
        foreach (ServiceTrace service in trace.Services) TestContext.WriteLine($"{service.Service}: {service.Reason} by {service.RequestedBy}, requested {service.Requested / 1000.0:0.0} ms, started {service.Started / 1000.0:0.0} ms, ready {service.Ready / 1000.0:0.0} ms");
    }

    [TestMethod]
    public async Task A_crash_restarts_the_service()
    {
        using var disk = VmDisk.CreateBlank();
        await using var vm = await StartAsync(disk);
        IServices services = vm.Open<IServices>();
        IProbe probe = vm.Open<IProbe>();
        int processId = (await probe.GetProcessAsync()).ProcessId;

        foreach ((string how, string reason) in ((string, string)[])[("crash", "SIGABRT"), ("exit", "exit code 0"), ("throw", "The probe was asked to throw."), ("memory", "memory limit")])
        {
            await probe.FailAsync(how);

            // The same client goes on.
            processId = await WaitForAnotherProcessAsync(probe, processId);
            Assert.Contains(reason, (await services.ExplainAsync("test.probe")).LastFailure!, how);
        }

        // A start by hand forgets the failures. A fifth one within a minute would be the last.
        await services.RestartAsync("test.probe");
        processId = (await probe.GetProcessAsync()).ProcessId;
        var clock = Stopwatch.StartNew();
        await probe.FailAsync("hang");
        await WaitForAnotherProcessAsync(probe, processId);
        TestContext.WriteLine($"The service that hung was replaced after {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Contains("It has not answered for 15 seconds.", (await services.ExplainAsync("test.probe")).LastFailure!);
        Assert.Contains($"test.probe", await vm.LogsAsync(warningsOnly: true));
        Assert.IsLessThan(35, clock.Elapsed.TotalSeconds);
    }

    [TestMethod]
    public async Task System_survives_what_a_service_sends()
    {
        using var disk = VmDisk.CreateBlank();
        await using var vm = await StartAsync(disk);
        IServices services = vm.Open<IServices>();
        IProbe probe = vm.Open<IProbe>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        int other = (await granted.GetProcessAsync()).ProcessId;

        foreach (string how in (string[])["nonsense", "wrong-descriptor", "descriptors", "flood"])
        {
            await services.RestartAsync("test.probe");
            await probe.FailAsync(how);

            // Another service and the one that did it still answer.
            Assert.AreEqual("allowed", await granted.TryAsync("open", "melody.services 1"), how);
            await probe.GetProcessAsync();
            TestContext.WriteLine($"{how}: {(await services.ExplainAsync("test.probe")).LastFailure ?? "no failure"}");
        }
        Assert.AreEqual(other, (await granted.GetProcessAsync()).ProcessId);
        Assert.DoesNotContain("exited unexpectedly", vm.Console.Text);
        Assert.DoesNotContain("Spawned Stage 2 generation", vm.Console.Text[(vm.Console.Text.IndexOf("Confirmed active generation", StringComparison.Ordinal))..]);
    }

    [TestMethod]
    public async Task No_message_is_lost_when_the_log_service_crashes()
    {
        const int batch = 250, total = 10_000, afterwards = 2_000;
        using var disk = VmDisk.CreateBlank();
        // The crash comes 6 seconds after everything works, so the first messages are certainly before it.
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, KernelArguments = ["melody.test_crash=log-service", "melody.confirm_sec=5"] });
        await vm.Console.WaitForAsync("A PC can call the services over the development port.");
        IServices services = vm.Open<IServices>();
        IProbe probe = vm.Open<IProbe>();
        ILog log = vm.Open<ILog>();
        Assert.AreEqual(0, await RetryAsync("the probe", async cancellationToken =>
        {
            await probe.GetProcessAsync(cancellationToken);
            return (true, await GetRestartsAsync(cancellationToken));
        }));

        var clock = Stopwatch.StartNew();
        int twice = 0;
        for (int first = 0; first < total; first += batch)
        {
            // Usually, it has come long before. On a slow PC, the last messages wait for it.
            if (first == total - afterwards) await RetryAsync("the crash of the log service", async cancellationToken => (await GetRestartsAsync(cancellationToken) == 1, 0));

            // A socket has space for about 2700 messages, and the log service is away for less than a second.
            await probe.LogAsync("Number", first, batch);
            List<LogEntry> entries = await ReadAsync(log, new LogQuery(Component: "test.probe", Count: 1000));
            int[] numbers = [.. entries.Where(static entry => entry.Text.StartsWith("Number ", StringComparison.Ordinal)).Select(static entry => int.Parse(entry.Text["Number ".Length..])).Where(number => number >= first)];
            twice += numbers.Length - numbers.Distinct().Count();
            CollectionAssert.AreEquivalent(Enumerable.Range(first, batch).ToArray(), numbers.Distinct().ToArray());
            TimeSpan rest = TimeSpan.FromMilliseconds(250) * (first / batch + 1) - clock.Elapsed;
            if (rest > TimeSpan.Zero) await Task.Delay(rest);
        }

        Assert.AreEqual(1, await GetRestartsAsync(TestContext.CancellationToken));
        TestContext.WriteLine($"{total} messages in {clock.Elapsed.TotalSeconds:0.0} s, {twice} of them twice.");

        async Task<int> GetRestartsAsync(CancellationToken cancellationToken) => (await services.ExplainAsync("melody.log", cancellationToken)).Status.Restarts;
    }

    [TestMethod]
    public async Task The_power_button_ends_everything()
    {
        using var disk = VmDisk.CreateBlank();
        await using (var vm = await StartAsync(disk))
        {
            await vm.Open<IProbe>().LogAsync("Before the end", 1, 1);
            var clock = Stopwatch.StartNew();
            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(10));
            TestContext.WriteLine($"The machine was off after {clock.Elapsed.TotalSeconds:0.0} s.");
        }

        await using var again = await StartAsync(disk);
        await foreach (LogBoot boot in again.Open<ILog>().ListBootsAsync())
        {
            if (boot.Boot == -1) Assert.IsNotNull(boot.Ended);
        }
        string log = await again.LogsAsync(-1);
        Assert.Contains("ended normally", log);
        foreach (string text in (string[])["Before the end 1", "The power button was pressed.", "All services stop."]) Assert.Contains(text, log);
        Assert.DoesNotContain("is killed", log);
    }

    [TestMethod]
    public async Task A_bad_required_service_brings_back_the_other_copy()
    {
        using var disk = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        using var source = await VmDisk.FromImageAsync(await VmImage.WithTestServices);
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source });
        await vm.Console.WaitForAsync("Confirmed active generation");
        var result = await vm.UpdateAsync("melody.target=broken");
        Assert.IsTrue(result.Succeeded, result.Message);

        await vm.Console.WaitForAsync("Copy B of the system is on trial.");
        await vm.Console.WaitForAsync("Copy A of the system runs.");
        await vm.Console.WaitForAsync("Confirmed active generation");
        string log = await vm.LogsAsync(-1);
        Assert.Contains("System ends, because the target needs test.failing: ", log);
        Assert.Contains("This service never starts.", log);
        Assert.Contains("did not pass its trial", await vm.LogsAsync());
    }

    [TestMethod]
    public async Task A_System_that_hangs_is_replaced()
    {
        using var disk = VmDisk.CreateBlank();
        await using var vm = await StartAsync(disk, "melody.test_crash=system-freeze");
        await vm.Console.WaitForAsync("has said nothing for 30 s.");
        await vm.Console.WaitForAsync("Confirmed active generation");

        // The services of the first System have ended with it, and the log goes on.
        Assert.AreEqual(ServiceState.Ready, (await vm.Open<IServices>().ListAsync()).Single(static service => service.Id == "sample.clock").State);
        string log = await vm.LogsAsync();
        Assert.Contains("Freezing Stage 2 as melody.test_crash=system-freeze asks.", log);
        Assert.Contains("SIGABRT", log);
    }

    private static async Task<MelodyVm> StartAsync(VmDisk disk, params string[] arguments)
    {
        MelodyVm vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, KernelArguments = arguments });
        await vm.Console.WaitForAsync("Confirmed active generation");
        return vm;
    }

    // The connection ends with the process, so the first answer can still come from the old one, or be an error.
    private Task<int> WaitForAnotherProcessAsync(IProbe probe, int processId) => RetryAsync($"another process than {processId}", async cancellationToken =>
    {
        int current = (await probe.GetProcessAsync(cancellationToken)).ProcessId;
        return (current != processId, current);
    });

    private Task<List<LogEntry>> ReadAsync(ILog log, LogQuery query) => RetryAsync("the messages", async cancellationToken =>
    {
        var entries = new List<LogEntry>();
        await foreach (LogEntry entry in log.QueryAsync(query, cancellationToken)) entries.Add(entry);
        return (true, entries);
    });

    // A service that crashes during the answer is unavailable, and the next call starts it.
    private async Task<T> RetryAsync<T>(string what, Func<CancellationToken, Task<(bool IsDone, T Value)>> attempt)
    {
        TimeSpan limit = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(limit);
        string last = "no answer";
        try
        {
            while (true)
            {
                try
                {
                    (bool isDone, T value) = await attempt(timeout.Token);
                    if (isDone) return value;
                    last = $"{value}";
                }
                catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded)
                {
                    last = exception.Message;
                }
                await Task.Delay(50, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!TestContext.CancellationToken.IsCancellationRequested)
        {
            throw new AssertFailedException($"Waited {limit.TotalSeconds:0} s for {what}. The last answer: {last}");
        }
    }
}
