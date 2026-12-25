// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Sdk.Tests;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.Tool;
using XenoAtom.Melody.Tool.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Machines with the parts of a real PC: they start from a stick, have no serial port, and nothing in them is made for virtual machines.
/// </summary>
[TestClass]
public sealed class RealMachineTests : VmTest
{
    private const string Dashboard = "melody.dashboard";
    private const string NoDriver = "no driver in this image";
    private const string NewDisk = "/dev/nvme0n1";

    [TestMethod]
    public async Task Starts_from_a_stick_on_a_PC()
    {
        RequirePartsOfPc();
        using VmDisk stick = await VmDisk.CreateStickAsync(), disk = CreateDiskWithData();
        string before = await HashAsync(disk);
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, SecondDisk = disk }))
        {
            await WaitForFrontAsync(vm, Dashboard);
            HardwareDevice[] devices = await vm.Device.ListHardwareAsync(TestContext.CancellationToken);
            TestContext.WriteLine(HardwareDevice.Format(devices));
            Assert.IsEmpty(devices.Where(static device => device.Problem is not null));
            string[] drivers = [.. devices.SelectMany(static device => device.Drivers)];
            foreach (string driver in (string[])["xhci_hcd", "nvme", "bochs-drm", "igb", "usbhid", "usb-storage"]) Assert.Contains(driver, drivers);

            // The kernel shows the screen of the firmware until the driver of the card has it.
            string log = await vm.LogsAsync();
            Assert.MatchesRegex(@"Initialized simpledrm .*(?s:.)*Initialized bochs-drm .*(?s:.)*The card /dev/dri/card\d \(bochs-drm\) has the screen", log);
            Assert.IsGreaterThan(5, (await vm.ScreenshotAsync()).ColorCount);
            Assert.AreEqual("test-vm", (await vm.Open<IDevlink>().GetDeviceAsync(TestContext.CancellationToken)).Name);
        }

        // Everybody who has the stick can read its first partition, so the key of the machine is not there any more.
        Assert.IsNull(await stick.ReadEspFileAsync(SystemDiskLayout.PairingFile));
        Assert.IsFalse(await stick.EspContainsAsync(Convert.ToBase64String(VmTestFolder.Current.Pair().MachineKey)), "The key is still in the free space of the partition.");
        Assert.IsNull(await stick.ReadEspFileAsync(SystemDiskLayout.ReportFile), "A PC was connected, so there is nothing to report.");
        Assert.AreEqual(before, await HashAsync(disk), "Something was written to the disk of the PC.");
    }

    [TestMethod]
    public async Task Installs_on_the_disk()
    {
        using VmDisk stick = await VmDisk.CreateStickAsync(), disk = await VmDisk.CreateForSetupAsync();
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, SecondDisk = disk, FirmwareChoosesDisk = true, IsLongTest = true }))
        {
            string answers = await ChooseNewDiskAsync(vm); // Before, the first start of the stick prepares its own data partition.
            await ChangeTwoGroupsAsync(vm, "stick.example");

            // The machine starts again while the stick is still in: the first entry of the firmware is the disk, and PID 1 takes the same one.
            string text = await SetupAsync(vm, answers);
            Assert.Contains("contains other data", text);
            Assert.DoesNotContain("Warning", text);
            await AssertRunsFromDiskAsync(vm, "stick.example");
        }

        Assert.AreSequenceEqual(await stick.ReadEspFileAsync(SystemDiskLayout.MachineConfigFile), await disk.ReadEspFileAsync(SystemDiskLayout.MachineConfigFile));
        await AssertHasNoPrivateFilesAsync(disk, "stick.example");

        // The stick is pulled out.
        disk.TakePlaceOf(stick);
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = disk, FirmwareChoosesDisk = true, IsLongTest = true }))
        {
            await WaitForFrontAsync(vm, Dashboard);
            await AssertRunsFromDiskAsync(vm, "stick.example");
        }
    }

    /// <summary>The power goes when the new disk has everything but the file with which it starts. The machine still starts from the stick, and the next installation takes what the stick has then.</summary>
    [TestMethod]
    public async Task Goes_on_with_an_interrupted_installation()
    {
        const string first = "horse-41d7be90", second = "staple-c25f08a3";
        using VmDisk stick = await VmDisk.CreateStickAsync(await VmImage.HardwareWithTestServices), disk = await VmDisk.CreateForSetupAsync();
        disk.Speed = new QemuDiskSpeed(ReadBytesPerSecond: 50_000_000, ReadsPerSecond: 5000); // The installer reads all of it again, so the power goes while it does.
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, SecondDisk = disk, FirmwareChoosesDisk = true, IsLongTest = true }))
        {
            string answers = await ChooseNewDiskAsync(vm);
            await ChangeTwoGroupsAsync(vm, "first.example");
            await GetVaultAsync(vm); // It starts with the first call.
            await SetPasswordAsync(vm, "password", first, new SettingEdit("account", SettingEditKind.Set, "\"me\""));
            var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var lines = new LineWriter(line =>
            {
                TestContext.WriteLine(line);
                if (line.Trim() == UpdateSteps.Verifying) verifying.TrySetResult();
            });
            using var end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            await using var run = new ToolRun(lines, lines, new StringReader(answers), new ToolOptions(), end.Token);
            Task<int> setup = SetupCommand.RunAsync(run, () => Task.FromResult(vm.Device));
            await Task.WhenAny(setup, verifying.Task).WaitAsync(TestContext.CancellationToken);
            Assert.IsFalse(setup.IsCompleted, "The installation ended before the power cut.");
            await vm.CutPowerAsync();
            await end.CancelAsync();
            await ((Task)setup).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        Assert.IsNull(await disk.ReadEspFileAsync($"{SystemDiskLayout.GetCopyFolder('A')}/{SystemDiskLayout.BootConfigFileName}"));
        byte[]? transfer = await disk.ReadEspFileAsync(SystemDiskLayout.SettingsFile);
        Assert.IsNotNull(transfer);
        JsonElement groups = JsonElement.Parse(transfer).GetProperty("groups");
        Assert.AreEqual("first-machine", groups.GetProperty("melody.machine").GetProperty("name").GetString());
        Assert.AreEqual("first.example", groups.GetProperty("melody.time").GetProperty("servers")[0].GetString());
        Assert.IsTrue(await disk.EspContainsAsync("first.example"));

        // The settings have only the number of the password. Its text is in a file of its own.
        Assert.AreEqual("""{"$secret":1}""", JsonSerializer.Serialize(groups.GetProperty(Vault).GetProperty("password")));
        Assert.DoesNotContain(first, Encoding.UTF8.GetString(transfer));
        byte[]? passwords = await disk.ReadEspFileAsync(SystemDiskLayout.SecretsFile);
        Assert.IsNotNull(passwords);
        Assert.Contains(first, Encoding.UTF8.GetString(passwords));

        disk.Speed = null;
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, SecondDisk = disk, FirmwareChoosesDisk = true, IsLongTest = true }))
        {
            string answers = await ChooseNewDiskAsync(vm);
            await ChangeTwoGroupsAsync(vm, "second.example");
            Assert.AreEqual(Hash(first), (await GetVaultAsync(vm)).Password);
            await SetPasswordAsync(vm, "password", second);
            Assert.Contains("is already prepared for Melody", await SetupAsync(vm, answers));
            await AssertRunsFromDiskAsync(vm, "second.example");
            VaultState vault = await GetVaultAsync(vm);
            Assert.AreEqual(("me", Hash(second)), (vault.Account, vault.Password));
            Assert.IsEmpty((await vm.Device.GetSettingsAsync(Vault, TestContext.CancellationToken)).Problems);
        }
        await AssertHasNoPrivateFilesAsync(disk, "first.example", "second.example", first, second);

        // Only the file with the passwords has the text. The new disk never had the one from before the interruption anywhere else.
        string[] places = await disk.FindAsync(second, contextLength: SecretsFileText.Length);
        Assert.IsNotEmpty(places);
        foreach (string before in places) Assert.AreEqual(SecretsFileText, before);
        Assert.IsEmpty(await disk.FindAsync(first, contextLength: 0));
    }

    [TestMethod]
    public async Task An_agent_cannot_erase_a_disk()
    {
        using VmDisk disk = CreateDiskWithData();
        disk.Bus = QemuDiskBus.Virtio;
        string before = await HashAsync(disk);
        await using (MelodyVm vm = await MelodyVm.StartAsync(new() { SecondDisk = disk }))
        {
            DiskInfo info = (await vm.Open<IStorage>().ListDisksAsync(TestContext.CancellationToken)).Single(static info => !info.IsReadOnly);
            await using McpClient agent = await StartAgentAsync();
            Assert.IsEmpty((await agent.ListToolsAsync(cancellationToken: TestContext.CancellationToken)).Where(static tool => tool.Name.Contains("disk") || tool.Name.Contains("setup")));
            var prepare = new Dictionary<string, object?> { ["disk"] = info.Path, ["options"] = new Dictionary<string, object?> { ["eraseExisting"] = true, ["withSystem"] = true, ["id"] = info.Id } };
            var install = new Dictionary<string, object?> { ["disk"] = info.Path };
            foreach ((string method, Dictionary<string, object?> parameters) in ((string, Dictionary<string, object?>)[])
                [("melody.storage/prepareDisk", prepare), ("melody.storage.v1/prepareDisk", prepare), ("Melody.Storage/PrepareDisk", prepare), ("melody.update/installToDisk", install)])
            {
                JsonElement answer = await CallToolAsync(agent, "contract_call", new() { ["method"] = method, ["parameters"] = parameters }, isError: true);
                Assert.Contains("Only a person can erase a disk", answer.GetProperty("error").GetString()!);
                Assert.Contains("'melody setup --device test-vm' at a terminal", answer.GetProperty("nextStep").GetString()!);
            }

            // An agent that writes the answers into the command is not at a terminal.
            using Process setup = MelodyPackages.CreateDotnet(VmTestFolder.Current.Path, ["exec", BuiltService.GetTool(), "setup"]);
            setup.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
            setup.Start();
            Task<string> output = setup.StandardOutput.ReadToEndAsync(TestContext.CancellationToken), error = setup.StandardError.ReadToEndAsync(TestContext.CancellationToken);
            await setup.StandardInput.WriteAsync($"1\n{info.Model}\ny\n");
            setup.StandardInput.Close();
            await setup.WaitForExitAsync(TestContext.CancellationToken);
            Assert.AreEqual((1, ""), (setup.ExitCode, await output));
            Assert.Contains("nobody can answer here", await error);

            // Only the tools know that it is an agent. The machine itself refuses a disk that nobody has prepared for a system.
            UpdateState state = await vm.Device.InstallToDiskAsync(info.Path, cancellationToken: TestContext.CancellationToken);
            Assert.AreEqual(DeploymentResult.Undone, state.Result, state.Error);
        }

        Assert.AreEqual(before, await HashAsync(disk), "Something was written to the disk.");
    }

    [TestMethod]
    public async Task Each_network_card_gets_an_address()
    {
        RequirePartsOfPc();
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, Cards = ["igb", "e1000e", "rtl8139", "usb-net", "vmxnet3"], VgaCard = "vmware-svga" });
        await WaitForFrontAsync(vm, Dashboard); // Before, the cards already get addresses while the first start of the stick prepares it, and then the machine restarts.
        INetwork network = vm.Open<INetwork>();
        await RetryAsync("an address for each card", async cancellationToken =>
        {
            NetworkState state = await network.GetStateAsync(cancellationToken);
            return (Enumerable.Range(2, 4).All(index => state.Cards.Any(card => card.Addresses.Contains($"10.0.{index}.15/24"))), state);
        });
        HardwareDevice[] devices = await vm.Device.ListHardwareAsync(TestContext.CancellationToken);
        TestContext.WriteLine(HardwareDevice.Format(devices));
        Assert.AreSequenceEqual(["15ad:0405", "15ad:07b0"], devices.Where(static device => device.Problem == NoDriver).Select(static device => device.Id).Order());
    }

    [TestMethod]
    public async Task Uses_the_screen_of_the_firmware_without_a_driver_for_the_card()
    {
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, VgaCard = "vmware-svga" });
        await WaitForFrontAsync(vm, Dashboard);
        Assert.MatchesRegex(@"The card /dev/dri/card\d \(simpledrm\) has the screen", await vm.LogsAsync());
        Assert.IsGreaterThan(5, (await vm.ScreenshotAsync()).ColorCount);
    }

    [TestMethod]
    public async Task A_machine_without_a_driver_says_so()
    {
        RequirePartsOfPc();

        // This PC cannot reach the machine, and the machine has nothing but its stick to tell why.
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, Cards = ["vmxnet3"], KernelArguments = ["melody.report_sec=5"] });
        string report = await RetryAsync("the report on the stick", async _ =>
        {
            byte[]? content = await stick.ReadEspFileAsync(SystemDiskLayout.ReportFile);
            return (content is not null, content is null ? "" : Encoding.UTF8.GetString(content));
        });
        TestContext.WriteLine(report);
        Assert.StartsWith("Report of the machine 'test-vm'\r\n", report);
        Assert.Contains("There is no network card that works.", report);
        Assert.MatchesRegex($@"(?m)^! 15ad:07b0  .*VMXNET3.*  {NoDriver}\r$", report);
        Assert.MatchesRegex(@"(?m)^melody\.devlink +Ready\r$", report);
        Assert.DoesNotContain("Not available:", report);
    }

    [TestMethod]
    public async Task The_rescue_console_works_on_the_screen()
    {
        RequirePartsOfPc();
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, KernelArguments = ["melody.recovery=console"] });

        // Without a serial port, only the screen tells that somebody reads the keys. The command and the six lines of its answer are there twice, which no message of the start is, and then the next prompt.
        const int answerLineCount = 7;
        await RetryAsync("two answers on the screen", async cancellationToken =>
        {
            await vm.TypeAsync("help");
            await Task.Delay(200, cancellationToken);
            VmScreenshot screen = await vm.ScreenshotAsync();
            return (screen.Lines is [.. var lines, _] && lines.Length >= 2 * answerLineCount && lines[^answerLineCount..].SequenceEqual(lines[^(2 * answerLineCount)..^answerLineCount]), screen);
        });
        await vm.TypeAsync("poweroff");
        await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
    }

    [TestMethod]
    public async Task Starts_from_a_slow_stick()
    {
        RequirePartsOfPc();
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, IsLongTest = true })) await WaitForFrontAsync(vm, Dashboard);

        // The PC reaches the machine in its rescue mode too, and brings it back.
        stick.Speed = new QemuDiskSpeed(ReadBytesPerSecond: 20_000_000, ReadsPerSecond: 500);
        await using MelodyVm slow = await StartPcAsync(new() { Disk = stick, KernelArguments = ["melody.recovery=1"], IsLongTest = true });
        IServices services = slow.Open<IServices>();
        BootTrace rescue = await services.GetBootTraceAsync(TestContext.CancellationToken);
        Assert.AreEqual("rescue", rescue.Target);
        await RetryAsync("the reason, again on the screen that the driver of the card has now", async _ =>
        {
            string log = await slow.LogsAsync();
            return (log.Contains("The console has a new screen", StringComparison.Ordinal), log);
        });
        await services.StartGenerationAsync(null, TestContext.CancellationToken);
        BootTrace trace = await RetryAsync("the normal system", async cancellationToken =>
        {
            BootTrace trace = await services.GetBootTraceAsync(cancellationToken);
            return (trace.Target == "desktop", trace);
        });
        await WaitForFrontAsync(slow, Dashboard);

        // No limit was too short: a service that is not ready in time, or does not answer, starts again.
        foreach (ServiceStatus status in await services.ListAsync(TestContext.CancellationToken)) Assert.AreEqual(0, status.Restarts, status.Id);
        foreach (ServiceTrace service in (ServiceTrace[])[.. rescue.Services, .. trace.Services]) TestContext.WriteLine($"{service.Service}: started at {service.Started / 1000} ms, ready at {service.Ready / 1000} ms");
    }

    /// <summary>Waits until the machine runs from its stick, and gets the answers of a person who installs the system on the other disk.</summary>
    private async Task<string> ChooseNewDiskAsync(MelodyVm vm)
    {
        await WaitForFrontAsync(vm, Dashboard);
        DiskInfo[] disks = await RetryAsync("the stick and the installation disk", async cancellationToken =>
        {
            DiskInfo[] found = await vm.Open<IStorage>().ListDisksAsync(cancellationToken);
            return (found.Any(static disk => disk.IsBootDisk) && found.Any(static disk => disk.Path == NewDisk), found);
        });
        foreach (DiskInfo info in disks) TestContext.WriteLine($"{info}");
        Assert.IsTrue(disks.Single(static info => info.IsBootDisk).Path.StartsWith("/dev/sd", StringComparison.Ordinal), "The machine runs from the stick.");
        int index = Array.FindIndex(disks, static info => info.Path == NewDisk);
        return FormattableString.Invariant($"{index + 1}\n{disks[index].Model}\ny\n");
    }

    /// <summary>Changes the group of System and the one of a service.</summary>
    /// <param name="vm">The machine.</param>
    /// <param name="timeServer">A name that nothing else on a disk has. The name of the machine begins with its first part.</param>
    private static async Task ChangeTwoGroupsAsync(MelodyVm vm, string timeServer)
    {
        await ChangeSettingsAsync(vm, "melody.machine", new("name", SettingEditKind.Set, $"\"{GetMachineName(timeServer)}\""), new("timeZone", SettingEditKind.Set, "\"Europe/Paris\""));
        await ChangeSettingsAsync(vm, "melody.time", new SettingEdit("servers", SettingEditKind.Set, $"[\"{timeServer}\"]"));
    }

    private static string GetMachineName(string timeServer) => $"{timeServer.Split('.')[0]}-machine";

    /// <summary>Checks that the machine runs from the new disk, with the settings that the stick had from <see cref="ChangeTwoGroupsAsync"/>.</summary>
    private async Task AssertRunsFromDiskAsync(MelodyVm vm, string timeServer)
    {
        DiskInfo[] disks = await vm.Open<IStorage>().ListDisksAsync(TestContext.CancellationToken);
        Assert.AreEqual(NewDisk, disks.Single(static info => info.IsBootDisk).Path);
        SystemVersions system = await vm.Open<IUpdate>().GetSystemAsync(TestContext.CancellationToken);
        Assert.AreEqual(("A", "A", true, false), (system.Running, system.Default, system.Copies[0].CanStart, system.Copies[1].CanStart));

        Assert.AreEqual(GetMachineName(timeServer), (await vm.Open<IDevlink>().GetDeviceAsync(TestContext.CancellationToken)).Name);
        await AssertGroupAsync("melody.machine", $$"""{"name":"{{GetMachineName(timeServer)}}","timeZone":"Europe/Paris"}""");
        await AssertGroupAsync("melody.time", $$"""{"servers":["{{timeServer}}"]}""");

        async Task AssertGroupAsync(string group, string overrides)
        {
            SettingsState state = await vm.Device.GetSettingsAsync(group, TestContext.CancellationToken);
            Assert.AreEqual((1, overrides), (state.Revision, state.Overrides), group);
            Assert.IsEmpty(state.Problems, group);
            foreach (JsonProperty property in JsonElement.Parse(overrides).EnumerateObject())
                Assert.Contains(new SettingValue(property.Name, property.Value.GetRawText(), "machine"), state.Values, group);
            SettingsRevision last = await vm.Open<ISettings>().GetHistoryAsync(group, TestContext.CancellationToken).FirstAsync(TestContext.CancellationToken);
            Assert.AreEqual("Taken along by melody setup", last.Reason, group);
        }
    }

    /// <summary>Checks that the first partition, which everybody can read, does not have the keys, the settings and the passwords any more. The machine has both, because this PC has reached it.</summary>
    private static async Task AssertHasNoPrivateFilesAsync(VmDisk disk, params string[] texts)
    {
        foreach (string name in (string[])[SystemDiskLayout.PairingFile, SystemDiskLayout.SettingsFile, SystemDiskLayout.SecretsFile]) Assert.IsTrue(await disk.ReadEspFileAsync(name) is null, name);
        Assert.IsFalse(await disk.EspContainsAsync(Convert.ToBase64String(VmTestFolder.Current.Pair().MachineKey)), "The pairing key is still in the free space of the partition.");
        foreach (string text in texts) Assert.IsFalse(await disk.EspContainsAsync(text), $"'{text}' is still in the free space of the partition.");
    }

    /// <summary>Runs <c>melody setup</c>, with a person who answers its questions.</summary>
    private async Task<string> SetupAsync(MelodyVm vm, string answers)
    {
        var text = new StringWriter();
        try
        {
            await using var run = new ToolRun(text, text, new StringReader(answers), new ToolOptions(), TestContext.CancellationToken);
            Assert.AreEqual(0, await SetupCommand.RunAsync(run, () => Task.FromResult(vm.Device)), $"{text}");
        }
        finally
        {
            TestContext.WriteLine($"{text}");
        }
        return $"{text}";
    }

    /// <summary>Ends a test that needs the cards of a PC, or the image with their drivers.</summary>
    private static void RequirePartsOfPc()
    {
        if (VmRun.Architecture != TargetArchitecture.X64) Assert.Inconclusive("Needs a PC with an x64 processor, which QEMU only emulates here, too slowly for the tests.");
    }

    /// <summary>Starts a machine that has nothing but the parts of a PC. On an Arm computer, it has the screen of the firmware and the network card of a virtual machine.</summary>
    private static Task<MelodyVm> StartPcAsync(VmOptions options) => MelodyVm.StartAsync(options with
    {
        Firmware = VmFirmware.Uefi,
        VgaCard = options.VgaCard ?? "VGA",
        HasUsbInput = true,
        HasSerialPort = false,
        Cards = options.Cards is ["virtio-net-pci"] && VmRun.Architecture == TargetArchitecture.X64 ? ["igb"] : options.Cards,
    });

    /// <summary>Creates a disk with the files of a person.</summary>
    private static VmDisk CreateDiskWithData()
    {
        VmDisk disk = VmDisk.CreateBlank(64);
        disk.Bus = QemuDiskBus.Nvme;
        using var file = new FileStream(disk.Path, FileMode.Open, FileAccess.Write, FileShare.None) { Position = 5 << 20 };
        file.Write(RandomNumberGenerator.GetBytes(4096));
        return disk;
    }

    private async Task<string> HashAsync(VmDisk disk)
    {
        await using var file = File.OpenRead(disk.Path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, TestContext.CancellationToken));
    }
}
