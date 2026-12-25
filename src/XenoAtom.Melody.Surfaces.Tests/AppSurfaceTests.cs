// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.Surfaces.Tests;

/// <summary>The surface with images that have no memory, so these tests run on Windows too.</summary>
[TestClass]
public sealed class AppSurfaceTests
{
    private static readonly TimeSpan s_timeout = TestScreen.Timeout;

    private int _openDescriptors;

    [TestMethod]
    public async Task Create_GivesTheSize_AndEveryEventForTheApp()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay { Size = new(320, 200) });
        Assert.AreEqual(new SurfaceSize(320, 200), screen.Surface.Size);
        Assert.AreEqual("Test", screen.Display.Surface!.Title);

        FakeSurface surface = screen.Display.Surface;
        surface.Send(new SurfaceEvent(HasFocus: true));
        surface.Send(SurfaceEventQueueTests.Key("A", isDown: true));
        surface.Send(new SurfaceEvent()); // Of a newer display.
        surface.Send(new SurfaceEvent(FreeImage: 3));
        screen.Display.Size = new SurfaceSize(320, 200);
        screen.Display.Size = new SurfaceSize(640, 480);
        surface.Send(new SurfaceEvent(CloseRequested: true));
        Assert.AreEqual("focus True, A down, 640x480, close", await ReadUntilAsync(screen, "close"));
        Assert.AreEqual(new SurfaceSize(640, 480), screen.Surface.Size);
        Assert.IsFalse(screen.Surface.TryReadEvent(out _));
    }

    [TestMethod]
    public async Task Create_WaitsForADisplayThatIsNotThere()
    {
        var display = new FakeDisplay();
        for (int i = 0; i < 4; i++) display.Failures.Enqueue(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "not yet"));
        await using TestScreen screen = await TestScreen.StartAsync(display);
        Assert.AreEqual(1, display.SurfaceCount);
    }

    [TestMethod]
    public async Task Create_FailsWithTheReasonOfTheDisplay()
    {
        var display = new FakeDisplay();
        display.Failures.Enqueue(new JsonRpcException(JsonRpcErrorCodes.Exhausted, "too many surfaces"));
        await using TestMachine machine = await TestMachine.StartAsync(display);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => AppSurface.CreateAsync(melody, new SurfaceOptions("Test")).WaitAsync(s_timeout));
        Assert.AreEqual("too many surfaces", exception.Message);
    }

    [TestMethod]
    public async Task Stopping_EndsEverythingThatWaits()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        for (int i = 0; i < 3; i++) await PresentAsync(screen, images);
        Task acquire = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        Task read = screen.Surface.ReadEventsAsync().GetAsyncEnumerator().MoveNextAsync().AsTask();
        Assert.IsFalse(acquire.IsCompleted || read.IsCompleted);

        await screen.Machine.StopAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => acquire.WaitAsync(s_timeout));
        await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(s_timeout));
        await Assert.ThrowsAsync<OperationCanceledException>(() => screen.Surface.AttachAsync(CreateImages(1, 1)).WaitAsync(s_timeout));
        await Assert.ThrowsAsync<OperationCanceledException>(() => AppSurface.CreateAsync(screen.Melody, new SurfaceOptions("Test")).WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task Acquire_WaitsUntilAnImageIsFree()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        SurfaceImages images = await AttachAsync(screen);
        for (int i = 0; i < 3; i++) await PresentAsync(screen, images);

        // The first one is on the screen until the second one is there.
        surface.Show();
        Assert.IsNull(await screen.Surface.AcquireAsync(images, TimeSpan.Zero));
        Assert.IsNull(await screen.Surface.AcquireAsync(images, TimeSpan.FromMilliseconds(20)));
        Task<int?> next = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        Assert.IsFalse(next.IsCompleted);
        surface.Show();
        screen.Surface.Present(images, (await next.WaitAsync(s_timeout))!.Value, null);
        await screen.Display.WaitForAsync(() => surface.Presented.Count == 4);

        for (int i = 0; i < 100; i++)
        {
            surface.Show();
            await PresentAsync(screen, images);
        }
        CollectionAssert.AreEqual(Enumerable.Range(0, 104).Select(i => surface.First + i % 3).ToArray(), surface.Presented);
    }

    [TestMethod]
    public async Task Acquire_WithTwoImages_TakesTheOneThatTheDisplayFrees()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        SurfaceImages images = await AttachAsync(screen, count: 2);
        await PresentAsync(screen, images);
        surface.Show();
        await PresentAsync(screen, images);
        FakeImage first = surface.Shown!;
        surface.Show(freesPrevious: false);

        Task<int?> next = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        Assert.AreNotSame(next, await Task.WhenAny(next, Task.Delay(50)));
        surface.Free(first);
        Assert.AreEqual(first.Number - surface.First, await next.WaitAsync(s_timeout));
        screen.Surface.Cancel(images, first.Number - surface.First);
    }

    [TestMethod]
    public async Task Acquire_ReturnsOnceForEachEventThatNobodyHasRead()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        SurfaceImages images = await AttachAsync(screen, count: 2);
        for (int i = 0; i < 2; i++) await PresentAsync(screen, images);
        surface.Show();

        Task<int?> next = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        surface.Send(new SurfaceEvent(CloseRequested: true));
        Assert.IsNull(await next.WaitAsync(s_timeout));

        // An app that reads no events does not run in circles.
        next = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        Assert.AreNotSame(next, await Task.WhenAny(next, Task.Delay(50)));
        surface.Show();
        Assert.IsNotNull(await next.WaitAsync(s_timeout));
        Assert.IsTrue(screen.Surface.TryReadEvent(out SurfaceEvent? surfaceEvent) && surfaceEvent.CloseRequested is true);
    }

    [TestMethod]
    public async Task Statistics_SayHowFastTheScreenIs()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        Assert.AreEqual(new SurfaceStatistics(0, TimeSpan.Zero, TimeSpan.Zero), screen.Surface.Statistics);
        Assert.AreEqual(0, screen.Surface.Statistics.ImagesPerSecond);

        SurfaceImages images = await AttachAsync(screen);
        TimeSpan start = Stopwatch.GetElapsedTime(0);
        for (int i = 0; i < 3; i++) await PresentAsync(screen, images);
        TimeSpan end = Stopwatch.GetElapsedTime(0);
        for (int i = 0; i < 3; i++) surface.Show(time: end + TimeSpan.FromMilliseconds(50 * i));
        surface.Send(new SurfaceEvent(CloseRequested: true)); // After the others.
        await ReadUntilAsync(screen, "close");

        SurfaceStatistics shown = screen.Surface.Statistics;
        Assert.AreEqual((3, TimeSpan.FromMilliseconds(100)), (shown.ImageCount, shown.Time));
        Assert.AreEqual(20, shown.ImagesPerSecond);
        Assert.IsInRange(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50) + end - start, shown.AverageDelay);
    }

    [TestMethod]
    public async Task Resize_IgnoresTheLateEventsOfTheOldImages()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        SurfaceImages old = await AttachAsync(screen);
        await PresentAsync(screen, old);
        surface.Show();
        await PresentAsync(screen, old);
        FakeImage last = surface.Waiting.Single();

        screen.Display.Size = new SurfaceSize(100, 50);
        Assert.AreEqual("100x50", await ReadUntilAsync(screen, "100x50"));
        Assert.IsFalse(screen.Surface.IsCurrent(old));
        Assert.IsNull(await screen.Surface.AcquireAsync(old, Timeout.InfiniteTimeSpan));
        SurfaceImages images = await AttachAsync(screen);
        Assert.AreEqual(3, _openDescriptors, "The old images are closed.");
        for (int i = 0; i < 3; i++) await PresentAsync(screen, images);
        surface.Send(new SurfaceEvent(Shown: new ShownImage(last.Number, default, default)));
        surface.Send(new SurfaceEvent(FreeImage: last.Number));
        surface.Send(new SurfaceEvent(FreeImage: 100_000));

        Task<int?> next = screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask();
        Assert.AreNotSame(next, await Task.WhenAny(next, Task.Delay(50)));

        // The old one is still shown. Then come the new ones, and the second of them frees the first.
        for (int i = 0; i < 3; i++) surface.Show();
        Assert.IsNotNull(await next.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task Restart_ShowsTheLastImageAgain_AndTheAppOnlySeesTheFocus()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        screen.Display.Surface!.Send(new SurfaceEvent(HasFocus: true));
        screen.Display.Surface.Send(SurfaceEventQueueTests.Key("A", isDown: true));
        Assert.AreEqual("focus True, A down", await ReadUntilAsync(screen, "A down"));
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        screen.Display.Surface.Show();
        await PresentAsync(screen, images);
        await PresentAsync(screen, images);
        int last = screen.Display.Surface.Presented[^1] - screen.Display.Surface.First;

        for (int i = 0; i < 3; i++)
        {
            await screen.Display.RestartAsync();
            FakeSurface surface = screen.Display.Surface!;
            await screen.Display.WaitForAsync(() => surface.Waiting.Count == 1);
            Assert.AreEqual(1, surface.AttachCount);
            Assert.AreEqual(last, surface.Waiting.Peek().Number - surface.First);

            // The new display has only this one, so the others are free. The next one has another number than the last.
            int free = await TakeAsync(screen, images);
            Assert.AreNotEqual(last, free);
            screen.Surface.Cancel(images, free);
            surface.Send(new SurfaceEvent(HasFocus: true));
        }

        screen.Display.Surface!.Show();
        await PresentAsync(screen, images);
        screen.Display.Surface.Show();
        await PresentAsync(screen, images);
        screen.Display.Surface.Send(new SurfaceEvent(CloseRequested: true));
        Assert.AreEqual("A up, focus True, close", await ReadUntilAsync(screen, "close"));
    }

    [TestMethod]
    public async Task Cursor_IsSentOnce_AndAgainToTheNextDisplay()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        screen.Surface.SetCursor(CursorShape.Arrow); // It has this one already.
        for (int i = 0; i < 3; i++) screen.Surface.SetCursor(CursorShape.Hand);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 1);
        screen.Surface.SetCursor(CursorShape.Hidden);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 2);
        CollectionAssert.AreEqual(new[] { "Hand", "Hidden" }, surface.Cursors);

        // The example of the documentation. The app draws the next one into the same array.
        uint[] pixels = new uint[9 * 9];
        Array.Fill(pixels, 0x80FF0000);
        for (int i = 0; i < 3; i++) screen.Surface.SetCursor(pixels, width: 9, height: 9, hotspotX: 4, hotspotY: 4);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 3);
        pixels[0] = 0x01020304;
        screen.Surface.SetCursor(pixels, width: 9, height: 9, hotspotX: 4, hotspotY: 4);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 4);
        screen.Surface.SetCursor(pixels, width: 9, height: 9, hotspotX: 0, hotspotY: 4);
        Array.Clear(pixels);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 5);
        AssertImage(surface.Cursors[2], 4, [0, 0, 0xFF, 0x80]);
        AssertImage(surface.Cursors[3], 4, [4, 3, 2, 1]);
        AssertImage(surface.Cursors[4], 0, [4, 3, 2, 1]);

        await screen.Display.RestartAsync();
        surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 1);
        AssertImage(surface.Cursors[0], 0, [4, 3, 2, 1]);
        screen.Surface.SetCursor(CursorShape.Wait);
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 2);
        await screen.Display.RestartAsync();
        surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 1);
        Assert.AreEqual("Wait", surface.Cursors[0]);

        static void AssertImage(object cursor, int hotspotX, byte[] firstPixel)
        {
            var image = (CursorImage)cursor;
            Assert.AreEqual((9, 9, hotspotX, 4), (image.Width, image.Height, image.HotspotX, image.HotspotY));
            CollectionAssert.AreEqual(firstPixel, image.Pixels[..4].ToArray());
            CollectionAssert.AreEqual(new byte[] { 0, 0, 0xFF, 0x80 }, image.Pixels[^4..].ToArray());
        }
    }

    [TestMethod]
    public async Task Cursor_WithoutADisplay_IsForTheNextOne()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        for (int i = 0; i < 5; i++) screen.Display.Failures.Enqueue(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "starts again"));
        FakeSurface previous = screen.Display.Surface!;
        await previous.EndAsync();
        await screen.Display.WaitForAsync(() => screen.Display.OpenCount == 0);
        screen.Surface.SetCursor(CursorShape.Text);
        screen.Surface.SetCursor(CursorShape.Cross);
        await screen.Display.WaitForAsync(() => screen.Display.Surface != previous && screen.Display.Surface!.Cursors.Count == 1);
        Assert.AreEqual("Cross", screen.Display.Surface!.Cursors[0]);
        Assert.IsEmpty(previous.Cursors);
    }

    [TestMethod]
    public async Task ManyCursors_ForADisplayThatDoesNotRead_EndWithTheLastOne()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        const int count = 500; // Together 11 MiB, and a connection has room for 1 MiB.
        lock (screen.Display.Gate)
        {
            for (int i = 1; i <= count; i++) screen.Surface.SetCursor(Enumerable.Repeat((uint)i, 64 * 64).ToArray(), 64, 64, 0, 0);
        }
        await screen.Display.WaitForAsync(() => surface.Cursors.LastOrDefault() is CursorImage image && BitConverter.ToInt32(image.Pixels.Span) == count, "the last cursor");
        Assert.IsLessThan(count, surface.Cursors.Count, "Those that nobody has seen are not sent.");
        Assert.AreSame(surface, screen.Display.Surface);
    }

    [TestMethod]
    public async Task CursorAfterTheLastEvent_WithAFullConnection_DoesNotHoldTheApp()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        Task reading = Task.Run(async () =>
        {
            try
            {
                await foreach (SurfaceEvent item in screen.Surface.ReadEventsAsync())
                {
                    if (item.Scroll is not null) SetCursor(1);
                }
            }
            catch (OperationCanceledException)
            {
                // The surface does not know yet that it has to end: this runs in the middle of the cancellation.
                SetCursor(2);
            }
        });
        surface.Send(new SurfaceEvent(Scroll: new ScrollEvent(0, 1)));
        await screen.Display.WaitForAsync(() => surface.Cursors.Count == 1);

        Task? end = null;
        bool hasRead = false;
        await FillConnectionAsync(screen, () =>
        {
            end = screen.Surface.DisposeAsync().AsTask();
            hasRead = reading.Wait(TimeSpan.FromSeconds(10));
        });
        Assert.IsTrue(hasRead, "SetCursor does not return.");
        await end!.WaitAsync(TestScreen.Timeout);

        void SetCursor(uint color) => screen.Surface.SetCursor(Enumerable.Repeat(color, 64 * 64).ToArray(), 64, 64, 0, 0);
    }

    [TestMethod]
    public async Task Cursor_ThatAFullConnectionRefuses_IsSentAgain()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        FakeSurface surface = screen.Display.Surface!;
        const uint color = 0xFF123456;
        await FillConnectionAsync(screen, () => screen.Surface.SetCursor(Enumerable.Repeat(color, 64 * 64).ToArray(), 64, 64, 0, 0));
        await screen.Display.WaitForAsync(() => surface.Cursors.Any(static cursor => cursor is CursorImage image && BitConverter.ToUInt32(image.Pixels.Span) == color), "the cursor of the app");
        Assert.AreSame(surface, screen.Display.Surface);
    }

    /// <summary>Does something while the connection of the surface is full, because the display does not read. An <see cref="AppSurface"/> alone cannot fill it: only one cursor is on its way.</summary>
    private static async Task FillConnectionAsync(TestScreen screen, Action action)
    {
        ISurface connection = GetConnection(screen.Surface)!;
        var large = new CursorImage(64, 64, 0, 0, new byte[64 * 64 * 4]);
        using var isFull = new ManualResetEventSlim();
        bool isEnough = false, wasFull;
        Task filling;
        lock (screen.Display.Gate)
        {
            // It goes on meanwhile, so each place that gets free is taken at once.
            filling = Task.Run(() =>
            {
                while (!Volatile.Read(ref isEnough))
                {
                    if (connection.SetCursorImageAsync(large).Exception is not null) isFull.Set();
                }
            });
            wasFull = isFull.Wait(TestScreen.Timeout);
            action();
            Volatile.Write(ref isEnough, true);
        }
        await filling;
        Assert.IsTrue(wasFull, "The connection was not full.");

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_surface")]
        static extern ref ISurface? GetConnection(AppSurface surface);
    }

    [TestMethod]
    public async Task WrongCursor_FailsAtOnce_AndTheLastOneStays()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        screen.Surface.SetCursor(CursorShape.Move);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => screen.Surface.SetCursor((CursorShape)99));
        Assert.Contains("1 to 64 pixels", Assert.ThrowsExactly<ArgumentException>(() => screen.Surface.SetCursor(new uint[65], 65, 1, 0, 0)).Message);
        Assert.Contains("outside of the cursor", Assert.ThrowsExactly<ArgumentException>(() => screen.Surface.SetCursor(new uint[4], 2, 2, 2, 0)).Message);
        Assert.Contains("has 16 bytes, and not 12", Assert.ThrowsExactly<ArgumentException>(() => screen.Surface.SetCursor(new uint[3], 2, 2, 0, 0)).Message);
        await screen.Display.RestartAsync();
        await screen.Display.WaitForAsync(() => screen.Display.Surface!.Cursors.Count == 1);
        Assert.AreEqual("Move", screen.Display.Surface!.Cursors[0]);
    }

    /// <summary>An app that asks a person something has to know when the question is on the screen, and not only on its way.</summary>
    [TestMethod]
    public async Task WaitUntilShown_EndsWhenTheScreenHasTheImage()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        Task first = screen.Surface.WaitUntilShownAsync();
        await PresentAsync(screen, images);
        Task second = screen.Surface.WaitUntilShownAsync();
        FakeSurface surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count == 2);
        surface.Show();
        await first.WaitAsync(s_timeout);
        Assert.IsFalse(second.IsCompleted);

        // The display ends before it has shown the second one. The next one gets it.
        await screen.Display.RestartAsync();
        surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count == 1);
        Assert.IsFalse(second.IsCompleted);
        surface.Show();
        await second.WaitAsync(s_timeout);
        await screen.Surface.WaitUntilShownAsync().WaitAsync(s_timeout);

        // It is not on the screen, and the surface ends.
        await PresentAsync(screen, images);
        Task last = screen.Surface.WaitUntilShownAsync();
        await screen.Surface.DisposeAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => last.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task Input_BelongsToThePictureOnScreen_NotOneShownWhileItWaits()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        Task<bool> skipped = screen.Surface.WaitUntilShownAsync();
        await PresentAsync(screen, images);
        await screen.Display.RestartAsync();
        FakeSurface surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count == 1);
        surface.Show();
        Assert.IsFalse(await skipped.WaitAsync(s_timeout), "Only the last picture went to the next display.");
        surface.Send(SurfaceEventQueueTests.Key("A", isDown: true));
        await PresentAsync(screen, images);
        surface.Show();
        Assert.IsTrue(await screen.Surface.WaitUntilShownAsync().WaitAsync(s_timeout));
        Assert.AreEqual("A down", await ReadUntilAsync(screen, "A down"));
        Assert.AreEqual(2L, screen.Surface.ImageAtLastEvent);
        Assert.AreEqual(3L, screen.Surface.LastPresented);
    }

    [TestMethod]
    public async Task Restart_DuringAFrame_ShowsTheFrameInTheNewDisplay()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        screen.Display.Surface!.Show();
        int drawing = await TakeAsync(screen, images);
        await screen.Display.RestartAsync();
        FakeSurface surface = screen.Display.Surface!;
        await screen.Display.WaitForAsync(() => surface.Waiting.Count == 1);
        surface.Show();

        screen.Surface.Present(images, drawing, null);
        await screen.Display.WaitForAsync(() => surface.Waiting.Count == 1);
        Assert.AreEqual(drawing, surface.Waiting.Peek().Number - surface.First);
    }

    [TestMethod]
    public async Task Present_WithoutADisplay_IsForTheNextOne()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        int drawing = await TakeAsync(screen, images);
        for (int i = 0; i < 5; i++) screen.Display.Failures.Enqueue(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "starts again"));
        FakeSurface previous = screen.Display.Surface!;
        await previous.EndAsync();
        await screen.Display.WaitForAsync(() => screen.Display.OpenCount == 0);

        screen.Surface.Present(images, drawing, null);
        await screen.Display.WaitForAsync(() => screen.Display.Surface != previous && screen.Display.Surface!.Waiting.Count == 1);
        Assert.AreEqual(drawing, screen.Display.Surface!.Waiting.Peek().Number - screen.Display.Surface.First);
        Assert.IsEmpty(previous.Presented);
    }

    [TestMethod]
    public async Task Restart_WithADisplayThatRefusesTheImages_AsksForOthers()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        screen.Display.Surface!.Show();
        int drawing = await TakeAsync(screen, images);

        screen.Display.Refuse = static _ => "This display has no GPU.";
        await screen.Display.RestartAsync();
        Assert.AreEqual("64x48", await ReadUntilAsync(screen, "64x48"));
        Assert.IsFalse(screen.Surface.IsCurrent(images));
        screen.Surface.Present(images, drawing, null);
        Assert.IsNull(await screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan));

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => AttachAsync(screen));
        Assert.AreEqual("This display has no GPU.", exception.Message);
        screen.Display.Refuse = static _ => null;
        images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        Assert.HasCount(1, screen.Display.Surface!.Presented);
    }

    [TestMethod]
    public async Task Formats_AreAnotherObject_OnlyWhenTheDisplayShowsOtherImages()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        ImageFormats before = await RestartAsync(new ImageFormats(null, [], [FakeDisplay.Xr24]));
        foreach (Func<ImageFormats> create in (Func<ImageFormats>[])[
            () => Create("226:128", [0, 1], [2]), () => Create("226:129", [0, 1], [2]), () => Create("226:129", [0], [2]), () => Create("226:129", [0], [2, 3]), () => new ImageFormats(null, [], [FakeDisplay.Xr24])])
        {
            ImageFormats next = await RestartAsync(create());
            Assert.AreNotSame(before, next);

            // An ordinary crash of the display changes nothing.
            Assert.AreSame(next, await RestartAsync(create()));
            before = next;
        }

        async Task<ImageFormats> RestartAsync(ImageFormats formats)
        {
            screen.Display.Formats = formats;
            await screen.Display.RestartAsync();
            await AttachAsync(screen); // It waits until the app has the display.
            return screen.Surface.Formats;
        }

        static ImageFormats Create(string node, ulong[] direct, ulong[] composed) => new(node, [new FormatModifiers(FakeDisplay.Xr24, direct, composed)], [FakeDisplay.Xr24]);
    }

    [TestMethod]
    public async Task Attach_WaitsForADisplay()
    {
        await using TestScreen screen = await TestScreen.StartAsync(new FakeDisplay());
        for (int i = 0; i < 5; i++) screen.Display.Failures.Enqueue(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "starts again"));
        await screen.Display.Surface!.EndAsync();
        SurfaceImages images = await AttachAsync(screen);
        await PresentAsync(screen, images);
        Assert.AreEqual(2, screen.Display.SurfaceCount);
        Assert.AreEqual(1, screen.Display.Surface.AttachCount);
    }

    [TestMethod]
    public async Task Restarts_AtAnyMoment_LetTheAppGoOn_AndLeaveNothingOpen()
    {
        int isRefusing = 0;
        var display = new FakeDisplay { IsAutomatic = true, Refuse = _ => Interlocked.Exchange(ref isRefusing, 0) == 1 ? "not this time" : null };
        await using (TestScreen screen = await TestScreen.StartAsync(display))
        {
            using var stop = new CancellationTokenSource();
            Task<int> drawing = Task.Run(async () =>
            {
                int count = 0;
                SurfaceImages? images = null;
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        if (!screen.Surface.IsCurrent(images)) images = await AttachAsync(screen);
                    }
                    catch (JsonRpcException exception) when (exception.Message == "not this time")
                    {
                        continue;
                    }
                    if (await screen.Surface.AcquireAsync(images!, Timeout.InfiniteTimeSpan) is not { } image) continue;
                    screen.Surface.Present(images!, image, null);
                    count++;
                }
                return count;
            });

            for (int i = 0; i < 1000; i++)
            {
                if (i % 10 == 5) display.Size = new SurfaceSize(64 + i % 3, 48);
                if (i % 7 == 3) isRefusing = 1;

                // Mostly after a fourth image, which the app draws when it knows that one was shown and is free. Without that, it waits longer each time before it connects again.
                if (i % 50 != 0) await display.WaitForAsync(() => display.Surface!.Presented.Count > 3);
                await display.RestartAsync();
            }

            int shown = display.Surface!.ShownCount;
            await display.WaitForAsync(() => display.Surface.ShownCount >= shown + 100);
            await stop.CancelAsync();
            Assert.IsGreaterThan(100, await drawing.WaitAsync(s_timeout));
            Assert.AreEqual(1001, display.SurfaceCount);

            // The display disposes the surface of an ended connection a moment later.
            await display.WaitForAsync(() => display.OpenCount == 1);
            Assert.AreEqual(3, _openDescriptors);
        }
        Assert.AreEqual(0, _openDescriptors);
    }

    private async Task<SurfaceImages> AttachAsync(TestScreen screen, int count = 3)
    {
        SurfaceSize size = screen.Surface.Size;
        SurfaceImages images = CreateImages(size.Width, size.Height, count);
        try
        {
            await screen.Surface.AttachAsync(images).WaitAsync(s_timeout);
            return images;
        }
        catch
        {
            images.Dispose();
            throw;
        }
    }

    private SurfaceImages CreateImages(int width, int height, int count = 3) => new([.. Enumerable.Range(0, count).Select(_ =>
        new SurfaceImage(ImageMemory.SharedMemory, width, height, FakeDisplay.Xr24, 0, [new ImagePlane(CreateDescriptor((long)width * height * 4), 0, (uint)width * 4)]))]);

    /// <summary>On Linux a real memory file is needed, because the display looks at it. It does not count then.</summary>
    private OwnedFd CreateDescriptor(long size)
    {
        Interlocked.Increment(ref _openDescriptors);
        int number = 1234;
        if (OperatingSystem.IsLinux())
        {
            using var memory = new SharedMemory(size);
            number = memory.File.Detach();
        }
        return OwnedFd.CreateForTesting(number, fd =>
        {
            Interlocked.Decrement(ref _openDescriptors);
            if (OperatingSystem.IsLinux()) new OwnedFd(fd).Dispose();
            return 0;
        });
    }

    private static async Task<int> TakeAsync(TestScreen screen, SurfaceImages images)
    {
        while (true)
        {
            if (await screen.Surface.AcquireAsync(images, Timeout.InfiniteTimeSpan).AsTask().WaitAsync(s_timeout) is { } image) return image;
            Assert.IsTrue(screen.Surface.IsCurrent(images));
        }
    }

    /// <summary>Draws an image and waits until the display has got it.</summary>
    private static async Task PresentAsync(TestScreen screen, SurfaceImages images)
    {
        int image = await TakeAsync(screen, images);
        FakeSurface surface = screen.Display.Surface!;
        int count = surface.Presented.Count;
        screen.Surface.Present(images, image, null);
        await screen.Display.WaitForAsync(() => surface.Presented.Count > count);
    }

    private static async Task<string> ReadUntilAsync(TestScreen screen, string last)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        var events = new List<string>();
        await foreach (SurfaceEvent surfaceEvent in screen.Surface.ReadEventsAsync(timeout.Token))
        {
            events.Add(SurfaceEventQueueTests.Format(surfaceEvent));
            if (events[^1] == last) break;
        }
        return string.Join(", ", events);
    }
}
