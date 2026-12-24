// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text.RegularExpressions;
using Clock.Contracts;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;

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
        using var disk = await VmDisk.CreatePreparedAsync();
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

        // One of them may read the settings and ask for a change, and the other one has no right to them at all.
        Assert.AreEqual("allowed", await probe.TryAsync("read-settings", "melody.network"));
        Assert.AreEqual($"refused: {JsonRpcErrorCodes.Denied}: melody.settings/change", await probe.TryAsync("reset-setting", "melody.network nameServers"));
        foreach ((string action, string argument) in ((string, string)[])[("open", "melody.settings 1"), ("read-settings", "melody.network"), ("reset-setting", "melody.network nameServers")])
            Assert.StartsWith($"refused: {JsonRpcErrorCodes.Denied}: test.granted may not open this contract.", await granted.TryAsync(action, argument), $"{action} {argument}");

        // The figure of the plan: a service is ready soon after its start, also with the load of a boot.
        BootTrace trace = await services.GetBootTraceAsync();
        foreach (ServiceTrace service in trace.Services) TestContext.WriteLine($"{service.Service}: {service.Reason} by {service.RequestedBy}, requested {service.Requested / 1000.0:0.0} ms, started {service.Started / 1000.0:0.0} ms, ready {service.Ready / 1000.0:0.0} ms");
    }

    [TestMethod]
    public async Task A_crash_restarts_the_service()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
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

        // Only the first one was a crash. The third one has told System the exception itself, and the kernel has killed the last one.
        ICrash crashes = vm.Open<ICrash>();
        await WaitForCrashesAsync(crashes, static all => all is [{ Component: "test.probe", Signal: "SIGABRT", Method: not null }]);

        // A start by hand forgets the failures. A fifth one within a minute would be the last.
        await services.RestartAsync("test.probe");
        processId = (await probe.GetProcessAsync()).ProcessId;
        var clock = Stopwatch.StartNew();
        await probe.FailAsync("hang");
        await WaitForAnotherProcessAsync(probe, processId);
        TestContext.WriteLine($"The service that hung was replaced after {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.Contains("It has not answered for 15 seconds.", (await services.ExplainAsync("test.probe")).LastFailure!);
        CrashInfo hang = (await WaitForCrashesAsync(crashes, static all => all.Length == 2))[0];
        Assert.AreEqual(("test.probe", "SIGABRT"), (hang.Component, hang.Signal));
        Assert.Contains($"test.probe", await vm.LogsAsync(warningsOnly: true));
        Assert.IsLessThan(35, clock.Elapsed.TotalSeconds);
    }

    [TestMethod]
    public async Task A_crash_shows_both_stacks()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk);
        IProbe probe = vm.Open<IProbe>();
        ICrash crashes = vm.Open<ICrash>();

        // .NET writes the C# stacks, and then the kernel the dump. Both are one report.
        int processId = (await probe.GetProcessAsync()).ProcessId;
        await probe.FailAsync("throw-on-thread");
        CrashInfo crash = (await WaitForCrashesAsync(crashes, static all => all is [{ Method: not null }])).Single();
        Assert.AreEqual(("test.probe", processId, "SIGABRT", "System.InvalidOperationException"), (crash.Component, crash.ProcessId, crash.Signal, crash.Exception));
        Assert.Contains("ThrowOnThread", crash.Method!);
        string text = await ReadReportAsync(crashes, crash);
        Assert.StartsWith(".NET crash report\n", text);
        foreach (string part in (string[])["ThrowOnThread", "\nMelody crash report\n", "\nregisters (", "\nmapped files\n", "/libcoreclr.so"]) Assert.Contains(part, text);

        // In native code the reporter of .NET crashes itself on x64, so there is only the dump. On Arm it works.
        bool hasReport = VmRun.Architecture == TargetArchitecture.Arm64;
        processId = (await probe.GetProcessAsync()).ProcessId;
        await probe.FailAsync("crash-native");
        crash = (await WaitForCrashesAsync(crashes, all => all.Length == 2 && (!hasReport || all[0].Method is not null)))[0];
        Assert.AreEqual(("test.probe", processId, "SIGSEGV", null), (crash.Component, crash.ProcessId, crash.Signal, crash.Exception));
        text = await ReadReportAsync(crashes, crash);
        Assert.StartsWith(hasReport ? ".NET crash report\n" : "Melody crash report\n", text);
        Assert.Contains("Melody crash report\n", text);
        foreach (string part in (string[])["\nregisters (", "\nmapped files\n", "/libcoreclr.so"]) Assert.Contains(part, text);

        // A service that starts a thread as usual has only the second place of the exception in its report. The log has the first one.
        Assert.Contains("ThrowOnThread", await vm.LogsAsync());
    }

    [TestMethod]
    public async Task A_new_device_gets_its_rights()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(new VmOptions { Disk = disk, HasUsb = true });
        IDevices devices = vm.Open<IDevices>();
        await AssertHasNoUsbMouseAsync(devices);
        await vm.AddUsbDeviceAsync("usb-mouse");
        await AssertHasUsbMouseAsync(vm);
    }

    [TestMethod]
    public async Task Crash_and_device_services_can_restart()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        // The end of the services comes 6 seconds after everything works, so all that the test needs then is ready.
        await using var vm = await StartAsync(new VmOptions { Disk = disk, HasUsb = true, KernelArguments = ["melody.test_crash=services", "melody.confirm_sec=5"] });
        IServices services = vm.Open<IServices>();
        IProbe probe = vm.Open<IProbe>();
        await AssertHasNoUsbMouseAsync(vm.Open<IDevices>());
        int processId = (await probe.GetProcessAsync()).ProcessId;

        await vm.Console.WaitForAsync("Killing the log, crash and devices services");
        await Task.WhenAll(probe.FailAsync("throw-on-thread"), vm.AddUsbDeviceAsync("usb-mouse"));
        CrashInfo[] crashes = await WaitForCrashesAsync(vm.Open<ICrash>(), static all => all is [{ Exception: not null }]);
        Assert.AreEqual(("test.probe", processId, "SIGABRT"), (crashes[0].Component, crashes[0].ProcessId, crashes[0].Signal));
        await AssertHasUsbMouseAsync(vm);
        foreach (string service in (string[])["melody.crash", "melody.devices", "melody.log"]) Assert.AreEqual(1, (await services.ExplainAsync(service)).Status.Restarts, service);
    }

    [TestMethod]
    public async Task System_survives_what_a_service_sends()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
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

    /// <summary>
    /// The clock has 64 MiB of memory, as the services with the least of it, and gives a client 96 connections. The other contract is one of System, which gives it 128. The client also asks for the largest
    /// buffers that the kernel allows.
    /// </summary>
    [TestMethod]
    public async Task A_client_that_reads_no_answer_ends_nobody()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk, "melody.test_crash=service-signals");
        IServices services = vm.Open<IServices>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        IClock clock = vm.Open<IClock>();
        await clock.GetStateAsync();
        int processId = (await granted.GetProcessAsync()).ProcessId;

        foreach ((string service, string method) in ((string, string)[])[("sample.clock", "sample.clock 1 getState 96"), ("melody.system", "melody.services 1 list 128")])
        {
            string result = await granted.TryAsync("never-read", method);
            Assert.StartsWith("allowed: ", result, method);
            Assert.EndsWith(" 212992 bytes in the socket of an answer", result, "The default of the kernel");

            // Now the answers of all these connections wait. The others go on.
            var time = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
            {
                await clock.GetStateAsync();
                await services.ListAsync();
            }
            time.Stop();
            await SendSignalAsync(vm, service, "usage");
            Match usage = await vm.Console.WaitForAsync(new Regex($@"{Regex.Escape(service)} has used: .* at most (?<peak>[\d.]+) MiB in its group"));
            TestContext.WriteLine($"{method}: {result}. 20 calls of another client to each of both took {time.ElapsedMilliseconds} ms. {service} had at most {usage.Groups["peak"].Value} MiB.");
        }

        Assert.AreEqual(processId, (await granted.GetProcessAsync()).ProcessId);
        foreach (ServiceStatus service in await services.ListAsync()) Assert.AreEqual(0, service.Restarts, service.Id);
        Assert.DoesNotContain("exited unexpectedly", vm.Console.Text);
        Assert.DoesNotContain("Spawned Stage 2 generation", vm.Console.Text[(vm.Console.Text.IndexOf("Confirmed active generation", StringComparison.Ordinal))..]);
    }

    [TestMethod]
    public async Task No_message_is_lost_when_the_log_service_crashes()
    {
        const int batch = 250, total = 10_000, afterwards = 2_000;
        using var disk = await VmDisk.CreatePreparedAsync();
        // The crash comes 6 seconds after everything works, so the first messages are certainly before it.
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk, KernelArguments = ["melody.test_crash=services", "melody.confirm_sec=5"] });
        await vm.Console.WaitForAsync("melody.devlink is ready");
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
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await StartAsync(disk))
        {
            await vm.Open<IProbe>().LogAsync("Before the end", 1, 1);
            var clock = Stopwatch.StartNew();
            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(10));
            TestContext.WriteLine($"The machine was off after {clock.Elapsed.TotalSeconds:0.0} s.");
        }

        // Without a display, it is the same.
        await using var again = await StartAsync(disk, "melody.target=headless");
        await foreach (LogBoot boot in again.Open<ILog>().ListBootsAsync())
        {
            if (boot.Boot == -1) Assert.IsNotNull(boot.Ended);
        }
        string log = await again.LogsAsync(-1);
        Assert.Contains("ended normally", log);
        foreach (string text in (string[])["Before the end 1", "Somebody asks the machine to switch off.", "All services stop."]) Assert.Contains(text, log);
        Assert.DoesNotContain("is killed", log);
        Assert.IsFalse((await again.Open<IServices>().GetBootTraceAsync()).Services.Any(static service => service.Service == "melody.display"));
        await again.PressPowerButtonAsync();
        await again.WaitForPowerOffAsync(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public async Task A_bad_required_service_brings_back_the_other_copy()
    {
        using var disk = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk });
        await vm.Console.WaitForAsync("Confirmed active generation");
        Task update = vm.UpdateAsync(await VmImage.WithTestServices, "melody.target=broken");

        await vm.Console.WaitForAsync("Copy B of the system is on trial.");
        await vm.Console.WaitForAsync("Copy A of the system runs.");
        await vm.Console.WaitForAsync("Confirmed active generation");
        string log = await vm.LogsAsync(-1);
        Assert.Contains("System ends, because the target needs test.failing: ", log);
        Assert.Contains("This service never starts.", log);
        Assert.Contains("did not pass its trial", await vm.LogsAsync());
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => update)).Message, "The copy B does not work");
    }

    [TestMethod]
    public async Task A_System_that_hangs_is_replaced()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await StartAsync(disk, "melody.test_crash=system-freeze");
        await vm.Console.WaitForAsync("has said nothing for 30 s.");
        await vm.Console.WaitForAsync("Confirmed active generation");

        // The services of the first System have ended with it, and the log goes on.
        Assert.AreEqual(ServiceState.Ready, (await vm.Open<IServices>().ListAsync()).Single(static service => service.Id == "sample.clock").State);
        string log = await vm.LogsAsync();
        Assert.Contains("Freezing Stage 2 as melody.test_crash=system-freeze asks.", log);
        Assert.Contains("SIGABRT", log);

        // System draws nothing, so it has loaded no driver.
        ICrash crashes = vm.Open<ICrash>();
        string report = await RetryAsync("the dump of System", async _ =>
        {
            string text = await ReadReportAsync(crashes, (await crashes.ListAsync()).Single(static crash => crash.Component == "melody.system"));
            return (text.Contains("\nmapped files\n"), text);
        });
        Assert.Contains("/libcoreclr.so", report);
        foreach (string library in (string[])["libvulkan", "libdrm", "libLLVM"]) Assert.DoesNotContain(library, report);
    }

    private static Task<MelodyVm> StartAsync(VmDisk disk, params string[] arguments) => StartAsync(new VmOptions { Disk = disk, KernelArguments = arguments });

    private static async Task<MelodyVm> StartAsync(VmOptions options)
    {
        MelodyVm vm = await MelodyVm.StartAsync(options with { Image = await VmImage.WithTestServices });
        await vm.Console.WaitForAsync("Confirmed active generation");
        return vm;
    }

    private async Task AssertHasNoUsbMouseAsync(IDevices devices)
    {
        await foreach (DeviceEntry[] input in devices.WatchAsync("input", TestContext.CancellationToken))
        {
            Assert.IsFalse(Array.Exists(input, IsUsbMouse), string.Join('\n', input.AsEnumerable()));
            Assert.IsNotEmpty(input, "The keyboard of the machine.");
            return;
        }
        Assert.Fail("There was no answer.");
    }

    // System has not started the services of this machine as root, so only the group of the file lets one of them in.
    private async Task AssertHasUsbMouseAsync(MelodyVm vm)
    {
        DeviceEntry mouse = await RetryAsync("the mouse", async cancellationToken =>
        {
            await foreach (DeviceEntry[] input in vm.Open<IDevices>().WatchAsync("input", cancellationToken))
            {
                if (Array.Find(input, IsUsbMouse) is { } found) return (true, found);
            }
            return (false, null!);
        });
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        Assert.AreEqual($"allowed: user 0, group {SystemDeviceGroups.Input}, mode 660", await granted.TryAsync("stat", $"/dev/{mouse.File}"));
        Assert.StartsWith("refused: ", await vm.Open<IProbe>().TryAsync("stat", $"/dev/{mouse.File}"));
    }

    // The machine also has a mouse with a PS/2 plug.
    private static bool IsUsbMouse(DeviceEntry device) => device.File?.StartsWith("input/event", StringComparison.Ordinal) == true && device.Path.Contains("/usb", StringComparison.Ordinal);

    // The connection ends with the process, so the first answer can still come from the old one, or be an error.
    private Task<int> WaitForAnotherProcessAsync(IProbe probe, int processId) => RetryAsync($"another process than {processId}", async cancellationToken =>
    {
        int current = (await probe.GetProcessAsync(cancellationToken)).ProcessId;
        return (current != processId, current);
    });
}
