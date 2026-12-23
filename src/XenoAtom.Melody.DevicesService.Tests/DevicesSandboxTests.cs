// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.DevicesService.Tests;

/// <summary>The service in its real sandbox, with the devices of the VM and those that the test makes. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // The tests share the devices and the modules of the machine.
public sealed class DevicesSandboxTests
{
    private const string Ready = "devices.ready True";

    /// <summary>A driver of a device that the machine of QEMU has, and that nothing else needs here: the SMBus controller of a PC, or the watchdog of an Arm machine.</summary>
    private static readonly (string Module, string File, string Device, string Name) s_driver = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? ("i6300esb", "i6300esb.ko.gz", "pci:8086:25ab", "i6300ESB timer")
        : ("i2c_i801", "i2c-i801.ko.gz", "pci:8086:2930", "i801_smbus");

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly LoadedModules _modules = new();

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void UnloadModules() => _modules.Dispose();

    [TestMethod]
    public async Task Drivers_AreLoadedOnlyWithTheirSignature()
    {
        using var machine = new SandboxMachine();
        string driver = SandboxMachine.Shell($"find /lib/modules -name '{s_driver.File}'");
        SandboxMachine.Shell($"rmmod {s_driver.Module} 2>/dev/null; cp {driver} /tmp/signed.ko.gz && gzip -dc {driver} > /tmp/signed.ko && head -c $(($(stat -c %s /tmp/signed.ko) - 600)) /tmp/signed.ko | gzip > {driver}");
        try
        {
            await using (SandboxedService service = await StartAsync(machine))
            {
                Assert.IsFalse(Directory.Exists($"/sys/module/{s_driver.Module}"), "The kernel must refuse a module without a signature.");
                Assert.IsNotEmpty(await ReadAsync(await OpenAsync(service), "pci"));
            }

            SandboxMachine.Shell($"cp /tmp/signed.ko.gz {driver}");
            await using (SandboxedService service = await StartAsync(machine))
            {
                Assert.IsTrue(Directory.Exists($"/sys/module/{s_driver.Module}"));

                // The command line of this machine has i2c-i801.disable_features=0x10. The watchdog has no option that can be read.
                if (RuntimeInformation.ProcessArchitecture == Architecture.X64) Assert.AreEqual("16", SandboxMachine.Shell("cat /sys/module/i2c_i801/parameters/disable_features"));
                DeviceEntry[] devices = await ReadAsync(await OpenAsync(service), "pci");
                foreach (DeviceEntry device in devices) TestContext.WriteLine(device.ToString());
                Assert.AreEqual(s_driver.Name, devices.Single(static device => device.Id == s_driver.Device).Driver);
            }
        }
        finally
        {
            SandboxMachine.Shell($"cp /tmp/signed.ko.gz {driver}; rm -f /tmp/signed.ko /tmp/signed.ko.gz");
        }
    }

    [TestMethod]
    public async Task DeviceFile_HasItsOwnerAndMode_AndTheServiceCannotOpenIt()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService service = await StartAsync(machine);
        IDevices client = await OpenAsync(service);
        await using IAsyncEnumerator<DeviceEntry[]> states = client.WatchAsync("input").GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(s_timeout));

        using (UinputDevice keyboard = CreateInput("melody test one"))
        {
            DeviceEntry entry = await WaitForAsync(states, "melody test one");
            string file = $"/dev/{entry.File}";
            Assert.AreEqual("660 0 97", SandboxMachine.Shell($"stat -c '%a %u %g' {file}"));
            Assert.AreEqual("input:1234:5678", entry.Id);
            Assert.AreEqual(file, SandboxMachine.Shell($"readlink -f /dev/char/{SandboxMachine.Shell($"cat /sys{entry.Path}/dev")}"));

            // Its mount of /dev opens no device, not even for root. The one of the machine does.
            File.OpenHandle(file).Dispose();
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => File.OpenHandle($"/proc/{service.Supervised.Pid}/root{file}").Dispose());
        }

        do Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(s_timeout));
        while (states.Current.Any(static device => device.Name == "melody test one"));
    }

    [TestMethod]
    public async Task NextInstance_FindsWhatHappenedWithoutTheService()
    {
        using var machine = new SandboxMachine();
        UinputDevice one = CreateInput("melody test old"), two = CreateInput("melody test old");
        string[] numbers;
        await using (SandboxedService service = await StartAsync(machine))
        {
            numbers = [.. (await ReadAsync(await OpenAsync(service), "input")).Where(static device => device.Name == "melody test old" && device.File is not null).Select(static device => SandboxMachine.Shell($"cat /sys{device.Path}/dev"))];
            Assert.HasCount(2, numbers);
            foreach (string number in numbers) Assert.IsNotNull(new FileInfo($"/dev/char/{number}").LinkTarget);
            service.Supervised.KillGroup();
            await service.WaitForExitAsync();
        }

        // Only the kernel is there now, so the new file belongs to root alone.
        one.Dispose();
        two.Dispose();
        using UinputDevice keyboard = CreateInput("melody test new");
        await using (SandboxedService service = await StartAsync(machine))
        {
            DeviceEntry[] devices = await ReadAsync(await OpenAsync(service), "input");
            Assert.IsFalse(devices.Any(static device => device.Name == "melody test old"));
            DeviceEntry entry = devices.Single(static device => device.Name == "melody test new" && device.File is not null);
            Assert.AreEqual("660 0 97", SandboxMachine.Shell($"stat -c '%a %u %g' /dev/{entry.File}"));

            // The new one has the number of one of them, and the link of the other one is gone.
            string own = SandboxMachine.Shell($"cat /sys{entry.Path}/dev");
            foreach (string number in numbers) Assert.AreEqual(number == own, new FileInfo($"/dev/char/{number}").LinkTarget is not null, $"{number}, the new one is {own}");
            Assert.Contains(own, numbers);
        }
    }

    /// <summary>Starts the service with what its <c>service.json</c> asks for, and waits for its condition.</summary>
    private async Task<SandboxedService> StartAsync(SandboxMachine machine)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        long start = Stopwatch.GetTimestamp();
        SandboxedService service = machine.Spawn(manifest, new ServiceRule { Id = manifest.Id, Uid = 903, KernelRights = [KernelRight.LoadModules, KernelRight.ManageDevices] });
        try
        {
            await service.StartAsync();
            TimeSpan started = Stopwatch.GetElapsedTime(start);
            while (!service.Conditions.Contains(Ready))
            {
                Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));
                await Task.Delay(2);
            }

            TestContext.WriteLine($"The service started in {started.TotalMilliseconds:0} ms, and devices.ready came after {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms.");
            return service;
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    private static Task<IDevices> OpenAsync(SandboxedService service) => service.OpenAsync<IDevices>("melody.devices", []);

    private static async Task<DeviceEntry[]> ReadAsync(IDevices client, string subsystem) => await client.WatchAsync(subsystem).FirstAsync().AsTask().WaitAsync(s_timeout);

    /// <summary>Waits for the file of an input device.</summary>
    private static async Task<DeviceEntry> WaitForAsync(IAsyncEnumerator<DeviceEntry[]> states, string name)
    {
        while (true)
        {
            Assert.IsTrue(await states.MoveNextAsync().AsTask().WaitAsync(s_timeout));
            if (states.Current.FirstOrDefault(device => device.Name == name && device.File is not null) is { } device) return device;
        }
    }

    /// <summary>Makes a keyboard with one key. It is gone when it is disposed.</summary>
    private static UinputDevice CreateInput(string name) => new(name, [30]);
}
