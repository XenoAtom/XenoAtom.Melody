// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Threading.Channels;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>An app with one surface. It reads its events.</summary>
internal sealed class TestSurface : IAsyncDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly Channel<SurfaceEvent> _events = Channel.CreateUnbounded<SurfaceEvent>();
    private readonly ISurface _surface;

    private TestSurface(ISurface surface, uint user)
    {
        _surface = surface;
        User = user;
    }

    internal uint User { get; }

    internal ISurface Surface => _surface;

    private Task<Exception>? _ended;

    internal static IDisplay Open(TestMachine machine, uint user, params string[] permissions) => machine.Open<IDisplay>(new ServiceCaller($"app.{user}", user, permissions));

    /// <summary>Creates a surface.</summary>
    /// <param name="machine">The machine.</param>
    /// <param name="user">The user of the app. Its id is <c>app.</c> with this number.</param>
    /// <param name="isReading">Whether the app reads its events.</param>
    internal static Task<TestSurface> CreateAsync(TestMachine machine, uint user, bool isReading = true) => CreateAsync(Open(machine, user), user, isReading);

    /// <summary>Creates a surface of an app that has already opened the display.</summary>
    internal static async Task<TestSurface> CreateAsync(IDisplay display, uint user, bool isReading = true)
    {
        ISurface surface = await display.CreateSurfaceAsync(new SurfaceOptions($"Title {user}"));
        var app = new TestSurface(surface, user);
        if (isReading) app._ended = app.ReadAsync();
        return app;
    }

    /// <summary>Attaches images without a picture.</summary>
    internal Task<int> AttachAsync(int count = 3, ImageMemory memory = ImageMemory.SharedMemory, int width = 640, int height = 480) =>
        AttachAsync([.. Enumerable.Range(0, count).Select(_ => new SurfaceImage(memory, width, height, (uint)DrmPixelFormat.Xrgb8888, 0, [new ImagePlane(FakeMachine.CreateDescriptor(), 0, (uint)width * 4)]))]);

    /// <summary>Attaches images, and closes the descriptors of the app.</summary>
    internal async Task<int> AttachAsync(params SurfaceImage[] images)
    {
        try
        {
            return await _surface.AttachImagesAsync(images);
        }
        finally
        {
            foreach (SurfaceImage image in images) image.Planes[0].Buffer.Dispose();
        }
    }

    internal Task SetCursorAsync(CursorShape shape) => _surface.SetCursorAsync(shape.ToString());

    /// <summary>Attaches images and shows the first one.</summary>
    internal async Task ShowAsync(ImageMemory memory = ImageMemory.SharedMemory)
    {
        int first = await AttachAsync(memory: memory);
        await _surface.PresentAsync(first, null);
        await WaitForAsync(item => item.Shown?.Image == first);
    }

    /// <summary>Presents an image in a way that ends the surface.</summary>
    /// <returns>The reason.</returns>
    internal Task<JsonRpcException> PresentWrongAsync(int image, OwnedFd? rendered = null) => SendWrongAsync(_surface.PresentAsync(image, rendered));

    /// <summary>Waits until a message has ended the surface.</summary>
    /// <returns>The reason.</returns>
    internal async Task<JsonRpcException> SendWrongAsync(Task message)
    {
        try
        {
            await message;
        }
        catch (JsonRpcException)
        {
            // The surface has ended before the message was away.
        }
        return await WaitForEndAsync();
    }

    /// <summary>Waits until the display ends the surface.</summary>
    /// <returns>The reason.</returns>
    internal async Task<JsonRpcException> WaitForEndAsync() => FindReason(await _ended!.WaitAsync(Timeout));

    /// <summary>The reason why a connection has ended is inside of the error of a call.</summary>
    internal static JsonRpcException FindReason(Exception exception) => exception.InnerException is JsonRpcException inner ? FindReason(inner) : (JsonRpcException)exception;

    /// <summary>Waits for an event. Those before it are dropped.</summary>
    internal async Task<SurfaceEvent> WaitForAsync(Func<SurfaceEvent, bool> isExpected)
    {
        while (true)
        {
            SurfaceEvent item = await NextAsync();
            if (isExpected(item)) return item;
        }
    }

    internal async Task<SurfaceEvent> NextAsync() => await _events.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

    /// <summary>Returns the events that have arrived and that nobody has read.</summary>
    internal SurfaceEvent[] TakeAll()
    {
        List<SurfaceEvent> items = [];
        while (_events.Reader.TryRead(out SurfaceEvent? item)) items.Add(item);
        return [.. items];
    }

    /// <summary>Waits until the display has answered everything that the app has sent and that has happened before.</summary>
    internal async Task SettleAsync(FakeInput input)
    {
        // It has no meaning for anybody but this test, and comes after all the others.
        await input.SendAsync(new InputEvent(0, Scroll: new ScrollEvent(User, 0)));
        await WaitForAsync(item => item.Scroll is not null);
    }

    public async ValueTask DisposeAsync() => await _surface.DisposeAsync();

    private async Task<Exception> ReadAsync()
    {
        try
        {
            await foreach (SurfaceEvent item in _surface.ReadEventsAsync()) _events.Writer.TryWrite(item);
            return new InvalidOperationException("The stream has ended.");
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            _events.Writer.TryComplete();
        }
    }
}
