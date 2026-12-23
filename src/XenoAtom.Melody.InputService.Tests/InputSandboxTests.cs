// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Services.Tests;
using static XenoAtom.Melody.InputService.Tests.Waiting;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>The service in its real sandbox, with devices that the test plugs in. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // The tests share the devices of the machine.
public sealed class InputSandboxTests
{
    private const int KeyB = 48;

    private readonly LoadedModules _modules = new();
    private readonly FakeDevices _devices = new();
    private readonly FakeServices _services = new();

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void UnloadModules() => _modules.Dispose();

    [TestMethod]
    public async Task Devices_ThatArePluggedIn_AreRead_AndNobodyElseGetsTheirEvents()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService service = await StartAsync(machine);
        IInput input = await OpenAsync(service);
        await using EventReader reader = await EventReader.OpenAsync(input);
        Assert.IsEmpty(await input.ListDevicesAsync());

        using UinputDevice keyboard = CreateKeyboard();
        string keyboardFile = Announce("melody keyboard");
        InputDevice device = (await WaitForDevicesAsync(input, 1)).Single();
        Assert.AreEqual(new InputDevice(1, "melody keyboard", keyboardFile, "keyboard"), device);
        using OwnedFd other = OpenDevice(keyboardFile);
        keyboard.Change(Codes.KeyLeftShift, isDown: true);
        Tap(keyboard, Codes.KeyA);
        keyboard.Change(Codes.KeyLeftShift, isDown: false);
        Assert.AreEqual("A", await reader.ReadTextAsync(1));

        // The light needs the right to write.
        Tap(keyboard, Codes.KeyCapsLock);
        await WaitUntilAsync(() => HasLight(other, Codes.LightCapsLock));
        await reader.NextAsync(2);
        Assert.AreEqual(LinuxError.TryAgain, ReadEvents(other).Error, "The console of the kernel would get them too.");

        using var tablet = new UinputDevice("melody tablet", [Codes.ButtonLeft, Codes.Touch], axes: [Codes.AbsX, Codes.AbsY]);
        string tabletFile = Announce("melody tablet");
        await WaitUntilAsync(async () => (await input.ListDevicesAsync()).Any(device => device == new InputDevice(2, "melody tablet", tabletFile, "tablet")));
        tablet.Send((EvdevEventType.Abs, Codes.AbsX, UinputDevice.AxisMaximum), (EvdevEventType.Abs, Codes.AbsY, 0), (EvdevEventType.Key, Codes.Touch, 1));
        tablet.Change(Codes.Touch, isDown: false);
        InputEvent[] expected = [new(2, Pointer: new PointerEvent(1, 0)), new(2, Button: new ButtonEvent(PointerButton.Left, true)), new(2, Button: new ButtonEvent(PointerButton.Left, false))];
        CollectionAssert.AreEqual(expected, await reader.NextAsync(3));

