// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>The cursors of the apps, with a card that only remembers them. <see cref="DrmCardTests"/> looks at the pixels.</summary>
[TestClass]
public sealed class CursorTests
{
    private static readonly PointerEvent s_middle = new(0.5, 0.5);

    [TestMethod]
    public async Task App_ChangesTheCursorOfItsSurface()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        foreach (CursorShape shape in Enum.GetValues<CursorShape>().Where(static shape => shape != CursorShape.Hidden).Reverse())
        {
            await app.SetCursorAsync(shape);
            await display.WaitForPointerAsync((320, 240), shape);
        }

        // Without a cursor, the app still knows where the pointer is.
        await app.SetCursorAsync(CursorShape.Hidden);
        await display.WaitForPointerAsync(static pointer => pointer is null);
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(3, 4)));
        await app.WaitForAsync(static item => item.Pointer == new PointerEvent(323, 244));
        await app.SettleAsync(display.Input);
        Assert.IsNull(display.Card!.Pointer);

        await app.Surface.SetCursorImageAsync(CreateImage(5, 3, 4, 2));
        await display.WaitForPointerAsync(static pointer => pointer is { X: 323, Y: 244, Left: 319, Top: 242, Picture: { Width: 5, Height: 3, HotspotX: 4, HotspotY: 2 } });
        Assert.AreEqual(0x80020201u, display.Card.Pointer!.Picture.Pixels[0], "The colors have to be multiplied with alpha.");
        await app.SetCursorAsync(CursorShape.Arrow);
        await display.WaitForPointerAsync((323, 244), CursorShape.Arrow);
    }

    [TestMethod]
    public async Task Cursor_ChangesTogetherWithTheFocus()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface one = await display.ShowSurfaceAsync(1);
        await one.SetCursorAsync(CursorShape.Hand);
        await display.WaitForPointerAsync((320, 240), CursorShape.Hand);

        // The second app is not on the screen yet, so its cursor is not either.
        display.Card!.IsSlow = true;
        await using TestSurface two = await display.CreateSurfaceAsync(2);
        await two.SetCursorAsync(CursorShape.Text);
        int first = await two.AttachAsync();
        await two.Surface.PresentAsync(first, null);
        while (await display.Card.NextAsync() != (2, first)) { }
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(1, 0)));
        await display.WaitForPointerAsync((321, 240), CursorShape.Hand);
        display.Card.Refresh();
        await two.WaitForAsync(static item => item.HasFocus is true);
        await display.WaitForPointerAsync((321, 240), CursorShape.Text);

        // The one behind changes it, and nobody sees it before it is in front again.
        int count = display.Card.Pointers.Count;
        await one.SetCursorAsync(CursorShape.Wait);
        await one.AttachAsync(1); // It is answered after the message before.
        await two.SettleAsync(display.Input);
        Assert.HasCount(count, display.Card.Pointers);
        await two.DisposeAsync();
        await display.WaitForPointerAsync((321, 240), CursorShape.Arrow);
        await one.Surface.PresentAsync(4, null);
        await display.Card.NextAsync();
        display.Card.IsSlow = false;
        for (int i = 0; i < 10; i++) display.Card.Refresh();
        await display.WaitForPointerAsync((321, 240), CursorShape.Wait);
    }

    [TestMethod]
    public async Task EndOfASurface_TakesItsCursorAway()
    {
        await using TestDisplay display = await StartAsync();
        TestSurface app = await display.ShowSurfaceAsync(1);
        await app.Surface.SetCursorImageAsync(CreateImage(64, 64, 63, 63));
        await display.WaitForPointerAsync(static pointer => pointer is { Left: 257, Top: 177 });
        await app.DisposeAsync();
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);

        // Also when it was hidden.
        await using TestSurface next = await display.ShowSurfaceAsync(2);
        await next.SetCursorAsync(CursorShape.Hidden);
        await display.WaitForPointerAsync(static pointer => pointer is null);
        await next.PresentWrongAsync(99);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "The card draws the pointer")]
    [DataRow(true, DisplayName = "The CPU draws the pointer")]
    public async Task Crash_LeavesThePointerWhereItWas(bool hasNoPointer)
    {
        await using TestDisplay display = await StartAsync();
        TestSurface app = await display.ShowSurfaceAsync(1);
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(-120, 35)));
        await display.WaitForPointerAsync((200, 275), CursorShape.Arrow);

        // Nobody touches the mouse from now on. The second time, the file comes from a process that has got it itself.
        for (int i = 0; i < 2; i++)
        {
            await display.CrashAsync(new FakeCard(TestDisplay.Screen) { HasNoPointer = hasNoPointer }, 1);
            await app.WaitForEndAsync();
            app = await display.CreateSurfaceAsync(1);
            await app.SetCursorAsync(CursorShape.Hand); // Before the image, like AppSurface.
            await app.AttachAsync();
            await app.Surface.PresentAsync(1, null);
            Assert.AreEqual((1u, 1), await display.Card!.NextAsync());
            if (hasNoPointer) Assert.AreEqual(GetPointer(200, 275, CursorShape.Hand), display.Card.Pointers.First(), "It is in the first picture.");
            else await display.WaitForPointerAsync((200, 275), CursorShape.Hand);
            Assert.AreEqual(new PointerEvent(200, 275), (await app.WaitForAsync(static item => item.Pointer is not null)).Pointer);
            await display.AdvanceAsync(DisplayService.ReturnTime); // A crash leaves the waits of the process in the clock, and the next process has to be the only one that waits.
        }

        // Without the app, it is the arrow.
        await display.CrashAsync(new FakeCard(TestDisplay.Screen) { HasNoPointer = hasNoPointer }, 1);
        await display.AdvanceAsync(DisplayService.ReturnTime);
        Assert.AreEqual((0u, 0), await display.Card!.NextAsync());
        if (hasNoPointer) Assert.AreEqual(GetPointer(200, 275, CursorShape.Arrow), display.Card.Pointers.First());
        else await display.WaitForPointerAsync((200, 275), CursorShape.Arrow);
    }

    [TestMethod]
    [DataRow(3000, 100, 639, 100, DisplayName = "The screen was larger")]
    [DataRow(-7, int.MaxValue, 0, 479, DisplayName = "Outside on two sides")]
    [DataRow(int.MinValue, int.MinValue, 0, 0, DisplayName = "Far outside")]
    public async Task PositionOutsideOfTheScreen_IsLimitedToIt(int x, int y, int expectedX, int expectedY)
    {
        await using TestDisplay display = await StartAsync();
        await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        display.Position!.Value = (x, y);
        await display.CrashAsync(1);
        await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((expectedX, expectedY), CursorShape.Arrow);
    }

    [TestMethod]
    public async Task RestoredPointer_IsNotAMovementByAPerson()
    {
        await using TestDisplay display = await StartAsync();
        TestSurface first = await display.ShowSurfaceAsync(1);
        await display.Input.SendAsync(new InputEvent(0, Pointer: new PointerEvent(0.25, 0.5)));
        await display.WaitForPointerAsync((160, 240), CursorShape.Arrow);
        await display.CrashAsync(1);
        await first.WaitForEndAsync();

        await using TestSurface next = await display.CreateSurfaceAsync(1);
        await next.AttachAsync();
        await next.Surface.PresentAsync(1, null);
        SurfaceEvent restored = await next.WaitForAsync(static item => item.Pointer is not null);
        Assert.AreEqual(new PointerEvent(160, 240), restored.Pointer);
        Assert.IsTrue(restored.IsFromProgram);
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(1, 0)));
        Assert.IsFalse((await next.WaitForAsync(static item => item.Pointer is not null)).IsFromProgram);
    }

    [TestMethod]
    public void Mouse_GoesOnFromThePositionOfBefore()
    {
        var router = new InputRouter((600, 100)) { OnNextSurface = static () => { }, OnPointerMoved = static () => { } };
        router.Resize(640, 480);
        Assert.AreEqual((600, 100), router.Pointer);
        router.Handle(new InputEvent(1, Moved: new PointerMovement(10, -20)));
        Assert.AreEqual((610, 80), router.Pointer);
        router.Resize(320, 240);
        Assert.AreEqual((305, 40), router.Pointer, "It moves with the size of the screen.");
    }

    [TestMethod]
    public void MemoryOfThePosition_IsSharedByTwoProcesses_AndADamagedFileIsReplaced()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        MemoryPosition first = MemoryPosition.Open(null), second = MemoryPosition.Open(Pictures.Copy(first.File));
        Assert.IsNull(second.Value);
        foreach ((int X, int Y) position in new[] { (0, 0), (7679, 4319), (0, 1), (1, 0) })
        {
            first.Value = position;
            Assert.AreEqual(position, second.Value);
        }

        // The file can be closed.
        first.File.Dispose();
        second.File.Dispose();
        first.Value = (5, 6);
        Assert.AreEqual((5, 6), second.Value);

        foreach (int size in new[] { 0, 7, 4096 })
        {
            OwnedFd damaged = MemFd.Create("test"u8, MemFdFlags.CloExec).ThrowIfError("memfd");
            using (FdLease lease = damaged.Borrow()) LinuxIO.PWrite(lease.Fd, Enumerable.Repeat((byte)0xFF, size).ToArray(), 0).ThrowIfError("write");
            MemoryPosition other = MemoryPosition.Open(damaged);
            Assert.IsTrue(damaged.IsClosed);
            Assert.IsNull(other.Value);
            other.Value = (1, 2);
            Assert.AreEqual((1, 2), other.Value);
            other.File.Dispose();
        }
    }

    [TestMethod]
    [DataRow(0, 1, 0, 0, 0, "A cursor has 1 to 64 pixels in each direction, and not 0 x 1.")]
    [DataRow(64, 65, 0, 0, 64 * 65 * 4, "A cursor has 1 to 64 pixels in each direction, and not 64 x 65.")]
    [DataRow(-1, -1, 0, 0, 4, "A cursor has 1 to 64 pixels in each direction, and not -1 x -1.")]
    [DataRow(int.MaxValue, 1, 0, 0, 4, "A cursor has 1 to 64 pixels in each direction, and not 2147483647 x 1.")]
    [DataRow(8, 4, 8, 0, 128, "The hotspot 8, 0 is outside of the cursor, which has 8 x 4 pixels.")]
    [DataRow(8, 4, 0, 4, 128, "The hotspot 0, 4 is outside of the cursor, which has 8 x 4 pixels.")]
    [DataRow(8, 4, -1, 0, 128, "The hotspot -1, 0 is outside of the cursor, which has 8 x 4 pixels.")]
    [DataRow(8, 4, 0, 0, 127, "A cursor with 8 x 4 pixels has 128 bytes, and not 127.")]
    [DataRow(8, 4, 0, 0, 129, "A cursor with 8 x 4 pixels has 128 bytes, and not 129.")]
    [DataRow(8, 4, 0, 0, 0, "A cursor with 8 x 4 pixels has 128 bytes, and not 0.")]
    public async Task WrongImage_EndsOnlyItsSurface(int width, int height, int hotspotX, int hotspotY, int size, string reason)
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface good = await display.ShowSurfaceAsync(1);
        await good.SetCursorAsync(CursorShape.Move);
        await using TestSurface bad = await display.ShowSurfaceAsync(2);
        JsonRpcException end = await bad.SendWrongAsync(bad.Surface.SetCursorImageAsync(new CursorImage(width, height, hotspotX, hotspotY, new byte[size])));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, reason), (end.Code, end.Message));
        await display.WaitForPointerAsync((320, 240), CursorShape.Move);
    }

    [TestMethod]
    [DataRow("ZoomIn")]
    [DataRow("")]
    [DataRow("2")]
    [DataRow("Hand, Text")]
    [DataRow(" Hand")]
    public async Task ShapeOfANewerApp_IsTheArrow(string shape)
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await app.Surface.SetCursorAsync("hand");
        await display.WaitForPointerAsync((320, 240), CursorShape.Hand);
        await app.Surface.SetCursorAsync(shape);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        await app.AttachAsync(1); // The surface goes on.
    }

    [TestMethod]
    public async Task ThousandCursors_AreOneStepOfTheCard()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(PointerPresenter.GetPause(TestDisplay.Screen)));
        int count = display.Card!.Pointers.Count;
        for (int i = 0; i < 1000; i++) await app.Surface.SetCursorImageAsync(CreateImage(1 + i % 64, 64, i % 2, 0));
        await app.SettleAsync(display.Input);
        await app.AttachAsync(1); // It is answered after all messages before.
        Assert.HasCount(count, display.Card.Pointers, "The screen has shown nothing since then.");

        // The clock of the test moves by one refresh.
        await display.WaitForPointerAsync(static pointer => pointer is { Picture: { Width: 1 + 999 % 64, HotspotX: 1 } });
        Assert.HasCount(count + 1, display.Card.Pointers);
    }

    [TestMethod]
    public async Task Movements_DuringTheChangeOfTheCard_BecomeOne()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(PointerPresenter.GetPause(TestDisplay.Screen)));
        int count = display.Card!.Pointers.Count;
        await display.Input.SendAsync([.. Enumerable.Range(0, 100).Select(static _ => new InputEvent(1, Moved: new PointerMovement(1, 1)))]);
        await app.WaitForAsync(static item => item.Pointer == new PointerEvent(420, 340));
        await display.WaitForPointerAsync((420, 340), CursorShape.Arrow);
        Assert.HasCount(count + 1, display.Card.Pointers);
    }

    [TestMethod]
    public async Task CardWithoutPointer_GetsTheCursorInThePictureOfItsSurface()
    {
        await using TestDisplay display = await TestDisplay.StartAsync(new FakeCard(TestDisplay.Screen) { HasNoPointer = true });
        await display.Card!.NextAsync();
        await display.Input.SendAsync(new InputEvent(1, Pointer: s_middle));
        Assert.AreEqual((0u, 0), await display.Card.NextAsync());
        Assert.HasCount(1, display.Log.Where(static line => line.Contains("It has no cursor, so the CPU draws it")));
        Assert.AreEqual(GetPointer(320, 240, CursorShape.Arrow), display.Card.Pointers.Last(), "Where no surface is, it is the arrow.");
        await using TestSurface one = await display.CreateSurfaceAsync(1), two = await display.CreateSurfaceAsync(2);
        await one.SetCursorAsync(CursorShape.Hand);
        await two.SetCursorAsync(CursorShape.Hidden);
        await one.ShowAsync();
        Assert.AreEqual(GetPointer(320, 240, CursorShape.Hand), display.Card.Pointers.Last(), "Its first picture has its cursor already.");
        await two.ShowAsync();
        Assert.IsNull(display.Card.Pointers.Last());
        while (display.Card.HasNext) await display.Card.NextAsync();

        // One change is one picture, although the image is the same.
        await two.SetCursorAsync(CursorShape.Cross);
        Assert.AreEqual((2u, 1), await display.Card.NextAsync());
        Assert.AreEqual(GetPointer(320, 240, CursorShape.Cross), display.Card.Pointers.Last());
        await one.SetCursorAsync(CursorShape.Cross);
        await one.AttachAsync(1);
        await two.SettleAsync(display.Input);
        Assert.IsFalse(display.Card.HasNext, "Nothing has changed on the screen.");
    }

    [TestMethod]
    public async Task CardThatRefusesThePointer_GetsItInEachPicture()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await using TestSurface buffers = await display.CreateSurfaceAsync(2);
        await buffers.AttachAsync(memory: ImageMemory.DmaBuf);
        while (display.Card!.HasNext) await display.Card.NextAsync();
        display.Card.RefusesPointer = true;
        await display.Input.SendAsync(new InputEvent(1, Pointer: s_middle));
        Assert.AreEqual((1u, 1), await display.Card.NextAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await buffers.WaitForEndAsync()).Code, "The CPU cannot draw into the image of a GPU.");
        Assert.AreEqual(GetPointer(320, 240, CursorShape.Arrow), display.Card.Pointers.Last());
        await app.SetCursorAsync(CursorShape.Text);
        Assert.AreEqual((1u, 1), await display.Card.NextAsync());
        Assert.AreEqual(GetPointer(320, 240, CursorShape.Text), display.Card.Pointers.Last());
        Assert.HasCount(1, display.Log.Where(static line => line.Contains("does not take the picture of the pointer")));
    }

    [TestMethod]
    public async Task ScreenThatIsReplacedMeanwhile_SaysNothingAboutTheNextOne()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await app.AttachAsync(memory: ImageMemory.DmaBuf);
        await display.AdvanceAsync(PointerPresenter.GetPause(TestDisplay.Screen)); // After the picture of the arrow.
        display.Card!.LosesScreen = true;
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(1, 0)));
        await TestDisplay.WaitUntilAsync(() => !display.Card.LosesScreen);
        display.Card.Monitor = new ScreenInfo("Virtual-2", 640, 480, 60);
        display.Devices.Change();
        await display.WaitForPointerAsync((321, 240), CursorShape.Arrow);
        await app.AttachAsync(1); // The surface goes on.
        Assert.IsFalse(display.Log.Any(static line => line.Contains("does not take the picture of the pointer")));
    }

    [TestMethod]
    public async Task Capture_HasTheCursorOfTheScreen()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await app.SetCursorAsync(CursorShape.ResizeUpDown);
        await display.WaitForPointerAsync((320, 240), CursorShape.ResizeUpDown);
        (await display.OpenForCapture().CaptureAsync(null)).Pixels.Dispose();
        Assert.AreEqual(display.Card!.Pointer, display.Card.Captured);
        await app.SetCursorAsync(CursorShape.Hidden);
        await display.WaitForPointerAsync(static pointer => pointer is null);
        (await display.OpenForCapture().CaptureAsync(null)).Pixels.Dispose();
        Assert.IsNull(display.Card.Captured);
    }

    [TestMethod]
    public async Task LargerScreen_HasALargerCursor()
    {
        await using TestDisplay display = await StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.WaitForPointerAsync((320, 240), CursorShape.Arrow);
        display.Card!.Monitor = new ScreenInfo("Virtual-1", 3840, 2160, 60);
        display.Devices.Change();
        await display.WaitForPointerAsync(static pointer => pointer == new Pointer(1920, 1080, PointerPicture.Get(CursorShape.Arrow, 2160)!));
        Assert.AreEqual(2 * TestDisplay.GetPicture(CursorShape.Arrow).Height, display.Card.Pointer!.Picture.Height);
    }

    /// <summary>Starts the display with the pointer in the middle.</summary>
    private static async Task<TestDisplay> StartAsync()
    {
        TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync(); // Before the first picture, the pointer has no place.
        await display.Input.SendAsync(new InputEvent(1, Pointer: s_middle));
        return display;
    }

    private static Pointer GetPointer(int x, int y, CursorShape shape) => new Pointer(x, y, TestDisplay.GetPicture(shape));

    private static CursorImage CreateImage(int width, int height, int hotspotX, int hotspotY)
    {
        var pixels = new byte[width * height * 4];
        new byte[] { 2, 3, 4, 128 }.CopyTo(pixels, 0);
        return new CursorImage(width, height, hotspotX, hotspotY, pixels);
    }
}
