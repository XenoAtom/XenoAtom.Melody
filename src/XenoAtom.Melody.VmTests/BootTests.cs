// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using XenoAtom.Melody.Builder.Dev;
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
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = [SettingWithSpaces, "virtio-blk.queue_depth=64"] });

        await vm.Console.WaitForAsync("Starting the setup mode, because ");
        await vm.Console.WaitForAsync("The setup mode works.");
        await vm.Console.WaitForAsync("asks for the normal system.");
        var generation = (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value;

        if ((await VmImage.Default).GenerationId is { } built) Assert.AreEqual(built, generation);
        Assert.AreEqual(generation, (await vm.Open<IDevlink>().GetDeviceAsync()).Generation);
        await RetryAsync("a picture on the screen", async _ =>
        {
            VmScreenshot screenshot = await vm.ScreenshotAsync();
            return (screenshot.ColorCount > 1, screenshot);
        });
        AssertSetting(await vm.LogsAsync());
        Assert.Contains("The module 'virtio_blk' got the options 'queue_depth=64' of the kernel command line.", vm.Console.Text);

        await vm.ResetAsync();
        Assert.AreEqual(generation, (await vm.Console.WaitForAsync(ConfirmedGeneration())).Groups[1].Value);
        Assert.HasCount(2, vm.Console.Text.Split("Starting the setup mode"), "The second boot does not need it.");
    }

    /// <summary>
    /// Ctrl+C in <c>dev</c> is no power cut, not even while the machine still starts: its log would miss the last messages, and the start would count as a failed one.
    /// Without a network, the machine is not paired with this PC. It works all the same.
    /// </summary>
    [TestMethod]
    [DataRow("Spawned Stage 2")]
    [DataRow("Confirmed active generation")]
    public async Task The_end_of_dev_switches_the_machine_off(string pressAt)
    {
        VmImage image = await VmImage.Default;
        await VmRun.Current.Slots.WaitAsync(isLongTest: false, TestContext.CancellationToken);
        try
        {
            int[] ports = MelodyVm.FindFreePorts(2);
            MelodyDevOptions options = VmRun.Current.CreateOptions(Path.GetDirectoryName(image.Files.KernelPath)!);
            options.NoBuild = true;
            options.Network = VmNetwork.None;
            options.ExtraKernelArguments = "melody.confirm_sec=1";
            options.VmStateDirectory = Path.Combine(VmTestFolder.Current.Path, "vm-dev");
            (options.QmpPort, options.SerialPort) = (ports[0], ports[1]);

            using var key = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            var lines = new ConcurrentQueue<string>();
            long pressed = 0;
            await using var output = new LineWriter(line =>
            {
                lines.Enqueue(line);
                if (pressed != 0 || !line.Contains(pressAt, StringComparison.Ordinal)) return;
                pressed = Stopwatch.GetTimestamp();
                key.Cancel();
            });
            int exitCode = await MelodyDevOrchestrator.RunAsync(options, static (_, _, _, _, _, _, _) => throw new InvalidOperationException("It builds nothing."), output, output, VmRun.Log, key.Token);

            TestContext.WriteLine($"The machine was off {Stopwatch.GetElapsedTime(pressed).TotalSeconds:0.0} s after the key.\n{string.Join('\n', lines)}");
            Assert.AreEqual(0, exitCode);
            string text = string.Join('\n', lines);
            foreach (string expected in (string[])[pressAt, "The VM switches itself off.", "melody.input has asked for: poweroff.", "All services stop."]) Assert.Contains(expected, text);
            Assert.DoesNotContain("The power of the VM is cut.", text);
        }
        finally
        {
            VmRun.Current.Slots.Release();
        }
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
        AssertSetting(log);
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
        ISelfHost selfHost = vm.Open<ISelfHost>();
        RebuildResult result = await selfHost.RebuildAsync();
        Assert.AreEqual((false, null, "The machine has no sources."), (result.Succeeded, result.Generation, result.Output));
        SdkTestResult sdk = await selfHost.TestSdkAsync();
        Assert.AreEqual((false, "There is no .NET SDK in '/usr/dotnet'."), (sdk.Succeeded, sdk.Output));

        var folder = Directory.CreateDirectory(Path.Combine(vm.Folder, "sources", "XenoAtom.Melody.System")).Parent!.FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "XenoAtom.Melody.System", "XenoAtom.Melody.System.csproj"), "<Project />");
        Assert.AreEqual(1, await vm.Device.SendSourcesAsync(folder));
        Assert.AreEqual(0, await vm.Device.SendSourcesAsync(folder), "The machine has them now.");
        result = await selfHost.RebuildAsync();
        Assert.IsFalse(result.Succeeded);
        Assert.Contains("/usr/dotnet", result.Output);
        Assert.AreEqual(generation, (await vm.Device.GetStatusAsync()).Generation);
        Assert.Contains("The sources were not compiled: ", await vm.LogsAsync(warningsOnly: true));
    }

    [TestMethod]
    public async Task Melody_boots_without_a_network_card()
    {
        await using var vm = await MelodyVm.StartAsync(new() { Network = VmNetwork.None });
        // Nobody reaches this machine, so the console has to tell it. The generation counts as working without a network.
        await vm.Console.WaitForAsync("melody.network is ready");
        await vm.Console.WaitForAsync(ConfirmedGeneration());
        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => vm.SetCableAsync(false));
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

    // Gives each line that a command shows.
    private sealed class LineWriter(Action<string> onLine) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? line) => onLine(line ?? "");
    }

    // The kernel shows the text that PID 1 and System read from /proc/cmdline.
    private static void AssertSetting(string log)
    {
        var config = BootConfig.Parse(CommandLine().Match(log).Groups[1].Value);
        Assert.IsNull(config.MachineName, "The pairing has the name. Here, it would win over the settings of the machine.");
        CollectionAssert.AreEqual(new[] { new BootSetting("sample.clock", "text", "good morning") }, config.Settings.ToArray());
    }

    [GeneratedRegex("ommand line: (.*)")] // "Command line" on x64, "Kernel command line" on Arm.
    private static partial Regex CommandLine();

    [GeneratedRegex("Confirmed active generation '([^']+)'")]
    private static partial Regex ConfirmedGeneration();
}
