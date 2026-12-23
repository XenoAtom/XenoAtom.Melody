// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.DevicesService.Tests;

/// <summary>The service in its real sandbox, with the devices of the VM and those that the test makes. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // The tests share the devices and the modules of the machine.
public sealed class DevicesSandboxTests
{
    private const string Ready = "devices.ready True";

    /// <summary>The driver of the SMBus controller, which each PC of QEMU has. Nothing else needs it here.</summary>
    private const string BusDriver = "i2c_i801";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private string[] _modules = [];

    public required TestContext TestContext { get; init; }

    [TestInitialize]
    public void RememberModules() => _modules = ReadModules();

    /// <summary>Unloads the drivers that the service loaded. Other tests of this machine begin without them.</summary>
    [TestCleanup]
    public void UnloadModules()
    {
        // The newest one is first, so what uses a module goes before it.
        foreach (string module in ReadModules().Except(_modules)) Shell($"rmmod {module}");
    }

    [TestMethod]
    public async Task Drivers_AreLoadedOnlyWithTheirSignature()
    {
        using var machine = new SandboxMachine();
        string driver = Shell("find /lib/modules -name 'i2c-i801.ko.gz'");
        Shell($"rmmod {BusDriver} 2>/dev/null; cp {driver} /tmp/signed.ko.gz && gzip -dc {driver} > /tmp/signed.ko && head -c $(($(stat -c %s /tmp/signed.ko) - 600)) /tmp/signed.ko | gzip > {driver}");
        try
        {
            await using (SandboxedService service = await StartAsync(machine))
            {
                Assert.IsFalse(Directory.Exists($"/sys/module/{BusDriver}"), "The kernel must refuse a module without a signature.");
                Assert.IsNotEmpty(await ReadAsync(await OpenAsync(service), "pci"));
            }

            Shell($"cp /tmp/signed.ko.gz {driver}");
            await using (SandboxedService service = await StartAsync(machine))
            {
                Assert.IsTrue(Directory.Exists($"/sys/module/{BusDriver}"));
                DeviceEntry[] devices = await ReadAsync(await OpenAsync(service), "pci");
                foreach (DeviceEntry device in devices) TestContext.WriteLine(device.ToString());
                Assert.AreEqual("i801_smbus", devices.Single(static device => device.Id == "pci:8086:2930").Driver);
            }
        }
        finally
        {
            Shell($"cp /tmp/signed.ko.gz {driver}; rm -f /tmp/signed.ko /tmp/signed.ko.gz");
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

        using (OwnedFd mouse = CreateInput("melody test one"))
        {
            DeviceEntry entry = await WaitForAsync(states, "melody test one");
            string file = $"/dev/{entry.File}";
            Assert.AreEqual("660 0 97", Shell($"stat -c '%a %u %g' {file}"));
            Assert.AreEqual("input:1234:5678", entry.Id);
            Assert.AreEqual(file, Shell($"readlink -f /dev/char/{Shell($"cat /sys{entry.Path}/dev")}"));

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
        OwnedFd one = CreateInput("melody test old"), two = CreateInput("melody test old");
        string[] numbers;
        await using (SandboxedService service = await StartAsync(machine))
        {
            numbers = [.. (await ReadAsync(await OpenAsync(service), "input")).Where(static device => device.Name == "melody test old" && device.File is not null).Select(static device => Shell($"cat /sys{device.Path}/dev"))];
            Assert.HasCount(2, numbers);
            foreach (string number in numbers) Assert.IsNotNull(new FileInfo($"/dev/char/{number}").LinkTarget);
            service.Supervised.KillGroup();
            await service.WaitForExitAsync();
        }

        // Only the kernel is there now, so the new file belongs to root alone.
        one.Dispose();
        two.Dispose();
        using OwnedFd mouse = CreateInput("melody test new");
        await using (SandboxedService service = await StartAsync(machine))
        {
            DeviceEntry[] devices = await ReadAsync(await OpenAsync(service), "input");
            Assert.IsFalse(devices.Any(static device => device.Name == "melody test old"));
            DeviceEntry entry = devices.Single(static device => device.Name == "melody test new" && device.File is not null);
            Assert.AreEqual("660 0 97", Shell($"stat -c '%a %u %g' /dev/{entry.File}"));

            // The new one has the number of one of them, and the link of the other one is gone.
            string own = Shell($"cat /sys{entry.Path}/dev");
            foreach (string number in numbers) Assert.AreEqual(number == own, new FileInfo($"/dev/char/{number}").LinkTarget is not null, $"{number}, the new one is {own}");
            Assert.Contains(own, numbers);
        }
    }

    private static string[] ReadModules() => OperatingSystem.IsLinux() ? [.. File.ReadLines("/proc/modules").Select(static line => line.Split(' ')[0])] : [];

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

    /// <summary>Makes a keyboard with one key. It is gone when the descriptor is closed.</summary>
    private static OwnedFd CreateInput(string name)
    {
        Shell("modprobe uinput");
        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec);
        OwnedFd device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/uinput"u8, in how).ThrowIfError("open uinput");
        using FdLease lease = device.Borrow();
        LinuxIoctl.Invoke(lease.Fd, LinuxIoctl.IoW((byte)'U', 100, sizeof(int)), 1).ThrowIfError("UI_SET_EVBIT"); // EV_KEY
        LinuxIoctl.Invoke(lease.Fd, LinuxIoctl.IoW((byte)'U', 101, sizeof(int)), 30).ThrowIfError("UI_SET_KEYBIT"); // KEY_A

        // struct uinput_user_dev: the name, the bus, the vendor, the product, the version, and what this device does not have.
        byte[] description = new byte[80 + (4 * sizeof(ushort)) + sizeof(int) + (4 * 64 * sizeof(int))];
        Encoding.UTF8.GetBytes(name, description);
        BitConverter.TryWriteBytes(description.AsSpan(80), (ushort)6); // BUS_VIRTUAL
        BitConverter.TryWriteBytes(description.AsSpan(82), (ushort)0x1234);
        BitConverter.TryWriteBytes(description.AsSpan(84), (ushort)0x5678);
        Assert.AreEqual(description.Length, LinuxIO.Write(lease.Fd, description).ThrowIfError("write uinput"));
        LinuxIoctl.Invoke(lease.Fd, LinuxIoctl.Io((byte)'U', 1)).ThrowIfError("UI_DEV_CREATE");
        return device;
    }

    private static string Shell(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, command);
        return output.Trim();
    }
}
