// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Where the machine ends when it cannot use its disk, when the normal system does not work, and when nothing works.
/// </summary>
[TestClass]
public sealed partial class RescueTests : VmTest
{
    [TestMethod]
    public async Task A_disk_with_data_is_never_touched()
    {
        using var disk = VmDisk.CreateBlank();
        using (var file = new FileStream(disk.Path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            file.Position = file.Length / 2 + 4321;
            file.WriteByte(1);
        }
        string before = await HashAsync(disk), name;

        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, IsLongTest = true }))
        {
            name = (await vm.Console.WaitForAsync(SetupOfDisk())).Groups[1].Value;
            await vm.Console.WaitForAsync($"The disk '{name}' is not ready: ");
            await vm.Console.WaitForAsync($"start with melody.install={name} melody.install_force=1.");

            // It is not a matter of who asks.
            IStorage storage = vm.Open<IStorage>();
            var refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () =>
            {
                await foreach (PrepareProgress _ in storage.PrepareDiskAsync(name, new PrepareOptions(EraseExisting: false)))
                {
                }
            });
            Assert.AreEqual(StorageErrorCodes.DiskProtected, refusal.Code, refusal.Message);
            Assert.AreEqual(DiskContent.Other, (await storage.ListDisksAsync()).Single(info => info.Path == name).Content);
        }
        Assert.AreEqual(before, await HashAsync(disk), "Something was written to the disk.");

        // Only the person who names the disk can allow it.
        await using var again = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = [$"melody.install={name}", "melody.install_force=1"], IsLongTest = true });
        await again.Console.WaitForAsync("Its data is lost, as melody.install_force=1 asks");
        await again.Console.WaitForAsync("Confirmed active generation");
    }

    [TestMethod]
    public async Task A_broken_system_ends_in_rescue_mode()
    {
        using var disk = VmDisk.CreateBlank();
        CrashInfo[] first;
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-start-normal"], IsLongTest = true }))
        {
            await WaitForRescueModeAsync(vm);

            // System crashed before any service ran, so only files kept these crashes.
            ICrash crashes = vm.Open<ICrash>();
            first = await WaitForCrashesAsync(crashes, static all => all.Length == 3 && all.All(static crash => crash.Method is not null));
            foreach (CrashInfo crash in first)
            {
                Assert.AreEqual(("melody.system", "SIGABRT"), (crash.Component, crash.Signal));
                Assert.Contains("SystemTestCrash", crash.Method!);
                Assert.Contains("\nMelody crash report\n", await ReadReportAsync(crashes, crash));
            }
            List<LogEntry> log = await ReadAsync(vm.Open<ILog>(), new LogQuery());
            Assert.HasCount(3, log.Where(static entry => entry.Text.Contains("Crashing Stage 2 as melody.test_crash=system-start-normal asks", StringComparison.Ordinal)));

            // A PC can connect.
            await RetryAsync("the address", async cancellationToken =>
            {
                NetworkState network = await vm.Open<INetwork>().GetStateAsync(cancellationToken);
                return (network.Cards.Any(static card => card.Addresses.Contains("10.0.2.15/24")), network);
            });
            CrashInfo[] fromPC = await WaitForCrashesAsync(vm.Device.Open<ICrash>(), static all => all.Length == 3);
            Assert.AreSequenceEqual(first.Select(static crash => crash.Id), fromPC.Select(static crash => crash.Id));
            Assert.IsNotEmpty(await ReadAsync(vm.Device.Open<ILog>(), new LogQuery()));
            var refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.DeployAsync(BuiltService.GetOutput("XenoAtom.Melody.ProbeService"), cancellationToken: TestContext.CancellationToken));
            Assert.Contains("Nothing can be deployed in the rescue mode", refusal.Message);
            TestContext.WriteLine(refusal.Message);

            await vm.Open<IServices>().StartGenerationAsync(null);
            await vm.Console.WaitForAsync("asks for the normal system.");
            await WaitForRescueModeAsync(vm);
            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
        }

        // Somebody has seen what was wrong, so the failures do not count any more.
        await using var again = await MelodyVm.StartAsync(new() { Disk = disk, IsLongTest = true });
        await again.Console.WaitForAsync("Confirmed active generation");
        Assert.DoesNotContain("Starting the rescue mode", again.Console.Text);

        // The service keeps five reports of a component, and the three crashes after the first ones are all there.
        CrashInfo[] kept = await WaitForCrashesAsync(again.Open<ICrash>(), static crashes => crashes.Length == 5);
        Assert.AreEqual(3, kept.Count(crash => !Array.Exists(first, other => other.Id == crash.Id)));
    }

    [TestMethod]
    public async Task A_broken_rescue_ends_in_the_console()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-start"] }))
        {
            for (var attempt = 1; attempt <= 3; attempt++) await vm.Console.WaitForAsync("exited before readiness");
            await vm.Console.WaitForAsync("Starting the rescue mode: ");
            for (var attempt = 1; attempt <= 3; attempt++) await vm.Console.WaitForAsync("exited before readiness");
            await vm.Console.WaitForAsync(VmConsole.Prompt);
            Assert.MatchesRegex(@"Confirmed generation: \S+ \(failures=3\)", await vm.Console.RunAsync("status"));
            Assert.Contains("has failed 3 times in a row in the rescue mode", await vm.Console.RunAsync("log"));

            // Sent at once, like a pasted line, and much longer than the 16 bytes that the serial port keeps. The answer has what PID 1 has read, and a message of the log can only split the echo.
            var line = string.Concat(Enumerable.Range(0, 250).Select(static number => $"{number:d4}"));
            Assert.Contains($"There is no command '{line}'.", await vm.Console.RunAsync(line));
            await vm.Console.LeaveAsync("poweroff");
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
        }

        await using var again = await MelodyVm.StartAsync(new() { Disk = disk });
        await again.Console.WaitForAsync("Confirmed active generation");
        Assert.DoesNotContain("Starting the rescue mode", again.Console.Text);
    }

    // The firmware of an x64 machine keeps nothing with this start, so only the disk knows how the boots before have ended. That of an Arm machine also keeps the log of a panic.
    [TestMethod]
    [DataRow("melody.test_crash=hang melody.watchdog_sec=5", "Stopping PID 1 as melody.test_crash=hang asks.")]
    [DataRow("melody.test_crash=managed panic=1", "Kernel panic - not syncing: Attempted to kill init!")]
    public async Task A_machine_that_never_starts_does_not_restart_for_ever(string arguments, string end)
    {
        var reason = VmRun.Architecture == TargetArchitecture.Arm64 && end.StartsWith("Kernel panic", StringComparison.Ordinal) ? "ended with a kernel panic" : "ended before the system worked";
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = arguments.Split(' '), ExpectPanic = true, IsLongTest = true });
        for (var boot = 1; boot <= 4; boot++)
        {
            if (boot == 4) await vm.Console.WaitForAsync($"Starting the rescue mode: The last 3 boots {reason}");
            await vm.Console.WaitForAsync(end);
        }

        await vm.Console.WaitForAsync($"Opening the console of PID 1: The last 4 boots {reason}");
        await vm.Console.WaitForAsync(VmConsole.Prompt);
        await vm.Console.LeaveAsync("poweroff");
        await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
    }

    [TestMethod]
    [DataRow("melody.os=/dev/none", 0, "The system root is not available")]
    [DataRow("melody.test_crash=kernel-start panic=1", 4, "The last 4 boots ended with a kernel panic.")]
    public async Task The_console_works_on_a_PC_with_a_USB_keyboard(string argument, int panics, string reason)
    {
        using var disk = await VmDisk.FromImageAsync();
        string[] arguments = [VmRun.Architecture == TargetArchitecture.X64 ? "console=ttyS0" : "console=ttyAMA0", "console=tty0", "loglevel=7", argument]; // The last console is that of PID 1. The kernel writes its log to both.
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, VgaCard = "VGA", HasUsb = true, KernelArguments = arguments, ExpectPanic = panics > 0, IsLongTest = panics > 0 });
        for (var panic = 1; panic <= panics; panic++)
        {
            if (panic == 4) await vm.Console.WaitForAsync("Starting the rescue mode: The last 3 boots ended with a kernel panic.");
            await vm.Console.WaitForAsync("Kernel panic - not syncing: sysrq triggered crash");
        }

        await vm.Console.WaitForAsync($"Opening the console of PID 1: {reason}");
        await vm.AddUsbDeviceAsync("usb-kbd");
        await vm.Console.WaitForAsync("USB HID v1.11 Keyboard [QEMU QEMU USB Keyboard]"); // Its driver has it, so no key is lost.

        VmScreenshot before = await vm.ScreenshotAsync();
        Assert.IsGreaterThan(1, before.ColorCount, "The screen shows nothing.");
        await vm.TypeAsync("help");
        await Task.Delay(500, TestContext.CancellationToken);
        VmScreenshot after = await vm.ScreenshotAsync();
        Assert.IsFalse(File.ReadAllBytes(before.Path).SequenceEqual(File.ReadAllBytes(after.Path)), "The screen does not show the answer.");
        await vm.TypeAsync("poweroff");
        await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task WaitForRescueModeAsync(MelodyVm vm)
    {
        for (var attempt = 1; attempt <= 3; attempt++) await vm.Console.WaitForAsync("exited before readiness");
        await vm.Console.WaitForAsync("Starting the rescue mode: ");
        await vm.Console.WaitForAsync("MELODY OS - RESCUE MODE");
    }

    private async Task<string> HashAsync(VmDisk disk)
    {
        using var file = File.OpenRead(disk.Path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, TestContext.CancellationToken));
    }

    [GeneratedRegex("Starting the setup mode, because '([^']+)' has no file system of Melody")]
    private static partial Regex SetupOfDisk();
}
