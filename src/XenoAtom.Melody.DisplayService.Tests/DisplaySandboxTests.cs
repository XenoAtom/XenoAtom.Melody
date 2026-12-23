// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Tests;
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

    private static async Task<TestSurface> ShowAsync(IDisplay display, uint user, SurfaceImage image)
    {
        TestSurface surface = await TestSurface.CreateAsync(display, user);
        await surface.AttachAsync(image);
        await surface.Surface.PresentAsync(1, null);
        await surface.WaitForAsync(static item => item.Shown is not null);
        return surface;
    }

    /// <summary>Starts the service with what its <c>service.json</c> asks for, and with the grant of the image.</summary>
    private async Task<SandboxedService> StartAsync(SandboxMachine machine, params NamedDescriptor[] kept)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        var rule = new ServiceRule { Id = manifest.Id, Uid = 909, Devices = ["display:write"], Contracts = ["melody.input/read", "melody.devices"], Limits = manifest.Limits };
        SandboxedService service = machine.Spawn(manifest, rule);
        service.Provide<IInput>("melody.input", new FakeInput());
        service.Provide<IDevices>("melody.devices", new FakeDevices());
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
