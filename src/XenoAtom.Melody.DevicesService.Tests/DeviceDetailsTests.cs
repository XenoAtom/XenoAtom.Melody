// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.DevicesService.Tests;

/// <summary>The names of cards, and why a device does not work. Windows allows no colon in the name of a folder, so <c>0000:03:00.0</c> is <c>0000_03_00.0</c> here.</summary>
[TestClass]
public sealed class DeviceDetailsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly FakeDevices _devices = new();

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void Cleanup() => _devices.Dispose();

    [TestMethod]
    public async Task Card_HasItsName_AndWhyItDoesNotWork()
    {
        const string Realtek = "pci:v000010ECd00008125sv00001458sd0000E000bc02sc00i00";
        AddCard("0000_00_1f.6", "0x8086", "0x15f3", "0x020000");
        AddCard("0000_00_14.3", "0x8086", "0x7a70", "0x028000", "pci:v00008086d00007A70sv00008086sd00000094bc02sc80i00");
        AddCard("0000_03_00.0", "0x10ec", "0x8125", "0x020000", Realtek);
        AddCard("0000_04_00.0", "0x10ec", "0x8125", "0x020000", Realtek);
        AddCard("0000_05_00.0", "0x10ec", "0x8125", "0x020000", Realtek);
        AddCard("0000_00_00.0", "0x8086", "0x4660", "0x060000", "pci:v00008086d00004660sv0sd0bc06sc00i00"); // A bridge needs no driver.
        AddCard("0000_06_00.0", "0x1234", "0x0001", "0x010802"); // Nobody knows its maker.
        _devices.KernelLog!.Messages =
        [
            "r8169 0000_03_00.0: Direct firmware load for rtl_nic/rtl8125b-2.fw failed with error -2",
            "r8169 0000_04_00.0: probe with driver r8169 failed with error -110",
            "usb 1-1: Product: r8169 0000_05_00.0: Direct firmware load for made/by/a/stick failed with error -2",
            "Something else",
        ];
        await using TestMachine machine = await _devices.StartAsync();

        string[] expected =
        [
            "0000_00_00.0 | Intel Corporation | ",
            "0000_00_14.3 | Wi-Fi 6 AX201 | no driver in this image",
            "0000_00_1f.6 | Ethernet Controller I225-V | no driver in this image",
            "0000_03_00.0 | RTL8125 2.5GbE Controller | firmware is missing: rtl_nic/rtl8125b-2.fw",
            "0000_04_00.0 | RTL8125 2.5GbE Controller | the driver r8169 has failed: ETIMEDOUT (110)",
            "0000_05_00.0 | RTL8125 2.5GbE Controller | the driver r8169 did not take it",
            "0000_06_00.0 |  | no driver in this image",
        ];
        CollectionAssert.AreEqual(expected, Describe(await ReadAllAsync(machine)));
        CollectionAssert.AreEqual(expected, Describe(await ReadAsync(machine, "pci")));
    }

    [TestMethod]
    public async Task Disk_HasItsSerialNumber()
    {
        _devices.Add("nvme0/nvme0n1", "block", "nvme0n1", attributes: ("device/serial", "S6Z1NJ0W123456      "));
        _devices.Add("nvme0/nvme0n1/nvme0n1p1", "block", "nvme0n1p1", attributes: ("partition", "1"));
        _devices.Add("scsi/sda", "block", "sda", attributes: [("device/vpd_pg80", "\0\u0080\0\u0014      WD-WX12A34B5678"), ("device/vendor", "ATA")]);
        _devices.Add("scsi/sdb", "block", "sdb", attributes: ("device/vpd_pg80", "\0\u0080\0\0"));
        _devices.Add("virtio/vda", "block", "vda", attributes: ("serial", $"\u001b[2J\"{new string('9', 100)}"));
        _devices.Add("tty/ttyS0", "tty", "ttyS0", attributes: ("serial", "1"));
        await using TestMachine machine = await _devices.StartAsync();
        CollectionAssert.AreEqual(new[] { "nvme0n1 S6Z1NJ0W123456", "nvme0n1p1 ", "sda WD-WX12A34B5678", "sdb ", $"vda 2J{new string('9', 30)}" },
            (await ReadAsync(machine, "block")).Select(static device => $"{device.File} {device.Serial}").ToArray());
        Assert.IsNull((await ReadAsync(machine, "tty")).Single().Serial);
    }

    [TestMethod]
    public async Task Firmware_IsMissingAlsoWhenTheDriverRuns_ButOnlyForThisDriver()
    {
        // The port 2-1 had another device before. Its message is still in the log.
        AddUsb("2-1", "2-1_1.0", "ff", driver: "r8152");
        AddUsb("2-2", "2-2_1.0", "ff", driver: "other");
        _devices.KernelLog!.Messages =
        [
            .. Enumerable.Range(1, 5).Select(static number => $"r8152 2-1_1.0: Direct firmware load for rtl_nic/{number}.fw failed with error -2"),
            "r8152 2-1_1.0: Direct firmware load for rtl_nic/1.fw failed with error -2",
            "r8152 2-2_1.0: Direct firmware load for rtl_nic/1.fw failed with error -2",
        ];
        await using TestMachine machine = await _devices.StartAsync();
        DeviceEntry[] devices = await ReadAsync(machine, "usb");
        Assert.AreEqual("firmware is missing: rtl_nic/1.fw, rtl_nic/2.fw, rtl_nic/3.fw and 2 more", devices.Single(static device => device.Path.EndsWith("2-1_1.0", StringComparison.Ordinal)).Problem);
        Assert.IsNull(devices.Single(static device => device.Path.EndsWith("2-2_1.0", StringComparison.Ordinal)).Problem);
    }

    [TestMethod]
    [DataRow("ff", null, "no driver in this image", DisplayName = "Only the maker knows it")]
    [DataRow("ff", "usbhid", null, DisplayName = "A part that only the maker knows, beside one that works")]
    [DataRow("03", "usbhid", "no driver in this image", DisplayName = "A keyboard, beside one that works")]
    [DataRow("fe", null, null, DisplayName = "The update of its firmware")]
    public async Task Interface_WithoutADriver_CanBeAProblem(string interfaceClass, string? otherDriver, string? problem)
    {
        AddUsb("1-1", "1-1_1.0", interfaceClass, driver: null);
        if (otherDriver is not null) AddUsb("1-1", "1-1_1.1", "03", otherDriver);
        await using TestMachine machine = await _devices.StartAsync();
        DeviceEntry[] devices = await ReadAsync(machine, "usb");
        Assert.IsNull(devices.Single(static device => device.Path.EndsWith("/1-1", StringComparison.Ordinal)).Problem);
        Assert.AreEqual(problem, devices.Single(static device => device.Path.EndsWith("1-1_1.0", StringComparison.Ordinal)).Problem);
    }

    [TestMethod]
    public async Task Log_ThatDoesNotAnswer_DoesNotHoldTheDevicesUp()
    {
        AddCard("0000_00_1f.6", "0x8086", "0x15f3", "0x020000");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _devices.KernelLog!.BeforeAsync = async cancellationToken =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        var time = new FakeTimeProvider();
        await using TestMachine machine = await _devices.StartAsync(time);
        await WaitWithTimeAsync(time, machine.WaitForConditionAsync("devices.ready"));

        Task<DeviceEntry[]> devices = ReadAllAsync(machine);
        await WaitWithTimeAsync(time, asked.Task);
        Assert.AreEqual("no driver in this image", (await WaitWithTimeAsync(time, devices)).Single().Problem);
        Assert.Contains("The messages of the kernel cannot be read", string.Join('\n', _devices.Log));

        _devices.KernelLog.BeforeAsync = static _ => throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The log is damaged.");
        Assert.HasCount(1, await WaitWithTimeAsync(time, ReadAllAsync(machine)));
        Assert.Contains("The log is damaged.", string.Join('\n', _devices.Log));
    }

    [TestMethod]
    public async Task Machine_WithoutALog_StillKnowsItsDrivers()
    {
        _devices.KernelLog = null;
        AddCard("0000_00_1f.6", "0x8086", "0x15f3", "0x020000");
        await using TestMachine machine = await _devices.StartAsync();
        Assert.AreEqual("no driver in this image", (await ReadAllAsync(machine)).Single().Problem);
    }

    [TestMethod]
    public async Task OtherSubsystems_DoNotAskForTheLog()
    {
        // The input and the display ask while the machine starts, and must not wait for anything.
        _devices.Add("mouse", "input", "input/event1");
        await using TestMachine machine = await _devices.StartAsync();
        Assert.HasCount(1, await ReadAsync(machine, "input"));
        Assert.HasCount(1, await ReadAllAsync(machine));
        Assert.AreEqual(0, _devices.KernelLog!.Queries);
    }

    /// <summary>Whatever a service can watch has to fit into one message. The list is like the one of a PC with 32 processors and much at USB, where nothing has a driver.</summary>
    [TestMethod]
    public async Task Devices_OfALargePc_FitIntoAMessage()
    {
        for (int i = 0; i < 64; i++) AddCard($"0000_{i / 8:x2}_{i % 32:x2}.0", "0x8086", "0x15f3", "0x020000");
        for (int i = 0; i < 24; i++)
        {
            string port = $"3-{i / 4 + 1}.{i % 4 + 1}";
            for (int part = 0; part < 3; part++) AddUsb(port, $"{port}_1.{part}", "03", driver: null);
        }
        for (int i = 0; i < 40; i++)
        {
            string folder = $"pci0000_00/0000_00_14.0/usb3/3-{i % 6 + 1}/3-{i % 6 + 1}.{i % 4 + 1}/3-{i % 6 + 1}.{i % 4 + 1}_1.0/0003_046D_C52B.{i:X4}/input/input{i}";
            _devices.Add(folder, "input", attributes: [("name", $"A keyboard with a rather long name, number {i}"), ("id/vendor", "046d"), ("id/product", "c52b")]);
            _devices.Add($"{folder}/event{i}", "input", $"input/event{i}");
        }
        for (int i = 0; i < 8; i++)
        {
            for (int part = 0; part < 8; part++) _devices.Add($"pci0000_00/0000_00_1d.{i}/0000_0{i}_00.0/nvme/nvme{i}/nvme{i}n1/nvme{i}n1p{part}", "block", $"nvme{i}n1p{part}");
        }
        for (int i = 0; i < 32; i++) _devices.Add($"virtual/tty/tty{i}", "tty", $"tty{i}");

        await using TestMachine machine = await _devices.StartAsync();
        DeviceEntry[] all = await ReadAllAsync(machine);
        foreach (IGrouping<string, DeviceEntry> group in all.GroupBy(static device => device.Subsystem))
        {
            int bytes = JsonSerializer.SerializeToUtf8Bytes(group.ToArray(), DevicesJson.Default.DeviceEntryArray).Length;
            TestContext.WriteLine($"{group.Key}: {group.Count()} devices, {bytes / 1024.0:0.0} KiB");
            Assert.HasCount(group.Count(), await ReadAsync(machine, group.Key));
        }

        // The one who asks for hardware gets it piece by piece, however much it is.
        TestContext.WriteLine($"All: {all.Length} devices, {JsonSerializer.SerializeToUtf8Bytes(all, DevicesJson.Default.DeviceEntryArray).Length / 1024.0:0.0} KiB");
    }

    private void AddCard(string name, string vendor, string device, string deviceClass, string modalias = "pci:unknown") =>
        _devices.Add($"pci0000_00/{name}", "pci", modalias: modalias, attributes: [("vendor", vendor), ("device", device), ("class", deviceClass), ("modalias", modalias)]);

    private void AddUsb(string port, string part, string interfaceClass, string? driver)
    {
        string path = $"pci0000_00/0000_00_14.0/usb1/{port}";
        _devices.Add(path, "usb", attributes: [("idVendor", "046d"), ("idProduct", "c52b"), ("product", "A thing at USB")]);
        _devices.Add($"{path}/{part}", "usb", attributes: [("bInterfaceClass", interfaceClass), ("modalias", "usb:unknown")]);
        if (driver is not null) _devices.SetDriver($"{path}/{part}", driver);
    }

    private static string[] Describe(DeviceEntry[] devices) => [.. devices.Select(static device => $"{Path.GetFileName(device.Path)} | {device.Name} | {device.Problem}")];

    private static async Task<DeviceEntry[]> ReadAllAsync(TestMachine machine) => await machine.Open<IDevices>().ListAsync().ToArrayAsync().AsTask().WaitAsync(s_timeout);

    private static async Task<DeviceEntry[]> ReadAsync(TestMachine machine, string subsystem) => await machine.Open<IDevices>().WatchAsync(subsystem).FirstAsync().AsTask().WaitAsync(s_timeout);

    private static Task WaitWithTimeAsync(FakeTimeProvider time, Task task) => WaitWithTimeAsync(time, Task.Run(async () =>
    {
        await task;
        return true;
    }));

    /// <summary>Lets the time of the machine pass until a task has ended.</summary>
    private static async Task<T> WaitWithTimeAsync<T>(FakeTimeProvider time, Task<T> task)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (!task.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5, timeout.Token);
        }

        return await task;
    }
}
