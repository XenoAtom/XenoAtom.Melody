// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.RegularExpressions;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The start of Melody, and how it goes on after a power cut, a crash and a bad update.
/// </summary>
[TestClass]
public sealed partial class BootTests : VmTest
{
    private const string SettingWithSpaces = "melody.set=\"sample.clock:text=good morning\"";

    [TestMethod]
    public async Task The_first_boot_prepares_a_blank_disk()
    {
        using var disk = VmDisk.CreateBlank();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = [SettingWithSpaces] });

        await vm.Console.WaitForAsync("Starting the setup mode, because ");
        await vm.Console.WaitForAsync("The setup mode works.");
        await vm.Console.WaitForAsync("asks for the normal system.");
        var generation = (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value;

        if ((await VmImage.Default).GenerationId is { } built) Assert.AreEqual(built, generation);
        var state = await vm.InspectAsync();
        Assert.AreEqual(generation, state.Generation);
        await RetryAsync("a picture on the screen", async _ =>
        {
            VmScreenshot screenshot = await vm.ScreenshotAsync();
            return (screenshot.ColorCount > 1, screenshot);
        });
        AssertNameAndSetting(await vm.LogsAsync());

        await vm.ResetAsync();
        Assert.AreEqual(generation, (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value);
        Assert.HasCount(2, vm.Console.Text.Split("Starting the setup mode"), "The second boot does not need it.");
    }

    [TestMethod]
    public async Task Starts_from_its_own_disk()
    {
        using var disk = await VmDisk.FromImageAsync();
        using var other = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = other, KernelArguments = ["melody.grace_sec=50", SettingWithSpaces] });

        // The data partition is blank, and formatted beside the copy that runs. The disk with another version of Melody changes nothing.
        await vm.Console.WaitForAsync("Starting the setup mode, because ");
        await vm.Console.WaitForAsync("Copy A of the system runs.");
        var generation = (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value;

        if ((await VmImage.Default).GenerationId is { } built) Assert.AreEqual(built, generation);
        var log = await vm.LogsAsync();
        Assert.Contains($"melody.grace_sec=50 {SettingWithSpaces} melody.esp=", log);
        AssertNameAndSetting(log);
        DiskInfo[] disks = await vm.Open<IStorage>().ListDisksAsync();
        Assert.AreEqual(DiskContent.Melody, disks.Single(static info => info.IsBootDisk).Content);

        await vm.ResetAsync();
        await vm.Console.WaitForAsync(ConfirmedGeneration());
        Assert.HasCount(2, vm.Console.Text.Split("Starting the setup mode"), "The second boot does not need it.");
        Assert.Contains("Starting the setup mode", await vm.LogsAsync(-1));
        await vm.DisposeAsync();
        await disk.AssertOnlyEspAndDataChangedAsync();
    }

    [TestMethod]
    public async Task A_machine_that_cannot_compile_says_why_and_goes_on()
    {
        await using var vm = await MelodyVm.StartAsync(new() { KernelArguments = ["melody.mode=selfhost"] });
        var generation = (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value;
        Assert.Contains("The machine has no sources, so this generation stays.", await vm.LogsAsync());

        // No image has the sources and an SDK. The tests of SystemCompiler replace both.
        var result = await vm.RebuildAsync();
        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual("The machine has no sources.", result.Output);
        Assert.AreEqual(generation, (await vm.InspectAsync()).Generation);
        Assert.Contains("The sources were not compiled: The machine has no sources.", await vm.LogsAsync(warningsOnly: true));
    }

    [TestMethod]
    public async Task Melody_boots_without_a_network_card()
    {
        await using var vm = await MelodyVm.StartAsync(new() { Network = VmNetwork.None });
        await vm.Console.WaitForAsync(ConfirmedGeneration());
        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => vm.SetCableAsync(false));
        NetworkState network = await RetryAsync("the state of the network", async cancellationToken => (true, await vm.Open<INetwork>().GetStateAsync(cancellationToken)));
        Assert.IsFalse(network.IsOnline);
        Assert.IsEmpty(network.Cards);
    }

    [TestMethod]
    public async Task Keeps_its_logs_after_a_power_cut()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk }))
        {
            await vm.Console.WaitForAsync("Confirmed active generation");

            // The log service writes once per second, and makes it survive a power cut every 10 seconds.
            await Task.Delay(TimeSpan.FromSeconds(15));
        } // Ends QEMU at once, like a power cut

        await using var again = await MelodyVm.StartAsync(new() { Disk = disk });
        await again.Console.WaitForAsync("Confirmed active generation");
        Assert.Contains("Confirmed active generation", await again.LogsAsync(-1));
    }

    [TestMethod]
    public async Task A_crash_of_System_is_reported()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        CrashInfo crash;
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-ready"] }))
        {
            await vm.Console.WaitForAsync("Confirmed active generation");
            await vm.Console.WaitForAsync("exited unexpectedly");
            await vm.Console.WaitForAsync("Confirmed active generation");

            // The dump of the kernel, and the report of .NET, which the next System adds.
            ICrash crashes = vm.Open<ICrash>();
            crash = (await WaitForCrashesAsync(crashes, static all => all is [{ Method: not null }])).Single();
            Assert.AreEqual(("melody.system", "SIGABRT"), (crash.Component, crash.Signal));
            Assert.Contains("SystemTestCrash", crash.Method!);
            string text = await ReadReportAsync(crashes, crash);
            Assert.StartsWith(".NET crash report\n", text);
            Assert.Contains("\nMelody crash report\n", text);
        }

        await using var again = await MelodyVm.StartAsync(new() { Disk = disk });
        CollectionAssert.AreEqual(new[] { crash }, await again.Open<ICrash>().ListAsync());
    }

    // The kernel shows the text that PID 1 and System read from /proc/cmdline.
    private static void AssertNameAndSetting(string log)
    {
        var config = BootConfig.Parse(CommandLine().Match(log).Groups[1].Value);
        Assert.AreEqual("melody-vm", config.MachineName);
        CollectionAssert.AreEqual(new[] { new BootSetting("sample.clock", "text", "good morning") }, config.Settings.ToArray());
    }

    [GeneratedRegex("Command line: (.*)")]
    private static partial Regex CommandLine();

    [GeneratedRegex("Confirmed active generation '([^']+)'")]
    private static partial Regex ConfirmedGeneration();
}
