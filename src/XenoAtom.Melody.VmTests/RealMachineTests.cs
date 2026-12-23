// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Machines with the parts of a real PC: they start from a stick, have no serial port, and nothing in them is made for virtual machines.
/// </summary>
[TestClass]
public sealed class RealMachineTests : VmTest
{
    private const string Dashboard = "melody.dashboard";
    private const string NoDriver = "no driver in this image";

    [TestMethod]
    public async Task Starts_from_a_stick_on_a_PC()
    {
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
    public async Task Each_network_card_gets_an_address()
    {
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, Cards = ["igb", "e1000e", "rtl8139", "usb-net", "vmxnet3"], VgaCard = "vmware-svga" });
        INetwork network = vm.Open<INetwork>();
        await RetryAsync("an address for each card", async cancellationToken =>
        {
            NetworkState state = await network.GetStateAsync(cancellationToken);
            return (Enumerable.Range(2, 4).All(index => state.Cards.Any(card => card.Addresses.Contains($"10.0.{index}.15/24"))), state);
        });
        HardwareDevice[] devices = await vm.Device.ListHardwareAsync(TestContext.CancellationToken);
        TestContext.WriteLine(HardwareDevice.Format(devices));
        Assert.AreSequenceEqual(["15ad:0405", "15ad:07b0"], devices.Where(static device => device.Problem == NoDriver).Select(static device => device.Id).Order());

        // The display works with the screen of the firmware.
        await WaitForFrontAsync(vm, Dashboard);
        Assert.MatchesRegex(@"The card /dev/dri/card\d \(simpledrm\) has the screen", await vm.LogsAsync());
        Assert.IsGreaterThan(5, (await vm.ScreenshotAsync()).ColorCount);
    }

    [TestMethod]
    public async Task A_machine_without_a_driver_says_so()
    {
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
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using MelodyVm vm = await StartPcAsync(new() { Disk = stick, KernelArguments = ["melody.recovery=console"] });

        // Without a serial port, only the screen tells that somebody reads the keys: the command is on a line, six follow for its answer, and then the next prompt.
        const int answerLineCount = 8;
        await RetryAsync("the answer on the screen", async cancellationToken =>
        {
            int before = (await vm.ScreenshotAsync()).LineCount;
            await vm.TypeAsync("help");
            await Task.Delay(200, cancellationToken);
            VmScreenshot after = await vm.ScreenshotAsync();
            return (before > 0 && after.LineCount - before >= answerLineCount - 1, after);
        });
        await vm.TypeAsync("poweroff");
        await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
    }

    [TestMethod]
    public async Task Starts_from_a_slow_stick()
    {
        using VmDisk stick = await VmDisk.CreateStickAsync();
        await using (MelodyVm vm = await StartPcAsync(new() { Disk = stick, IsLongTest = true })) await WaitForFrontAsync(vm, Dashboard);

        // The PC reaches the machine in its rescue mode too, and brings it back.
        stick.Speed = new QemuDiskSpeed(ReadBytesPerSecond: 20_000_000, ReadsPerSecond: 500);
        await using MelodyVm slow = await StartPcAsync(new() { Disk = stick, KernelArguments = ["melody.recovery=1"], IsLongTest = true });
        IServices services = slow.Open<IServices>();
        BootTrace rescue = await services.GetBootTraceAsync(TestContext.CancellationToken);
        Assert.AreEqual("rescue", rescue.Target);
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

    /// <summary>Starts a machine that has nothing but the parts of a PC.</summary>
    private static Task<MelodyVm> StartPcAsync(VmOptions options) => MelodyVm.StartAsync(options with
    {
        Firmware = VmFirmware.Uefi,
        VgaCard = options.VgaCard ?? "VGA",
        HasUsbInput = true,
        HasSerialPort = false,
        Cards = options.Cards is ["virtio-net-pci"] ? ["igb"] : options.Cards,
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
