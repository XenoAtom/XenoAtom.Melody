// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.DevicesService.Tests;

/// <summary>The service with its loop and its clients, on a machine of folders.</summary>
[TestClass]
public sealed class DevicesServiceTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly FakeDevices _devices = new();

    [TestCleanup]
    public void Cleanup() => _devices.Dispose();

    [TestMethod]
    public async Task FirstPass_LoadsTheDriversAndSetsTheFiles()
    {
        _devices.Add("pci/controller", "pci", modalias: "test:disk", attributes: [("vendor", "0x8086"), ("device", "0x15f3")]);
        _devices.Add("pci/controller/sda", "block", "sda", attributes: [("device/model", "A disk")]);
        _devices.Add("pci/controller/sda/sda1", "block", "sda1");
        _devices.Add("mouse/event3", "input", "input/event3", modalias: "test:mouse");
        _devices.Add("virtual/null", "mem", "null");
        await using TestMachine machine = await _devices.StartAsync();
        IDevices client = machine.Open<IDevices>();

        CollectionAssert.AreEqual(new DeviceEntry[]
        {
            new("/devices/mouse/event3", "input", null, null, null, "input/event3"),
            new("/devices/pci/controller", "pci", "Ethernet Controller I225-V", "pci:8086:15f3", null, null),
            new("/devices/pci/controller/sda", "block", "A disk", null, null, "sda"),
            new("/devices/pci/controller/sda/sda1", "block", null, null, null, "sda1"),
            new("/devices/virtual/null", "mem", null, null, null, "null"),
        }, await ReadAllAsync(client));
        await machine.WaitForConditionAsync("devices.ready");
        CollectionAssert.AreEquivalent(new[] { "disk", "mouse" }, _devices.Loaded.ToArray());
        Assert.AreEqual("660 0:97", _devices.Files["input/event3"]);
        Assert.AreEqual("660 0:6", _devices.Files["sda1"]);
        Assert.Contains("Found 5 devices in ", Log);
        Assert.DoesNotContain("Failed to apply", Log);
    }

    [TestMethod]
    public async Task Event_ShowsADeviceWithItsFile_AndAChangeShowsItAgain()
    {
        await using TestMachine machine = await _devices.StartAsync();
        await using Watch watch = Open(machine, "input");
        Assert.IsEmpty(await watch.NextAsync());

        _devices.Plug("mouse/event3", "input", "input/event3", "test:mouse", ("name", "A mouse"));
        Assert.AreEqual(new DeviceEntry("/devices/mouse/event3", "input", "A mouse", null, null, "input/event3"), (await watch.NextAsync()).Single());
        Assert.AreEqual("660 0:97", _devices.Files["input/event3"]);
        CollectionAssert.AreEqual(new[] { "mouse" }, _devices.Loaded.ToArray());

        // Nothing is different in the entry, but something is in the device. The kernel also tells when a driver lets it go.
        foreach (string action in new[] { "change", "unbind" })
        {
            _devices.Kernel.Send(action, "/devices/mouse/event3", "input/event3");
            Assert.HasCount(1, await watch.NextAsync());
        }
    }

    [TestMethod]
    public async Task Device_ThatGoes_IsInNoState()
    {
        _devices.Add("one", "input", "input/event1");
        _devices.Add("two", "input", "input/event2");
        await using TestMachine machine = await _devices.StartAsync();
        await using Watch watch = Open(machine, "input");
        Assert.HasCount(2, await watch.NextAsync());

        _devices.Remove("one");
        _devices.Kernel.Send("remove", "/devices/one", "input/event1");
        Assert.AreEqual("/devices/two", (await watch.NextAsync()).Single().Path);
        _devices.Remove("two");
        _devices.Kernel.Send("remove", "/devices/two", "input/event2");
        Assert.IsEmpty(await watch.NextAsync());
        Assert.IsEmpty(await ReadAllAsync(machine.Open<IDevices>()));
    }

    [TestMethod]
    public async Task LostEvents_AreReadFromSysfs()
    {
        _devices.Add("old", "input", "input/event1");
        _devices.Add("card", "drm", "dri/card0");
        await using TestMachine machine = await _devices.StartAsync();
        await using Watch input = Open(machine, "input"), drm = Open(machine, "drm");
        Assert.HasCount(1, await input.NextAsync());
        Assert.HasCount(1, await drm.NextAsync());

        _devices.Remove("old");
        _devices.Add("new", "input", "input/event2", "test:mouse");
        _devices.Kernel.Fail(LinuxError.NoBufferSpace);
        Assert.AreEqual("input/event2", (await input.NextAsync()).Single().File);
        Assert.AreEqual("660 0:97", _devices.Files["input/event2"]);
        Assert.Contains("mouse", _devices.Loaded);
        // A lost event can be a change of any device, such as a monitor that was plugged into the card.
        Assert.HasCount(1, await drm.NextAsync());

        // The next loss has to wait for a second, and no event comes that would remind the service of it.
        _devices.Add("later", "input", "input/event3");
        _devices.Kernel.Fail(LinuxError.NoBufferSpace);
        await WaitUntilAsync(() => _devices.Kernel.Waiting == 0);
        _devices.Kernel.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.HasCount(2, await input.NextAsync());
    }

    [TestMethod]
    public async Task Subsystems_AreWatchedApart()
    {
        await using TestMachine machine = await _devices.StartAsync();
        await using Watch input = Open(machine, "input"), block = Open(machine, "block");
        Assert.IsEmpty(await input.NextAsync());
        Assert.IsEmpty(await block.NextAsync());

        ValueTask<DeviceEntry[]> nextInput = input.NextAsync();
        for (int i = 0; i < 3; i++)
        {
            _devices.Plug($"disk{i}", "block", $"sd{i}");
            Assert.HasCount(i + 1, await block.NextAsync());
        }

        Assert.IsFalse(nextInput.IsCompleted);
        _devices.Plug("mouse", "input", "input/event1");
        Assert.HasCount(1, await nextInput);

        // What is no device: a module, and a queue of a network card.
        _devices.Kernel.Send("add", "/module/disk", null, subsystem: "module");
        _devices.Kernel.Send("add", "/devices/net/eth0/queues/rx-0", null, subsystem: "queues");
        _devices.Plug("disk3", "block", "sd3");
        Assert.HasCount(4, await block.NextAsync());
        Assert.HasCount(5, await ReadAllAsync(machine.Open<IDevices>()));
    }

    [TestMethod]
    public async Task Message_HasALimit()
    {
        string name = new('é', 500);
        for (int i = 0; i < 40; i++) _devices.Add($"disk{i:00}", "block", $"sd{i}", attributes: ("model", name));
        // Long paths reach the limit with few devices. Many would take so long on a busy computer that the first pass reaches its own limit.
        string folder = new('p', 200);
        for (int i = 0; i < 300; i++) _devices.Add($"{folder}{i:000}", "tty", $"tty{i}");
        await using TestMachine machine = await _devices.StartAsync();

        // The texts are cut, and all disks fit.
        await using Watch block = Open(machine, "block");
        DeviceEntry[] disks = await block.NextAsync();
        Assert.HasCount(40, disks);
        Assert.AreEqual(new string('é', DeviceReader.MaxNameLength), disks[0].Name);

        await using Watch tty = Open(machine, "tty");
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await tty.NextAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, refused.Code);
        Assert.Contains("300 devices of 'tty'", refused.Message);
        Assert.HasCount(340, await ReadAllAsync(machine.Open<IDevices>()));
    }

    [TestMethod]
    public async Task SlowClient_HoldsNothingUp_AndGetsTheLastState()
    {
        const int Count = 40;
        await using TestMachine machine = await _devices.StartAsync();
        await using Watch slow = Open(machine, "input"), fast = Open(machine, "input");
        Assert.IsEmpty(await slow.NextAsync());
        Assert.IsEmpty(await fast.NextAsync());
        for (int i = 1; i <= Count; i++)
        {
            _devices.Plug($"mouse{i}", "input", $"input/event{i}");
            Assert.HasCount(i, await fast.NextAsync());
        }

        int states = 0, last;
        do
        {
            last = (await slow.NextAsync()).Length;
            states++;
        }
        while (last < Count);
        Assert.IsLessThan(Count, states);
    }

    [TestMethod]
    [DataRow(null, false, "disk simpledrm", DisplayName = "No card has the screen")]
    [DataRow(null, true, "disk", DisplayName = "The driver of a card takes the screen")]
    [DataRow("simple-framebuffer", false, "disk", DisplayName = "The kernel has the driver built in")]
    public async Task ScreenOfTheFirmware_GetsItsDriver_AfterThoseOfTheCards(string? driver, bool hasCard, string expected)
    {
        const string Screen = "platform/simple-framebuffer.0";
        _devices.Add(Screen, "platform", modalias: "platform:simple-framebuffer");
        if (driver is not null) _devices.SetDriver(Screen, driver);
        _devices.Add("pci/controller", "pci", modalias: "test:disk");
        if (hasCard)
        {
            _devices.Drivers["disk"] = () =>
            {
                _devices.Remove(Screen);
                return LinuxResult.Success;
            };
        }

        await using TestMachine machine = await _devices.StartAsync();
        await machine.WaitForConditionAsync("devices.ready");
        Assert.AreEqual(expected, string.Join(' ', _devices.Loaded));
    }

    [TestMethod]
    public async Task Driver_ThatHangs_DoesNotHoldTheOthersUp()
    {
        using var end = new ManualResetEventSlim();
        _devices.DriverLimit = TimeSpan.FromMilliseconds(200);
        _devices.Drivers["hanging"] = () =>
        {
            end.Wait();
            return LinuxResult.Success;
        };
        _devices.Drivers["unsigned"] = static () => new LinuxError(129);
        _devices.Add("a", "pci", modalias: "test:hanging");
        _devices.Add("b", "pci", modalias: "test:unsigned");
        _devices.Add("c", "pci", modalias: "test:mouse");
        await using (TestMachine machine = await _devices.StartAsync())
        {
            await machine.WaitForConditionAsync("devices.ready");
            Assert.Contains("mouse", _devices.Loaded);
            Assert.Contains("The driver 'hanging.ko' has not started in 0.2 s.", Log);
            Assert.Contains("unsigned.ko", Log);

            // Another device with this driver does not wait for it again, and gets it when it ends.
            _devices.Plug("d", "pci", modalias: "test:hanging");
            await WaitUntilAsync(() => _devices.Kernel.Waiting == 0);
            Assert.HasCount(4, await ReadAllAsync(machine.Open<IDevices>(), 4));
            Assert.AreEqual(1, _devices.Loaded.Count(static name => name == "hanging"));
            end.Set();
            await WaitUntilAsync(() => Log.Contains("The driver 'hanging.ko' ended its start after", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task FirstPass_HasALimit()
    {
        using var end = new ManualResetEventSlim();
        _devices.DriverLimit = Timeout.InfiniteTimeSpan;
        _devices.Drivers["hanging"] = () =>
        {
            end.Wait();
            return LinuxResult.Success;
        };
        _devices.Add("a", "pci", modalias: "test:hanging");
        _devices.Add("mouse", "input", "input/event1");
        var time = new FakeTimeProvider();
        try
        {
            await using TestMachine machine = await _devices.StartAsync(time);
            Task<DeviceEntry[]> devices = ReadAllAsync(machine.Open<IDevices>());
            await WaitUntilAsync(() => _devices.Loaded.Contains("hanging"));
            time.Advance(DevicesService.FirstPassLimit - TimeSpan.FromMilliseconds(1));
            await Task.Delay(50);
            Assert.IsFalse(machine.GetCondition("devices.ready"));
            Assert.IsFalse(devices.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(1));
            await machine.WaitForConditionAsync("devices.ready");
            Assert.Contains("did not end in 8 s, and goes on. These drivers have not started: hanging.ko.", Log);
            // What was there before has its owner and mode.
            Assert.HasCount(2, await devices);
            Assert.AreEqual("660 0:97", _devices.Files["input/event1"]);

            // What the driver finds when it goes on comes as an event.
            _devices.Plug("a/disk", "block", "sda");
            end.Set();
            Assert.HasCount(3, await ReadAllAsync(machine.Open<IDevices>(), 3));
        }
        finally
        {
            end.Set();
        }
    }

    [TestMethod]
    public async Task NextInstance_SeesWhatHappenedMeanwhile()
    {
        _devices.Add("one", "input", "input/event1");
        await using TestMachine machine = await _devices.StartAsync();
        Assert.HasCount(1, await ReadAllAsync(machine.Open<IDevices>()));

        _devices.Remove("one");
        _devices.Add("two", "input", "input/event1", "test:mouse");
        _devices.Files.Clear();
        _devices.OpenNewSocket();
        await machine.RestartAsync();
        Assert.AreEqual("/devices/two", (await ReadAllAsync(machine.Open<IDevices>())).Single().Path);
        Assert.AreEqual("660 0:97", _devices.Files["input/event1"]);
        Assert.Contains("mouse", _devices.Loaded);
    }

    private string Log => string.Join('\n', _devices.Log);

    private static async Task<DeviceEntry[]> ReadAllAsync(IDevices client) => await client.ListAsync().ToArrayAsync().AsTask().WaitAsync(s_timeout);

    /// <summary>Reads the devices until there are so many.</summary>
    private static async Task<DeviceEntry[]> ReadAllAsync(IDevices client, int count)
    {
        DeviceEntry[] devices = [];
        await WaitUntilAsync(async () => (devices = await ReadAllAsync(client)).Length == count);
        return devices;
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (!await condition()) await Task.Delay(5, timeout.Token);
    }

    private static Watch Open(TestMachine machine, string subsystem) => new(machine.Open<IDevices>().WatchAsync(subsystem));

    private sealed class Watch(IAsyncEnumerable<DeviceEntry[]> states) : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<DeviceEntry[]> _states = states.GetAsyncEnumerator();

        internal async ValueTask<DeviceEntry[]> NextAsync()
        {
            Assert.IsTrue(await _states.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            return _states.Current;
        }

        public ValueTask DisposeAsync() => _states.DisposeAsync();
    }
}