        // Without the service, the same reader gets them.
        service.Supervised.KillGroup();
        await service.WaitForExitAsync();
        Tap(keyboard, Codes.KeyA);
        Assert.IsTrue(ReadEvents(other).IsSuccess);
    }

    [TestMethod]
    public async Task Keyboard_ThatIsUnplugged_ReleasesItsKeys()
    {
        using var machine = new SandboxMachine();
        using UinputDevice keyboard = CreateKeyboard();
        Announce("melody keyboard");
        await using SandboxedService service = await StartAsync(machine);
        IInput input = await OpenAsync(service);
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);
        keyboard.Change(Codes.KeyLeftCtrl, isDown: true);
        keyboard.Change(Codes.KeyA, isDown: true);
        await reader.NextAsync(2);

        // Nobody tells the service but the kernel. It also releases the keys itself, in another order than the service: what comes first depends on when the service reads.
        keyboard.Dispose();
        InputEvent[] released = await reader.NextAsync(2);
        CollectionAssert.AreEquivalent(new[] { (Codes.KeyA, false), (Codes.KeyLeftCtrl, false) }, released.Select(static value => (value.Key!.Code, value.Key.IsDown)).ToArray());
        await WaitForDevicesAsync(input, 0);

        using UinputDevice next = CreateKeyboard();
        Announce("melody keyboard");
        Assert.AreEqual(2, (await WaitForDevicesAsync(input, 1)).Single().Id);
        Tap(next, Codes.KeyA);
        Assert.AreEqual("a", await reader.ReadTextAsync(1));
    }

    [TestMethod]
    public async Task EventsThatTheKernelDrops_LeaveNoKeyDown()
    {
        const int Taps = 1000;
        using var machine = new SandboxMachine();
        using UinputDevice keyboard = CreateKeyboard();
        Announce("melody keyboard");
        await using SandboxedService service = await StartAsync(machine);
        IInput input = await OpenAsync(service);
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);
        keyboard.Change(Codes.KeyA, isDown: true);
        await reader.NextAsync();

        // The kernel keeps few events for a service that does not read.
        SandboxMachine.Shell($"kill -STOP {service.Supervised.Pid}");
        await WaitUntilAsync(() => service.ReadStat()[0] == "T");
        for (int i = 0; i < Taps; i++) Tap(keyboard, KeyB);
        keyboard.Change(Codes.KeyA, isDown: false);
        SandboxMachine.Shell($"kill -CONT {service.Supervised.Pid}");

        var down = new HashSet<int> { Codes.KeyA };
        int count = 0;
        while (down.Contains(Codes.KeyA)) await ReadAsync();
        Assert.IsLessThan(2 * Taps, count, "The kernel has dropped nothing, so this tests nothing.");
        Tap(keyboard, Codes.KeyEnter);
        while (await ReadAsync() is not { Code: Codes.KeyEnter, IsDown: false })
        {
        }

        Assert.IsEmpty(down);

        async Task<KeyEvent> ReadAsync()
        {
            KeyEvent key = (await reader.NextAsync()).Key!;
            Assert.IsTrue(key.IsDown ? down.Add(key.Code) : down.Remove(key.Code));
            count++;
            return key;
        }
    }

    [TestMethod]
    public async Task EventsThatTheKernelDrops_DoNotMoveThePointer_AndTheFingersAreKnown()
    {
        using var machine = new SandboxMachine();
        using var touchpad = new UinputTouchpad("melody touchpad");
        Announce("melody touchpad");
        await using SandboxedService service = await StartAsync(machine);
        IInput input = await OpenAsync(service);
        Assert.AreEqual("touchpad", (await WaitForDevicesAsync(input, 1)).Single().Kind);
        await service.WaitForMessageAsync("100 x 60 mm, 5 slots, the pad is the button.");
        await using EventReader reader = await EventReader.OpenAsync(input);

        // The kernel keeps few events for a service that does not read. If it kept these, the pointer would move.
        SandboxMachine.Shell($"kill -STOP {service.Supervised.Pid}");
        await WaitUntilAsync(() => service.ReadStat()[0] == "T");
        touchpad.Begin();
        touchpad.Touch(0, 10, 10);
        touchpad.Slide(0.05, 0, 1500, milliseconds: 1);
        touchpad.Touch(1, 70, 10);
        touchpad.Press();
        SandboxMachine.Shell($"kill -CONT {service.Supervised.Pid}");

        // It is the right button, because the slots say that there are two fingers.
        Assert.AreEqual(new InputEvent(1, Button: new ButtonEvent(PointerButton.Right, true)), await reader.NextAsync());
        touchpad.Release();
        Assert.AreEqual(new InputEvent(1, Button: new ButtonEvent(PointerButton.Right, false)), await reader.NextAsync());

        // They have pressed the pad, so their first 2 mm move nothing. A place that nobody has read would be 10 mm away.
        touchpad.Wait(200);
        touchpad.Slide(0, 0.5, 14);
        touchpad.Lift(1);
        touchpad.Lift(0);
        touchpad.Touch(0, 90, 10);
        touchpad.Lift(0);
        double scrolled = 0;
        InputEvent value;
        while ((value = await reader.NextAsync()).Scroll is { } scroll) scrolled += scroll.Y;
        Assert.AreEqual(-1, scrolled, 1e-6);
        Assert.AreEqual(new ButtonEvent(PointerButton.Left, true), value.Button);
        Assert.AreEqual(new ButtonEvent(PointerButton.Left, false), (await reader.NextAsync()).Button);
    }

    [TestMethod]
    public async Task PowerButton_SwitchesTheMachineOff_AlsoWhenNobodyReads()
    {
        using var machine = new SandboxMachine();
        using var button = new UinputDevice("melody power button", [Codes.KeyPower]);
        Announce("melody power button");
        await using SandboxedService service = await StartAsync(machine);
        Assert.AreEqual("buttons", (await WaitForDevicesAsync(await OpenAsync(service), 1)).Single().Kind);
        Assert.AreEqual(0, _services.PowerOffs);
        button.Change(Codes.KeyPower, isDown: true);
        await WaitUntilAsync(() => _services.PowerOffs == 1);
    }

    [TestMethod]
    public async Task NextInstance_TakesTheDevicesAgain_AndNoKeyHangs()
    {
        using var machine = new SandboxMachine();
        using UinputDevice keyboard = CreateKeyboard();
        Announce("melody keyboard");
        await using (SandboxedService service = await StartAsync(machine))
        {
            IInput input = await OpenAsync(service);
            await WaitForDevicesAsync(input, 1);
            await using EventReader reader = await EventReader.OpenAsync(input);
            keyboard.Change(Codes.KeyLeftShift, isDown: true);
            keyboard.Change(Codes.KeyA, isDown: true);
            await reader.NextAsync(2);
            service.Supervised.KillGroup();
            await service.WaitForExitAsync();
        }

        keyboard.Change(Codes.KeyA, isDown: false);
        await using (SandboxedService service = await StartAsync(machine))
        {
            IInput input = await OpenAsync(service);
            await WaitForDevicesAsync(input, 1);
            await using EventReader reader = await EventReader.OpenAsync(input);
            Tap(keyboard, KeyB);
            keyboard.Change(Codes.KeyLeftShift, isDown: false);
            Tap(keyboard, KeyB);
            KeyEvent[] keys = [.. (await reader.NextAsync(5)).Select(static value => value.Key!)];
            CollectionAssert.AreEqual(new[] { (KeyB, "B"), (KeyB, null), (Codes.KeyLeftShift, null), (KeyB, "b"), (KeyB, null) }, keys.Select(static key => (key.Code, key.Text)).ToArray());
        }
    }

    [TestMethod]
    public async Task NextInstance_HasTheLocksOfTheLights()
    {
        using var machine = new SandboxMachine();
        using UinputDevice keyboard = CreateKeyboard();
        using OwnedFd other = OpenDevice(Announce("melody keyboard"));
        await using (SandboxedService service = await StartAsync(machine))
        {
            await WaitForDevicesAsync(await OpenAsync(service), 1);
            Tap(keyboard, Codes.KeyCapsLock);
            await WaitUntilAsync(() => HasLight(other, Codes.LightCapsLock));
            service.Supervised.KillGroup();
            await service.WaitForExitAsync();
        }

        // The console of the kernel has the keyboard again, and can set the lights to its own locks.
        await using (SandboxedService service = await StartAsync(machine))
        {
            IInput input = await OpenAsync(service);
            await WaitForDevicesAsync(input, 1);
            await using EventReader reader = await EventReader.OpenAsync(input);
            Tap(keyboard, KeyB);
            bool isLocked = (await reader.NextAsync(2))[0].Key!.Modifiers.HasFlag(KeyModifiers.CapsLock);
            TestContext.WriteLine($"Caps Lock is {(isLocked ? "still on" : "off")} after a new start.");
            Assert.AreEqual(HasLight(other, Codes.LightCapsLock), isLocked);
        }
    }

    [TestMethod]
    public async Task Service_NeedsNoProcessorTime_WhileNothingHappens()
    {
        using var machine = new SandboxMachine();
        using UinputDevice keyboard = CreateKeyboard();
        Announce("melody keyboard");
        await using SandboxedService service = await StartAsync(machine);
        IInput input = await OpenAsync(service);
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);
        Tap(keyboard, Codes.KeyA);
        await reader.NextAsync(2);

        await service.WaitUntilIdleAsync(TimeSpan.FromSeconds(4), TestContext.WriteLine);
        Tap(keyboard, Codes.KeyA);
        await reader.NextAsync(2);
    }

    /// <summary>Starts the service with what its <c>service.json</c> asks for, and with the grant of the image.</summary>
    private async Task<SandboxedService> StartAsync(SandboxMachine machine)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        var rule = new ServiceRule { Id = manifest.Id, Uid = 910, Devices = ["input:write"], Contracts = ["melody.services/power", "melody.devices"], Limits = manifest.Limits };
        SandboxedService service = machine.Spawn(manifest, rule);
        service.Provide<IDevices>("melody.devices", _devices);
        service.Provide<IServices>("melody.services", _services);
        try
        {
            await service.StartAsync();
            return service;
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    private static Task<IInput> OpenAsync(SandboxedService service) => service.OpenAsync<IInput>("melody.input", ["melody.input/read", "melody.input/inject"]);

    private static UinputDevice CreateKeyboard() => new("melody keyboard", [Codes.KeyA, KeyB, Codes.KeyEnter, Codes.KeyLeftShift, Codes.KeyLeftCtrl, Codes.KeyCapsLock], lights: [Codes.LightCapsLock, Codes.LightNumLock]);

    private static void Tap(UinputDevice keyboard, int code)
    {
        keyboard.Change(code, isDown: true);
        keyboard.Change(code, isDown: false);
    }

    /// <summary>Does for a new device what <c>melody.devices</c> does: gives its file to the group, and then tells that it exists.</summary>
    /// <returns>The file in <c>/dev</c>.</returns>
    private string Announce(string name)
    {
        (string path, string file) = UinputDevice.GiveToInput(name);
        _devices.Set([.. _devices.State.Where(device => device.File != file), new DeviceEntry(path, "input", name, null, null, file)]);
        return file;
    }

    /// <summary>Opens a device beside the service, as root.</summary>
    private static OwnedFd OpenDevice(string file)
    {
        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.NonBlocking | OpenFlags.CloExec);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, System.Text.Encoding.UTF8.GetBytes($"/dev/{file}"), in how).ThrowIfError(file);
    }

    private static LinuxResult<int> ReadEvents(OwnedFd device)
    {
        Span<byte> events = stackalloc byte[DeviceDecoder.BufferSize];
        using FdLease lease = device.Borrow();
        return LinuxIO.Read(lease.Fd, events);
    }

    private static bool HasLight(OwnedFd device, int light)
    {
        Span<byte> lights = stackalloc byte[8];
        lights.Clear();
        using FdLease lease = device.Borrow();
        Evdev.GetLedState(lease.Fd, lights).ThrowIfError("EVIOCGLED");
        return Codes.Has(lights, light);
    }
}
