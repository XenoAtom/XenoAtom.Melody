// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Tests;
using XenoAtom.Melody.InputService.Tests;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Tests;
using static XenoAtom.Melody.DisplayService.Tests.Pictures;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>The service in its real sandbox, with the virtual screen of the kernel. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // There is one screen.
public sealed class DisplaySandboxTests
{
    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task CrashOfTheService_IsOnlyAPause()
    {
        using var machine = new SandboxMachine();
        using var gpu = new VirtualGpu();
        int width, height;
        using (var screen = new VirtualScreen()) (width, height) = (screen.Width, screen.Height);

        // What melody.devices does.
        SandboxMachine.Shell("chown 0:27 /dev/dri/card* && chmod 660 /dev/dri/card*");
        using VirtualBuffer buffer = gpu.CreateBuffer(width, height, static (x, y) => GetPixel(2, x, y));
        NamedDescriptor[] kept;
        ScreenCard reader;
        await using (SandboxedService service = await StartAsync(machine))
        {
            IDisplay display = await OpenAsync(service);
            await using TestSurface shared = await ShowAsync(display, 1, CreateShared(1, width, height));
            reader = ScreenCard.Take(Copy(service.Kept["card"]), DrmNodeDiscovery.DiscoverNodes())!;
            AssertPicture(1, VirtualScreen.Read(reader, width, height), width);
            AssertPicture(1, Read(await display.CaptureAsync(null)), width);
            await using TestSurface direct = await ShowAsync(display, 2, buffer.Describe());
            AssertPicture(2, VirtualScreen.Read(reader, width, height), width);
            await service.WaitUntilIdleAsync(TimeSpan.FromSeconds(2), TestContext.WriteLine);

            service.Supervised.KillGroup();
            await service.WaitForExitAsync();
            kept = [.. service.Kept.Select(static item => new NamedDescriptor(item.Key, Copy(item.Value)))];
        }

        using (reader)
        {
            AssertPicture(2, VirtualScreen.Read(reader, width, height), width);
            await using SandboxedService next = await StartAsync(machine, kept);
            foreach (NamedDescriptor item in kept) item.Descriptor.Dispose();
            await next.WaitForMessageAsync("has the screen Virtual-1");
            AssertPicture(2, VirtualScreen.Read(reader, width, height), width);
            IDisplay display = await OpenAsync(next);
            await using (TestSurface surface = await ShowAsync(display, 1, CreateShared(3, width, height)))
            {
                AssertPicture(3, VirtualScreen.Read(reader, width, height), width);
                Assert.IsTrue(await display.WaitUntilQuietAsync(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5)));
            }
            await next.WaitForMessageAsync("of the process before.");
        }
    }

    [TestMethod]
    public async Task FingersOnATouchpad_ArriveAtTheApp()
    {
        using var machine = new SandboxMachine();
        int width, height;
        using (var screen = new VirtualScreen()) (width, height) = (screen.Width, screen.Height);
        SandboxMachine.Shell("chown 0:27 /dev/dri/card* && chmod 660 /dev/dri/card*");

        // The kernel, melody.input, melody.display and the app, each as in the image.
        using var modules = new LoadedModules();
        using var touchpad = new UinputTouchpad("melody touchpad");
        await using SandboxedService inputService = await StartInputAsync(machine, "melody touchpad");
        IInput input = await inputService.OpenAsync<IInput>("melody.input", ["melody.input/read", "melody.input/inject"]);
        await TestDisplay.WaitUntilAsync(async () => (await input.ListDevicesAsync()).Length == 1);
        await using SandboxedService service = await StartAsync(machine, input);
        IDisplay display = await OpenAsync(service);
        await using TestSurface app = await ShowAsync(display, 1, CreateShared(1, width, height));

        // The display reads the events from some moment on.
        await TestDisplay.WaitUntilAsync(async () =>
        {
            await input.MovePointerAsync(0.25, 0.25);
            return app.TakeAll().Any(static item => item.Pointer is not null);
        });
        await input.MovePointerAsync(0.5, 0.5);
        await app.WaitForAsync(item => item.Pointer is { } place && place.X == width * 0.5);

        // A finger that rests for 0.2 s and then goes 20 mm to the right and 10 mm up, at 50 mm/s. The first packet only shows that it moves.
        touchpad.Begin();
        touchpad.Touch(0, 20, 50);
        touchpad.Wait(200);
        touchpad.Slide(0.5, 0, 41);
        touchpad.Slide(0, -0.5, 20);
        touchpad.Lift(0);
        SurfaceEvent moved = await app.WaitForAsync(item => item.Pointer is { } place && place.Y < (height * 0.5) - 104);
        Assert.AreEqual((width * 0.5) + 210, moved.Pointer!.X, 1e-6);
        Assert.AreEqual((height * 0.5) - 105, moved.Pointer.Y, 1e-6);

        // Another place on the pad, a short touch, and one with two fingers.
        touchpad.Wait(500);
        touchpad.Touch(0, 80, 10);
        touchpad.Lift(0);
        touchpad.Touch(0, 80, 10);
        touchpad.Touch(1, 60, 10);
        touchpad.Lift(0);
        touchpad.Lift(1);

        // Two fingers that go down by 10 mm, and press the pad then.
        touchpad.Touch(0, 80, 10);
        touchpad.Touch(1, 60, 10);
        touchpad.Wait(200);
        touchpad.Slide(0, 0.5, 21);
        touchpad.Press();
        touchpad.Release();
        ButtonEvent[] expected =
        [
            new(PointerButton.Left, true), new(PointerButton.Left, false), new(PointerButton.Right, true), new(PointerButton.Right, false), new(PointerButton.Right, true), new(PointerButton.Right, false),
        ];
        List<SurfaceEvent> events = [];
        while (events.Count(static item => item.Button is not null) < expected.Length) events.Add(await app.NextAsync());
        CollectionAssert.AreEqual(expected, events.Where(static item => item.Button is not null).Select(static item => item.Button).ToArray());
        Assert.AreEqual(-2, events.Sum(static item => item.Scroll?.Y ?? 0), 1e-6);
        Assert.IsFalse(events.Exists(static item => item.Pointer is not null), "The pointer has jumped.");
    }

    private static async Task<TestSurface> ShowAsync(IDisplay display, uint user, SurfaceImage image)
    {
        TestSurface surface = await TestSurface.CreateAsync(display, user);
        await surface.AttachAsync(image);
        await surface.Surface.PresentAsync(1, null);
        await surface.WaitForAsync(static item => item.Shown is not null);
        return surface;
    }

    /// <summary>Starts the service with what its <c>service.json</c> asks for, and with the grant of the image.</summary>
    private static Task<SandboxedService> StartAsync(SandboxMachine machine, params NamedDescriptor[] kept) => StartAsync(machine, new FakeInput(), kept);

    private static Task<SandboxedService> StartAsync(SandboxMachine machine, IInput input, params NamedDescriptor[] kept)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        var rule = new ServiceRule { Id = manifest.Id, Uid = 909, Devices = ["display:write"], Contracts = ["melody.input/read", "melody.devices"], Limits = manifest.Limits };
        SandboxedService service = machine.Spawn(manifest, rule);
        service.Provide<IInput>("melody.input", input);
        service.Provide<IDevices>("melody.devices", new FakeDevices());
        return StartAsync(service, kept);
    }

    /// <summary>Starts <c>melody.input</c> in the same way, with one device.</summary>
    private static Task<SandboxedService> StartInputAsync(SandboxMachine machine, string device)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "input.service.json")));
        var rule = new ServiceRule { Id = manifest.Id, Uid = 910, Devices = ["input:write"], Contracts = ["melody.services/power", "melody.devices"], Limits = manifest.Limits };
        SandboxedService service = machine.Spawn(manifest, rule);
        (string path, string file) = UinputDevice.GiveToInput(device);
        service.Provide<IServices>("melody.services", new FakeServices());
        service.Provide<IDevices>("melody.devices", new FakeDevices("input", new DeviceEntry(path, "input", device, null, null, file)));
        return StartAsync(service);
    }

    private static async Task<SandboxedService> StartAsync(SandboxedService service, params NamedDescriptor[] kept)
    {
        try
        {
            await service.StartAsync(kept);
            return service;
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    private static Task<IDisplay> OpenAsync(SandboxedService service) => service.OpenAsync<IDisplay>("melody.display", ["melody.display/capture"], maxAttachments: 16);
}
