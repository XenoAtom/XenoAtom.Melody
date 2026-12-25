// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Graphics.Tests;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>The service with the virtual screen of the kernel, in the process of the test. It needs root on Melody's kernel, so everywhere else the test is inconclusive.</summary>
internal sealed class RealDisplay : IAsyncDisposable
{
    private readonly FakeDevices _devices = new();
    private readonly ScreenInfo _screen;
    private ScreenCard _reader = null!;
    private Recorder _recorder = null!;

    private RealDisplay(ScreenInfo screen) => _screen = screen;

    internal int Width => _screen.Width;

    internal int Height => _screen.Height;

    internal FakeInput Input { get; } = new();

    /// <summary>Gets the loop of the service.</summary>
    internal ServiceLoop Loop { get; private set; } = null!;

    /// <summary>Gets the card that the service uses. Only its <see cref="Loop"/> can call it.</summary>
    internal DisplayCard Card => _recorder.Card!;

    /// <summary>Gets the cards of the service.</summary>
    internal DrmMachine Cards { get; private set; } = null!;

    /// <summary>Gets the lines of the log.</summary>
    internal ConcurrentQueue<string> Log { get; } = [];

    internal TestMachine Machine { get; private set; } = null!;

    /// <summary>Gets the display for somebody who can see everything.</summary>
    internal IDisplay All { get; private set; } = null!;

    /// <summary>Starts the service. It draws with the CPU where a real one uses a GPU.</summary>
    internal static async Task<RealDisplay> StartAsync(bool useGpu = true)
    {
        ScreenInfo screen;
        using (var virtualScreen = new VirtualScreen()) screen = virtualScreen.Screen.Info;
        var display = new RealDisplay(screen);
        display.Machine = await TestMachine.StartAsync(
            new TestMachineOptions
            {
                Provide = [display.Input, display._devices], Output = display.Log.Enqueue, Settings = [new DisplaySettings { UseGpu = useGpu }],
            },
            context =>
            {
                display.Loop = context.Loop;
                display._recorder = new Recorder(display.Cards = new DrmMachine(context, isSoftwareGpuAllowed: true));
                return DisplayService.Create(context, context.Melody.Open<IInput>(), context.Melody.Open<IDevices>(), display._recorder);
            });
        display.All = TestSurface.Open(display.Machine, 0, "melody.display/capture");
        await display.All.GetFormatsAsync();
        display._reader = ScreenCard.Take(Pictures.Copy(display.Card.Descriptor), DrmNodeDiscovery.DiscoverNodes())!;
        return display;
    }

    /// <summary>Creates a surface that shows one image, and disposes the description of the image.</summary>
    internal async Task<TestSurface> ShowAsync(uint user, SurfaceImage image)
    {
        TestSurface surface = await TestSurface.CreateAsync(Machine, user);
        await surface.AttachAsync(image);
        await surface.Surface.PresentAsync(1, null);
        await surface.WaitForAsync(static item => item.Shown is not null);
        return surface;
    }

    /// <summary>Waits until the card shows a pointer, or none. Only then <see cref="Read"/> can be called.</summary>
    internal Task WaitForPointerAsync(Pointer? expected)
    {
        return TestDisplay.WaitUntilAsync(() => Task.FromResult(IsExpected(_recorder.Card!.Pointer)), () => $"The pointer is {_recorder.Card!.Pointer} and not {expected}.");

        // The service has its own copy of the picture of an app.
        bool IsExpected(Pointer? shown) => (shown?.Left, shown?.Top, shown?.X, shown?.Y, shown?.Picture.Width) == (expected?.Left, expected?.Top, expected?.X, expected?.Y, expected?.Picture.Width)
            && (expected is not { } pointer || shown!.Picture.Pixels.SequenceEqual(pointer.Picture.Pixels));
    }

    /// <summary>Reads the pixels of the screen, as somebody who sits in front of it.</summary>
    internal uint[] Read() => VirtualScreen.Read(_reader, Width, Height);

    /// <summary>Gets the last line of the log about the way to the screen.</summary>
    internal string GetWay() => Log.Last(static line => line.Contains("The way to the screen: "));

    /// <summary>Takes the card away, so the service has to give back everything.</summary>
    /// <returns>What is left in the card: framebuffers and buffers.</returns>
    internal async Task<(int Framebuffers, int Buffers)> UnplugAsync()
    {
        _recorder.IsUnplugged = true;
        _devices.Change();
        await TestDisplay.WaitUntilAsync(async () =>
        {
            await foreach (ScreenInfo[] screens in All.WatchScreensAsync()) return screens.Length == 0;
            return false;
        });
        return _reader.RemoveLeftovers();
    }

    public async ValueTask DisposeAsync()
    {
        // Only the last descriptor of the card gives the screen to the next test.
        if (!_recorder.IsUnplugged) await UnplugAsync();
        await Machine.DisposeAsync();
        _reader.Dispose();
    }

    /// <summary>Remembers the card.</summary>
    private sealed class Recorder(DrmMachine machine) : DisplayMachine
    {
        internal DisplayCard? Card { get; private set; }

        internal bool IsUnplugged { get; set; }

        internal override BufferInfo Inspect(OwnedFd buffer, ImageMemory memory) => machine.Inspect(buffer, memory);

        internal override ValueTask WaitUntilFinishedAsync(AppImage image, OwnedFd? rendered, CancellationToken cancellationToken) => machine.WaitUntilFinishedAsync(image, rendered, cancellationToken);

        internal override async Task<DisplayCard?> FindCardAsync(DisplayCard? current, OwnedFd? kept) => IsUnplugged ? null : Card = await machine.FindCardAsync(current, kept);

        internal override OwnedFd CreateFile(string text) => machine.CreateFile(text);

        internal override string ReadFile(OwnedFd file) => machine.ReadFile(file);

        internal override KeptPosition OpenPosition(OwnedFd? kept) => machine.OpenPosition(kept);
    }
}
