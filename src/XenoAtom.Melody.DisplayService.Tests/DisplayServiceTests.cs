// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>What the service does with surfaces, keys and cards. There is no kernel, so the images have no pixels.</summary>
[TestClass]
public sealed class DisplayServiceTests
{
    private const int KeyA = 30, KeyTab = 15, KeyF4 = 62;

    [TestMethod]
    public async Task NewSurface_ComesToTheFrontWithItsFirstImage()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        FakeCard card = display.Card!;
        Assert.AreEqual((0u, 0), await card.NextAsync(), "Without an app, the screen is black.");
        Assert.AreEqual(TestDisplay.Screen, await FirstAsync(TestSurface.Open(display.Machine, 1).WatchScreensAsync()));

        await using TestSurface one = await display.CreateSurfaceAsync(1);
        Assert.AreEqual(new SurfaceEvent(Resized: new SurfaceSize(640, 480)), await one.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await one.NextAsync());
        Assert.AreEqual(1, await one.AttachAsync());
        await one.Surface.PresentAsync(2, null);
        Assert.AreEqual((1u, 2), await card.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await one.NextAsync());
        ShownImage shown = (await one.NextAsync()).Shown!;
        Assert.AreEqual(new ShownImage(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1 / 60.0)), shown);

        await using TestSurface two = await display.ShowSurfaceAsync(2);
        Assert.AreEqual((2u, 1), await card.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await one.NextAsync());
        SurfaceInfo[] surfaces = await display.OpenForCapture().ListSurfacesAsync();
        const string way = "Copied. It is a test.";
        CollectionAssert.AreEqual(new[] { new SurfaceInfo(2, "app.2", "Title 2", 640, 480, true, 1, TimeSpan.FromSeconds(1), way), new SurfaceInfo(1, "app.1", "Title 1", 640, 480, false, 1, TimeSpan.FromSeconds(1), way) }, surfaces);

        // When it ends, the one behind it is there again, without a new image.
        await two.DisposeAsync();
        Assert.AreEqual((1u, 2), await card.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await one.NextAsync());
        Assert.AreEqual(1, Assert.ContainsSingle(await display.OpenForCapture().ListSurfacesAsync()).ShownImages, "It is the same image.");
        await one.Surface.PresentAsync(1, null);
        Assert.AreEqual(1, (await one.NextAsync()).Shown!.Image);
        Assert.AreEqual(2, Assert.ContainsSingle(await display.OpenForCapture().ListSurfacesAsync()).ShownImages);
        Assert.AreEqual((1u, 1), await card.NextAsync());
        await one.DisposeAsync();
        Assert.AreEqual((0u, 0), await card.NextAsync());
        Assert.IsEmpty(await display.OpenForCapture().ListSurfacesAsync());
    }

    [TestMethod]
    public async Task Image_IsFree_WhenTheNextOneIsOnTheScreen()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.Card.NextAsync();
        display.Card.IsSlow = true;
        await app.Surface.PresentAsync(2, null);
        await app.Surface.PresentAsync(3, null);
        Assert.AreEqual((1u, 2), await display.Card.NextAsync());
        await app.SettleAsync(display.Input);
        Assert.IsFalse(display.Card.HasNext, "The third image has to wait for the refresh.");

        display.Card.Refresh();
        Assert.AreEqual((1u, 3), await display.Card.NextAsync());
        Assert.AreEqual(2, (await app.NextAsync()).Shown!.Image);
        Assert.AreEqual(new SurfaceEvent(FreeImage: 1), await app.NextAsync());
        await app.SettleAsync(display.Input);
        display.Card.Refresh();
        Assert.AreEqual(3, (await app.NextAsync()).Shown!.Image);
        Assert.AreEqual(new SurfaceEvent(FreeImage: 2), await app.NextAsync());
    }

    [TestMethod]
    public async Task AppBehindAnotherOne_IsNotShown_AndGetsNoImageBack()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        await using TestSurface behind = await display.ShowSurfaceAsync(1), front = await display.ShowSurfaceAsync(2);
        await display.Card.NextAsync();
        await display.Card.NextAsync();
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await behind.NextAsync());
        await behind.Surface.PresentAsync(2, null);
        await behind.Surface.PresentAsync(3, null);
        await front.Surface.PresentAsync(2, null);
        Assert.AreEqual((2u, 2), await display.Card.NextAsync());
        Assert.IsFalse(display.Card.HasNext);

        // A picture of it shows the newest image, although no screen has shown it.
        using OwnedFd _ = (await display.OpenForCapture().CaptureAsync(1)).Pixels;
        Assert.AreEqual(3, (await display.OpenForCapture().CaptureAsync(1)).Stride, "The fake card returns the number of the image here.");

        // The events of a surface are in order, so this one shows that nothing came before it.
        await front.DisposeAsync();
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await behind.NextAsync());
    }

    [TestMethod]
    public async Task Keys_GoOnlyToTheSurfaceInFront()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface one = await display.ShowSurfaceAsync(1), two = await display.ShowSurfaceAsync(2);
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await one.NextAsync());
        InputEvent down = Key("A", KeyA, isDown: true, text: "a"), up = Key("A", KeyA, isDown: false);
        await display.Input.SendAsync(down, down with { Key = down.Key! with { IsRepeat = true } });
        Assert.AreEqual(down.Key, (await two.WaitForAsync(static item => item.Key is not null)).Key);
        Assert.IsTrue((await two.NextAsync()).Key!.IsRepeat);

        // The key goes up when the other one is in front, which never saw it go down. The next key that it gets goes down again.
        await display.Input.SendAsync(Key(KeyNames.Tab, KeyTab, isDown: true, KeyModifiers.Alt), Key(KeyNames.Tab, KeyTab, isDown: false, KeyModifiers.Alt));
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await one.NextAsync());
        await display.Input.SendAsync(down with { Key = down.Key! with { IsRepeat = true } }, up, down, up);
        Assert.AreEqual(down.Key, (await one.NextAsync()).Key);
        Assert.AreEqual(up.Key, (await one.NextAsync()).Key);

        await display.Input.SendAsync(Key("F4", KeyF4, isDown: true, KeyModifiers.Alt), Key("F4", KeyF4, isDown: false, KeyModifiers.Alt));
        Assert.AreEqual(new SurfaceEvent(CloseRequested: true), await one.NextAsync());

        // The app behind sees that it loses the focus and gets it again, and no key between them.
        await one.DisposeAsync();
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await two.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await two.NextAsync());
    }

    [TestMethod]
    public async Task TwoKeyboards_AreOneForTheApp()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        InputEvent down = Key("A", KeyA, isDown: true, text: "a"), up = Key("A", KeyA, isDown: false), repeat = down with { Key = down.Key! with { IsRepeat = true } };
        InputEvent press = new(1, Button: new ButtonEvent(PointerButton.Left, IsDown: true)), release = new(1, Button: new ButtonEvent(PointerButton.Left, IsDown: false));

        // The key of the second one types its character, but it is down already. It is up when nobody holds it.
        await display.Input.SendAsync(down, down with { Device = 2 }, up, repeat with { Device = 2 }, up with { Device = 2 }, press, press with { Device = 2 }, release, release with { Device = 2 }, down);
        Assert.AreEqual(down.Key, (await app.NextAsync()).Key);
        Assert.AreEqual(repeat.Key, (await app.NextAsync()).Key);
        Assert.AreEqual(repeat.Key, (await app.NextAsync()).Key);
        Assert.AreEqual(up.Key, (await app.NextAsync()).Key);
        Assert.AreEqual(press.Button, (await app.NextAsync()).Button);
        Assert.AreEqual(release.Button, (await app.NextAsync()).Button);
        Assert.AreEqual(down.Key, (await app.NextAsync()).Key);
    }

    /// <summary>The app that asks a person whether something is allowed must not take the answer of a program.</summary>
    [TestMethod]
    public async Task InputOfAProgram_HasAMark()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface one = await display.ShowSurfaceAsync(1);
        ButtonEvent press = new(PointerButton.Left, IsDown: true), release = press with { IsDown = false };
        InputEvent down = Key("A", KeyA, isDown: true, text: "a"), up = Key("A", KeyA, isDown: false);
        await display.Input.SendAsync(down with { Device = 0 }, up with { Device = 0 }, down, up);
        await display.Input.SendAsync(new InputEvent(0, Button: press), new InputEvent(0, Button: release), new InputEvent(1, Button: press), new InputEvent(1, Button: release));
        foreach (bool isFromProgram in (bool[])[true, true, false, false, true, true, false, false]) Assert.AreEqual(isFromProgram, (await one.WaitForAsync(static item => item.Key is not null || item.Button is not null)).IsFromProgram);

        // Both movements can come as one.
        await display.Input.SendAsync(new InputEvent(0, Pointer: new PointerEvent(0.5, 0.5)), new InputEvent(1, Moved: new PointerMovement(1, 0)));
        Assert.IsTrue((await one.WaitForAsync(static item => item.Pointer == new PointerEvent(321, 240) || item is { Pointer: not null, IsFromProgram: true })).IsFromProgram);

        // The next app gets the pointer where a program has moved it.
        foreach ((int device, int x) in ((int, int)[])[(0, 326), (1, 331)])
        {
            await using TestSurface two = await display.ShowSurfaceAsync(2);
            await display.Input.SendAsync(new InputEvent(device, Moved: new PointerMovement(5, 0)));
            await two.WaitForAsync(item => item.Pointer == new PointerEvent(x, 240));
            await two.DisposeAsync();
            Assert.AreEqual(device == 0, (await one.WaitForAsync(item => item.Pointer == new PointerEvent(x, 240))).IsFromProgram);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void JoinedEvents_KeepTheMarkOfAProgram(bool isFirst)
    {
        foreach (SurfaceEvent item in (SurfaceEvent[])[new SurfaceEvent(Pointer: new PointerEvent(1, 1)), new SurfaceEvent(Scroll: new ScrollEvent(0, 1))])
        {
            var queue = new SurfaceEventQueue();
            queue.TryAdd(item with { IsFromProgram = isFirst });
            queue.TryAdd(item with { IsFromProgram = !isFirst });
            queue.TryAdd(item);
            IAsyncEnumerator<SurfaceEvent> events = queue.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
            Assert.IsTrue(events.MoveNextAsync().AsTask().IsCompletedSuccessfully);
            Assert.IsTrue(events.Current.IsFromProgram);
        }
    }

    [TestMethod]
    public async Task Pointer_IsInPixels_AndTheCardMovesIt()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        while (display.Card!.HasNext) await display.Card.NextAsync();
        await display.Input.SendAsync(new InputEvent(1, Pointer: new PointerEvent(1, 0.5)));
        Assert.AreEqual(new PointerEvent(639, 240), (await app.WaitForAsync(static item => item.Pointer is not null)).Pointer);
        await display.WaitForPointerAsync((639, 240), CursorShape.Arrow);
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(-9.5, -1000)), new InputEvent(1, Button: new ButtonEvent(PointerButton.Left, IsDown: true)), new InputEvent(1, Button: new ButtonEvent(PointerButton.Left, IsDown: false)));
        Assert.AreEqual(new PointerEvent(629.5, 0), (await app.NextAsync()).Pointer);
        Assert.IsTrue((await app.NextAsync()).Button!.IsDown);
        Assert.IsFalse((await app.NextAsync()).Button!.IsDown);
        await display.WaitForPointerAsync((629, 0), CursorShape.Arrow);
        Assert.IsFalse(display.Card.HasNext, "A movement needs no new picture.");
    }

    [TestMethod]
    public async Task CardWithoutPointer_GetsItInEachPicture()
    {
        await using TestDisplay display = await TestDisplay.StartAsync(new FakeCard(TestDisplay.Screen) { HasNoPointer = true });
        await display.Card!.NextAsync();
        await display.Input.SendAsync(new InputEvent(1, Moved: new PointerMovement(1, 1)));
        Assert.AreEqual((0u, 0), await display.Card.NextAsync());
        CollectionAssert.AreEqual(new Pointer?[] { null, new Pointer(321, 241, TestDisplay.GetPicture(CursorShape.Arrow)) }, display.Card.Pointers.ToArray());
    }

    [TestMethod]
    public async Task KeyboardThatIsGone_ReleasesItsKeys()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.Input.SendAsync(Key("A", KeyA, isDown: true, text: "a"), new InputEvent(1, Button: new ButtonEvent(PointerButton.Right, IsDown: true)));
        await app.WaitForAsync(static item => item.Button is not null);
        await display.Input.FailAsync();
        Assert.AreEqual(new KeyEvent("A", KeyA, IsDown: false, IsRepeat: false, KeyModifiers.None, null), (await app.NextAsync()).Key);
        Assert.AreEqual(new ButtonEvent(PointerButton.Right, IsDown: false), (await app.NextAsync()).Button);

        // The display asks again after a pause.
        await display.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        Assert.IsTrue(display.Log.Any(static line => line.Contains("The keyboard is gone.")));
        await display.Input.SendAsync(Key("A", KeyA, isDown: true, text: "a"));
        Assert.IsTrue((await app.NextAsync()).Key!.IsDown);
    }

    [TestMethod]
    public async Task AppThatDoesNotReadItsEvents_LosesItsSurface_AndNobodyElseDoes()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface good = await display.ShowSurfaceAsync(1);
        TestSurface bad = await display.CreateSurfaceAsync(2, isReading: false);
        await bad.AttachAsync();
        await bad.Surface.PresentAsync(1, null);
        await good.WaitForAsync(static item => item.HasFocus == false);

        // Its size, twice the focus and the first image are there already. Now there is room for no other event, and two keys are down.
        await TestDisplay.WaitUntilAsync(async () => (await display.OpenForCapture().WaitUntilQuietAsync(TimeSpan.Zero, TimeSpan.Zero)));
        var keys = new List<InputEvent>();
        for (int i = 0; i < (SurfaceEventQueue.Limit - 6) / 2; i++) keys.AddRange([Key("A", KeyA, isDown: true), Key("A", KeyA, isDown: false)]);
        keys.AddRange([Key("A", KeyA, isDown: true), Key(KeyNames.LeftShift, 42, isDown: true)]);
        await display.Input.SendAsync([.. keys]);
        await display.Input.FailAsync();
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await good.NextAsync());
        JsonRpcException reason = await Assert.ThrowsAsync<JsonRpcException>(() => bad.AttachAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, TestSurface.FindReason(reason).Code, reason.Message);
        await good.Surface.PresentAsync(2, null);
        await good.WaitForAsync(static item => item.Shown?.Image == 2);
    }

    [TestMethod]
    public async Task ImageThatIsNeverFinished_StopsNobodyElse()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        await using TestSurface bad = await display.ShowSurfaceAsync(1);
        await display.Card.NextAsync();
        var finished = new TaskCompletionSource();
        display.WaitUntilFinished = (image, dropped) => image is { User: 1, Number: 2 } ? finished.Task.WaitAsync(dropped) : Task.CompletedTask;
        await bad.Surface.PresentAsync(2, null);
        await bad.Surface.PresentAsync(3, null);
        await bad.SettleAsync(display.Input);
        Assert.IsFalse(display.Card.HasNext, "The third image is shown before the second one.");

        await using TestSurface good = await display.ShowSurfaceAsync(2);
        Assert.AreEqual((2u, 1), await display.Card.NextAsync());
        await good.DisposeAsync();
        Assert.AreEqual((1u, 1), await display.Card.NextAsync(), "The old picture has to be there again.");
        finished.SetResult();
        Assert.AreEqual((1u, 2), await display.Card.NextAsync());
        Assert.AreEqual((1u, 3), await display.Card.NextAsync());
    }

    [TestMethod]
    public async Task AppThatLeaves_WhileItsImageIsNeverFinished_LeavesNothing()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        display.WaitUntilFinished = static (image, dropped) => image.Number == 2 ? Task.Delay(Timeout.Infinite, dropped) : Task.CompletedTask;
        TestSurface app = await display.ShowSurfaceAsync(1);
        await display.Card.NextAsync();
        await app.Surface.PresentAsync(2, null);
        await app.SettleAsync(display.Input);
        await app.DisposeAsync();
        Assert.AreEqual((0u, 0), await display.Card.NextAsync());
        Assert.IsEmpty(await display.OpenForCapture().ListSurfacesAsync());
    }

    [TestMethod]
    public async Task ImageThatIsReplaced_WhileItsMemoryIsUsed_IsNoFault()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);

        // The GPU finishes in the same moment, so the display goes on with an image whose memory is closed.
        display.WaitUntilFinished = static (image, dropped) =>
        {
            var finished = new TaskCompletionSource();
            if (image.Number == 2) dropped.Register(() => finished.SetException(new ObjectDisposedException("The memory")));
            else finished.SetResult();
            return finished.Task;
        };
        await app.Surface.PresentAsync(2, null);
        Assert.AreEqual(4, await app.AttachAsync());
        await app.Surface.PresentAsync(4, null);
        await app.WaitForAsync(static item => item.Shown?.Image == 4);
    }

    [TestMethod]
    public async Task SurfaceWithoutAnImage_IsNotInFront()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        FakeCard card = display.Card!;
        await card.NextAsync();
        await using TestSurface good = await display.ShowSurfaceAsync(1), bad = await display.CreateSurfaceAsync(2);
        await card.NextAsync();
        await bad.AttachAsync();
        card.IsSlow = true;
        await good.Surface.PresentAsync(2, null);
        Assert.AreEqual((1u, 2), await card.NextAsync());

        // While the card is busy, the app takes its image back: with other images, or with the same one that is not finished anymore.
        await bad.Surface.PresentAsync(1, null);
        await bad.AttachAsync();
        Assert.HasCount(1, await display.OpenForCapture().ListSurfacesAsync());
        var isTakenBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        display.WaitUntilFinished = (image, dropped) =>
        {
            if (image.User != 2 || ++calls == 1) return Task.CompletedTask;
            isTakenBack.TrySetResult();
            return Task.Delay(Timeout.Infinite, dropped);
        };
        await bad.Surface.PresentAsync(4, null);
        await bad.Surface.PresentAsync(4, null);
        await isTakenBack.Task.WaitAsync(TestSurface.Timeout);
        Assert.HasCount(1, await display.OpenForCapture().ListSurfacesAsync());
        await good.Surface.PresentAsync(3, null);
        await good.SettleAsync(display.Input);
        card.Refresh();
        Assert.AreEqual((1u, 3), await card.NextAsync());

        // It is still a good surface.
        display.WaitUntilFinished = static (_, _) => Task.CompletedTask;
        await bad.Surface.PresentAsync(4, null);
        card.Refresh();
        Assert.AreEqual((2u, 4), await card.NextAsync());
        card.Refresh();
    }

    [TestMethod]
    public async Task FinishedImage_BehindOneThatIsTakenBack_IsShown()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        display.WaitUntilFinished = static (image, dropped) => image.Number == 2 ? Task.Delay(Timeout.Infinite, dropped) : Task.CompletedTask;
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        await display.Card.NextAsync();
        await app.Surface.PresentAsync(2, null);
        await app.Surface.PresentAsync(3, null);
        await app.Surface.PresentAsync(2, null);
        Assert.AreEqual((1u, 3), await display.Card.NextAsync());
    }

    [TestMethod]
    public async Task WrongCalls_EndOnlyTheirSurface()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface good = await display.ShowSurfaceAsync(1);
        TestSurface bad = await display.ShowSurfaceAsync(1);
        Assert.AreEqual("The surface never had an image 4.", (await bad.PresentWrongAsync(4)).Message);

        display.WaitUntilFinished = static (image, _) => image.Number == 2 ? throw new InvalidOperationException("It is no fence.") : Task.CompletedTask;
        bad = await display.ShowSurfaceAsync(1);
        Assert.AreEqual("It is no fence.", (await bad.PresentWrongAsync(2)).Message);

        // Without this, the image waits for ever, and all later ones behind it.
        display.WaitUntilFinished = static (image, _) => image.Number == 2 ? throw new LinuxException(LinuxError.TooManyOpenFiles) : Task.CompletedTask;
        bad = await display.ShowSurfaceAsync(1);
        Assert.Contains("cannot wait for the image", (await bad.PresentWrongAsync(2)).Message);

        bad = await display.ShowSurfaceAsync(1);
        display.Card!.OnShow = static image =>
        {
            if (image?.Number == 3) throw new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, "The GPU does not finish.");
        };
        Assert.AreEqual("The GPU does not finish.", (await bad.PresentWrongAsync(3)).Message);

        // The numbers of images that were replaced are no error, because the message can be on its way.
        Assert.AreEqual(4, await good.AttachAsync());
        await good.Surface.PresentAsync(1, null);
        await good.Surface.PresentAsync(4, null);
        Assert.AreEqual(4, (await good.WaitForAsync(static item => item.Shown is not null)).Shown!.Image);
        Assert.HasCount(1, await display.OpenForCapture().ListSurfacesAsync());
    }

    [TestMethod]
    public async Task ApplicationWithTooMuch_IsRefused()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        var limits = new SurfaceLimits();
        List<TestSurface> surfaces = [];
        for (int i = 0; i < limits.Surfaces; i++) surfaces.Add(await display.CreateSurfaceAsync(1));
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await Assert.ThrowsAsync<JsonRpcException>(() => display.CreateSurfaceAsync(1))).Code, "Another connection of the same app does not help.");
        for (int i = 0; i < limits.Images / limits.ImagesPerSurface; i++) await surfaces[i].AttachAsync(limits.ImagesPerSurface);
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await Assert.ThrowsAsync<JsonRpcException>(() => surfaces[^1].AttachAsync(1))).Code);
        await using (await display.ShowSurfaceAsync(2))
        {
        }

        // What ends is free again.
        await surfaces[0].DisposeAsync();
        await TestDisplay.WaitUntilAsync(async () =>
        {
            try
            {
                await surfaces[^1].AttachAsync(1);
                return true;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Exhausted)
            {
                return false;
            }
        });
    }

    [TestMethod]
    public async Task ImageThatTheCardRefuses_HasTheReason()
    {
        await using TestDisplay display = await TestDisplay.StartAsync(new FakeCard(TestDisplay.Screen) { Refusal = "The screen cannot read it." });
        await using TestSurface app = await display.CreateSurfaceAsync(1);
        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => app.AttachAsync(memory: ImageMemory.DmaBuf));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, "The screen cannot read it."), (refused.Code, refused.Message));

        // The surface is still good, and the images of the call that has failed count no more.
        for (int i = 0; i < 20; i++) await Assert.ThrowsAsync<JsonRpcException>(() => app.AttachAsync(8, ImageMemory.DmaBuf));
        await app.ShowAsync();
    }

    [TestMethod]
    public async Task Crash_IsOnlyAPause_AndTheSameAppIsInFront()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        TestSurface one = await display.ShowSurfaceAsync(1), two = await display.ShowSurfaceAsync(2);
        Assert.IsFalse(display.HasKept);
        await display.CrashAsync(2, 1);
        await TestDisplay.WaitUntilAsync(() => display.HasKept);
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await one.WaitForEndAsync()).Code);
        await two.WaitForEndAsync();

        // The app that was behind comes first. It gets neither the screen nor the keys.
        await display.OpenForCapture().GetFormatsAsync();
        one = await display.CreateSurfaceAsync(1);
        await one.AttachAsync();
        await one.Surface.PresentAsync(1, null);
        await display.Input.SendAsync(Key("A", KeyA, isDown: true, text: "a"));
        await display.OpenForCapture().ListSurfacesAsync();
        Assert.IsFalse(display.Card!.HasNext, "The old picture has to stay.");
        two = await display.ShowSurfaceAsync(2);
        Assert.AreEqual((2u, 1), await display.Card.NextAsync());
        await two.DisposeAsync();
        Assert.AreEqual(new SurfaceEvent(Resized: new SurfaceSize(640, 480)), await one.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await one.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await one.NextAsync());
    }

    [TestMethod]
    public async Task AppThatDoesNotComeBackAfterACrash_LosesItsPlace()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        TestSurface one = await display.ShowSurfaceAsync(1), two = await display.ShowSurfaceAsync(2);
        await display.CrashAsync(2, 1);
        one = await display.CreateSurfaceAsync(1);
        await one.AttachAsync();
        await one.Surface.PresentAsync(1, null);
        await display.AdvanceAsync(DisplayService.ReturnTime);
        Assert.AreEqual((1u, 1), await display.Card!.NextAsync());
    }

    [TestMethod]
    public async Task ScreenThatAppearsLater_IsUsed()
    {
        await using TestDisplay display = await TestDisplay.StartAsync(card: null);
        IDisplay all = display.OpenForCapture();
        Assert.IsEmpty(await FirstArrayAsync(all));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(() => all.CaptureAsync(null))).Code);
        Assert.IsEmpty((await all.GetFormatsAsync()).DmaBuf);
        await using TestSurface app = await display.CreateSurfaceAsync(1);
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await app.NextAsync());
        Assert.Contains("no screen", (await Assert.ThrowsAsync<JsonRpcException>(() => app.AttachAsync(memory: ImageMemory.DmaBuf))).Message);

        // First the card, then its monitor, then a larger one.
        display.Card = new FakeCard(null);
        display.Devices.Change();
        await TestDisplay.WaitUntilAsync(() => display.Log.Any(static line => line.Contains("The card test has no monitor.")));
        display.Card.Monitor = TestDisplay.Screen;
        display.Devices.Change();
        Assert.AreEqual(new SurfaceSize(640, 480), (await app.NextAsync()).Resized);
        await app.ShowAsync();
        display.Card.Monitor = TestDisplay.Screen with { Width = 1920, Height = 1080 };
        display.Devices.Change();
        Assert.AreEqual(new SurfaceSize(1920, 1080), (await app.WaitForAsync(static item => item.Resized is not null)).Resized);
        Assert.AreEqual(1920, (await FirstAsync(all.WatchScreensAsync())).Width);
        Assert.IsFalse(display.Card.IsDisposed);
    }

    [TestMethod]
    public async Task DevicesThatDoNotAnswer_AreAskedAgain_AndThePictureStays()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        display.Devices.Fail();
        await display.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        Assert.IsTrue(display.Log.Any(static line => line.Contains("The devices are gone.")));
        display.Card!.Monitor = TestDisplay.Screen with { Width = 1920, Height = 1080 };
        display.Devices.Change();
        Assert.AreEqual(new SurfaceSize(1920, 1080), (await app.WaitForAsync(static item => item.Resized is not null)).Resized, "The surface is still the same.");
    }

    [TestMethod]
    public async Task OtherCard_EndsOnlyTheSurfacesThatItCannotKnow()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        FakeCard before = display.Card!;
        await using TestSurface shared = await display.ShowSurfaceAsync(1), buffers = await display.CreateSurfaceAsync(2);
        await buffers.AttachAsync(memory: ImageMemory.DmaBuf);
        display.Card = new FakeCard(TestDisplay.Screen);
        display.Devices.Change();
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, (await buffers.WaitForEndAsync()).Code);
        Assert.AreEqual((1u, 1), await display.Card.NextAsync());
        Assert.IsTrue(before.IsDisposed);
        await shared.Surface.PresentAsync(2, null);
        await shared.WaitForAsync(static item => item.Shown?.Image == 2);
    }

    [TestMethod]
    [DataRow("card")]
    [DataRow("GPU")]
    [DataRow("pointer")]
    public async Task SurfaceThatGetsImagesOfAGpu_WhileTheyBecomeOld_EndsAndKeepsItsPlace(string changed)
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1), front = await display.ShowSurfaceAsync(2);
        FakeCard before = display.Card!;
        var preparation = new TaskCompletionSource();
        before.Preparation = preparation.Task;
        Task<int> attach = app.AttachAsync(memory: ImageMemory.DmaBuf);
        await TestDisplay.WaitUntilAsync(() => before.MostPreparations == 1);
        if (changed == "card")
        {
            display.Card = new FakeCard(TestDisplay.Screen);
            display.Devices.Change();
            await TestDisplay.WaitUntilAsync(() => before.IsDisposed);
        }
        else if (changed == "pointer")
        {
            before.RefusesPointer = true;
            await display.Input.SendAsync(new InputEvent(1, Pointer: new PointerEvent(0.5, 0.5)));
            await TestDisplay.WaitUntilAsync(() => display.Log.Any(static line => line.Contains("does not take the picture of the pointer")));
        }
        else
        {
            await display.Machine.UseSettingsAsync(new DisplaySettings { UseGpu = false });
        }
        preparation.SetResult();
        await Assert.ThrowsAsync<JsonRpcException>(() => attach);
        JsonRpcException reason = await app.WaitForEndAsync();
        Assert.AreEqual((JsonRpcErrorCodes.Unavailable, "The display can show other images now than a moment ago. Create the surface again."), (reason.Code, reason.Message));

        TestSurface next = await display.CreateSurfaceAsync(1);
        await next.AttachAsync();
        await next.Surface.PresentAsync(1, null);
        Assert.AreEqual("app.2 app.1", string.Join(' ', (await display.OpenForCapture().ListSurfacesAsync()).Select(static surface => surface.App)));
    }

    /// <summary>The setting is live, so no app loses its window or its place.</summary>
    [TestMethod]
    public async Task GpuThatIsTurnedOffAndOn_KeepsEachAppAtItsPlace()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        IDisplay all = display.OpenForCapture();
        TestSurface back = await display.ShowSurfaceAsync(1, ImageMemory.DmaBuf), middle = await display.ShowSurfaceAsync(2), front = await display.ShowSurfaceAsync(3, ImageMemory.DmaBuf);
        for (int i = 0; i < 4; i++) await display.Card!.NextAsync();
        Assert.AreEqual("226:128", (await all.GetFormatsAsync()).RenderNode);

        Task change = display.Machine.UseSettingsAsync(new DisplaySettings { UseGpu = false });
        JsonRpcException reason = await back.WaitForEndAsync();
        Assert.AreEqual((JsonRpcErrorCodes.Unavailable, "The display only copies images in shared memory from now on, because its settings turn the GPU off. Create the surface again."), (reason.Code, reason.Message));
        await front.WaitForEndAsync();
        Assert.IsNull((await all.GetFormatsAsync()).RenderNode);
        Assert.IsFalse(display.Card!.UsesGpu);
        back = await display.CreateSurfaceAsync(1);
        Assert.Contains("There is no GPU.", (await Assert.ThrowsAsync<JsonRpcException>(() => back.AttachAsync(memory: ImageMemory.DmaBuf))).Message);
        await back.AttachAsync();
        await back.Surface.PresentAsync(1, null);

        // The next keys are for the app in front, so they do not go to the one behind it, and the picture stays.
        await display.Input.SendAsync(Key("A", KeyA, isDown: true, text: "a"));
        Assert.HasCount(2, await all.ListSurfacesAsync());
        Assert.IsFalse(display.Card.HasNext || change.IsCompleted);
        front = await display.ShowSurfaceAsync(3);
        await change.WaitAsync(TestSurface.Timeout);
        Assert.AreEqual("app.3 app.2 app.1", string.Join(' ', (await all.ListSurfacesAsync()).Select(static surface => surface.App)));
        Assert.IsFalse(middle.TakeAll().Any(static item => item.Key is not null));

        // Nobody has confirmed it. Now all apps have to ask again what the display can show.
        change = display.Machine.UseSettingsAsync(new DisplaySettings());
        foreach (TestSurface surface in (TestSurface[])[back, middle, front]) Assert.AreEqual("The display can show images of the GPU from now on. Create the surface again.", (await surface.WaitForEndAsync()).Message);
        Assert.IsTrue(display.Card.UsesGpu);
        front = await display.ShowSurfaceAsync(3, ImageMemory.DmaBuf);
        await change.WaitAsync(TestSurface.Timeout);
        middle = await display.CreateSurfaceAsync(2);
        await middle.AttachAsync();
        await middle.Surface.PresentAsync(1, null);

        // The first app does not come back, and has its place for two seconds.
        await TestDisplay.WaitUntilAsync(() => display.LastFile!.Text == "app.3\napp.2\napp.1");
        await display.AdvanceAsync(DisplayService.ReturnTime);
        await TestDisplay.WaitUntilAsync(() => display.LastFile!.Text == "app.3\napp.2");
        Assert.IsTrue(display.Card.UsesGpu);
    }

    [TestMethod]
    public async Task OtherUseOfTheGpu_IsConfirmedByAPictureAfterIt()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.CreateSurfaceAsync(1);
        await app.AttachAsync();
        FakeCard card = display.Card!;
        await card.NextAsync();
        await TestDisplay.WaitUntilAsync(() => display.Log.Any(static line => line.Contains("The way to the screen")));
        card.IsSlow = true;
        await app.Surface.PresentAsync(1, null);
        await card.NextAsync();
        Task change = display.Machine.UseSettingsAsync(new DisplaySettings { UseGpu = false });
        await display.OpenForCapture().ListSurfacesAsync();
        Assert.IsTrue(card.UsesGpu, "The picture before is still on its way.");
        card.Refresh();
        Assert.AreEqual((1u, 1), await card.NextAsync());
        await display.OpenForCapture().ListSurfacesAsync();
        Assert.IsFalse(card.UsesGpu || change.IsCompleted);
        card.Refresh();
        await change.WaitAsync(TestSurface.Timeout);

        // The next card has the same settings from its first picture on, and a machine without a screen has nothing to show.
        display.Card = new FakeCard(null);
        display.Devices.Change();
        await TestDisplay.WaitUntilAsync(() => card.IsDisposed);
        Assert.IsFalse(display.Card.UsesGpu);
        await display.Machine.UseSettingsAsync(new DisplaySettings()).WaitAsync(TestSurface.Timeout);
        Assert.IsTrue(display.Card.UsesGpu);
    }

    /// <summary>System has waited long enough for the new value, and gives the old one to the same process. It counts at once, whatever has become of the change before.</summary>
    /// <param name="hasBegun">Whether the card already uses the new value, and shows no picture with it. Otherwise the picture from before is still on its way.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChangeOfTheGpuThatDoesNotEnd_GoesBackInTheSameProcess(bool hasBegun)
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        FakeCard card = display.Card!;
        while (card.HasNext) await card.NextAsync();
        card.NeverShows = hasBegun;
        card.IsSlow = !hasBegun;
        if (!hasBegun)
        {
            await app.Surface.PresentAsync(1, null);
            await card.NextAsync();
        }

        using var gaveUp = new CancellationTokenSource();
        Task<string?> change = UseAsync(false, gaveUp.Token);
        if (hasBegun) await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(TimeSpan.FromMilliseconds(100)));
        else await display.OpenForCapture().ListSurfacesAsync();
        Assert.AreEqual((!hasBegun, false), (card.UsesGpu, change.IsCompleted));
        await gaveUp.CancelAsync();
        await Assert.ThrowsAsync<Exception>(() => change);

        Task<string?> back = UseAsync(true, CancellationToken.None);
        await display.OpenForCapture().ListSurfacesAsync();
        Assert.IsFalse(back.IsCompleted);
        if (hasBegun)
        {
            card.NeverShows = false;
            await TestDisplay.WaitUntilAsync(() =>
            {
                display.Time.Advance(TimeSpan.FromMilliseconds(100)); // Until the card is asked again. Then the app has its time to come back, because the GPU is there again.
                return back.IsCompleted;
            });
        }
        else
        {
            // The picture that was on its way does not count, although it is one with the old value.
            card.Refresh();
            await card.NextAsync();
            await display.OpenForCapture().ListSurfacesAsync();
            Assert.IsFalse(back.IsCompleted);
            card.Refresh();
        }
        Assert.IsNull(await back.WaitAsync(TestSurface.Timeout));
        Assert.IsTrue(card.UsesGpu);
        Assert.IsNotNull((await display.OpenForCapture().GetFormatsAsync()).RenderNode);

        Task<string?> UseAsync(bool usesGpu, CancellationToken cancellationToken) => display.Machine.Process.UseSettingsAsync("melody.display", $$"""{"useGpu":{{(usesGpu ? "true" : "false")}}}""", cancellationToken);
    }

    /// <summary>The driver of the card can fail without the GPU too. The answer comes when the picture is there, or System takes the values back.</summary>
    [TestMethod]
    public async Task OtherUseOfTheGpu_WaitsForACardThatFails()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        display.Card!.NeverShows = true;
        Task change = display.Machine.UseSettingsAsync(new DisplaySettings { UseGpu = false });
        await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(TimeSpan.FromMilliseconds(100)));
        Assert.IsFalse(change.IsCompleted);

        // Without a screen, there is no picture to wait for.
        display.Card = new FakeCard(null);
        display.Devices.Change();
        await TestDisplay.WaitUntilAsync(() =>
        {
            display.Time.Advance(TimeSpan.FromMilliseconds(100)); // The card is asked again and again, and the change of the card can come after any of these times.
            return change.IsCompleted;
        });
        await change;
    }

    [TestMethod]
    public async Task CardThatFails_IsAskedAgain_AndIsInTheLogOnce()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.CreateSurfaceAsync(1);
        await app.AttachAsync(count: 3);
        await app.Surface.PresentAsync(1, null);
        await app.WaitForAsync(static item => item.Shown?.Image == 1);
        display.Card!.OnShow = static _ => throw new InvalidOperationException("The card has no memory.");
        await app.Surface.PresentAsync(2, null);
        await app.Surface.PresentAsync(3, null);
        await display.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(TimeSpan.FromMilliseconds(200)));

        // The app has no free image, so nothing but the display itself can try it again. Each image has its turn.
        display.Card.OnShow = null;
        await display.AdvanceAsync(TimeSpan.FromMilliseconds(200));
        Assert.AreEqual(2, (await app.NextAsync()).Shown!.Image);
        Assert.AreEqual(new SurfaceEvent(FreeImage: 1), await app.NextAsync());
        Assert.AreEqual(3, (await app.NextAsync()).Shown!.Image);
        Assert.HasCount(1, display.Log.Where(static line => line.Contains("The card does not show the picture.")));
    }

    [TestMethod]
    [DataRow(false, JsonRpcErrorCodes.InvalidParams, DisplayName = "Because of the image")]
    [DataRow(true, JsonRpcErrorCodes.Unavailable, DisplayName = "Because the card does not draw the pointer anymore")]
    public async Task ImageThatHasNoWayAnymore_EndsItsSurface(bool hasNoPointer, int code)
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await display.Card!.NextAsync();
        await using TestSurface good = await display.ShowSurfaceAsync(1), bad = await display.ShowSurfaceAsync(2);
        await display.Card.NextAsync();
        await display.Card.NextAsync();
        (display.Card.WhyNoWay, display.Card.HasNoPointer) = ("The card has refused the image.", hasNoPointer);
        JsonRpcException reason = await bad.PresentWrongAsync(2);
        Assert.AreEqual((code, "The card has refused the image."), (reason.Code, reason.Message));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "The card refuses the picture")]
    [DataRow(true, DisplayName = "The card never says that the screen shows it")]
    public async Task Keys_GoToWhatTheScreenShows(bool isAccepted)
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        TestSurface one = await display.ShowSurfaceAsync(1);
        await using TestSurface two = await display.CreateSurfaceAsync(2);
        await two.AttachAsync();
        display.Card!.OnShow = image =>
        {
            display.Card.NeverShows = image?.User == 2;
            if (display.Card.NeverShows && !isAccepted) throw new InvalidOperationException("The card has no memory.");
        };
        await two.Surface.PresentAsync(1, null);
        await TestDisplay.WaitUntilAsync(() => display.Clock.IsWaiting(TimeSpan.FromMilliseconds(100)));

        // The screen still shows the first app, and nobody sees that another one is in front of it.
        CollectionAssert.AreEqual(new[] { ("app.2", false), ("app.1", true) }, (await display.OpenForCapture().ListSurfacesAsync()).Select(static surface => (surface.App, surface.HasFocus)).ToArray());
        InputEvent down = Key("A", KeyA, isDown: true, text: "a"), up = Key("A", KeyA, isDown: false);
        await display.Input.SendAsync(down, up);
        Assert.AreEqual(down.Key, (await one.NextAsync()).Key);
        Assert.AreEqual(up.Key, (await one.NextAsync()).Key);
        CapturedImage picture = await display.OpenForCapture().CaptureAsync(null);
        using (picture.Pixels) Assert.AreEqual(1u, picture.Format, "The fake card returns the user of the image here.");

        // When it ends, the keys go to nobody.
        await one.DisposeAsync();
        await TestDisplay.WaitUntilAsync(async () => (await display.OpenForCapture().ListSurfacesAsync()).Length == 1);
        await display.Input.SendAsync(down, up, new InputEvent(1, Pointer: new PointerEvent(0, 0)));
        await display.WaitForPointerAsync((0, 0), CursorShape.Arrow);
        (display.Card.OnShow, display.Card.NeverShows) = (null, false);
        await display.AdvanceAsync(TimeSpan.FromMilliseconds(100));
        Assert.AreEqual(new SurfaceEvent(Resized: new SurfaceSize(640, 480)), await two.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await two.NextAsync());
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await two.NextAsync());
        Assert.AreEqual(new SurfaceEvent(Pointer: new PointerEvent(0, 0)), await two.NextAsync(), "It has to know where the pointer is.");
        Assert.AreEqual(1, (await two.NextAsync()).Shown!.Image);
    }

    [TestMethod]
    public async Task ScreenThatIsGone_TakesTheKeysAway()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        display.Card!.Monitor = null;
        display.Devices.Change();
        Assert.AreEqual(new SurfaceEvent(HasFocus: false), await app.NextAsync());
        display.Card.Monitor = TestDisplay.Screen;
        display.Devices.Change();
        Assert.AreEqual(new SurfaceEvent(HasFocus: true), await app.WaitForAsync(static item => item.HasFocus is not null));
    }

    [TestMethod]
    public async Task PreparationWaitingForItsTurn_DoesNotUseAReplacedCard()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface first = await display.ShowSurfaceAsync(1), second = await display.ShowSurfaceAsync(2);
        FakeCard before = display.Card!;
        var preparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        before.Preparation = preparation.Task;
        Task<int> drawing = first.AttachAsync(memory: ImageMemory.DmaBuf);
        await TestDisplay.WaitUntilAsync(() => before.MostPreparations == 1);
        Task<int> waiting = second.AttachAsync(memory: ImageMemory.DmaBuf);
        // The second call on this connection proves the first one has entered AttachImagesAsync.
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, (await Assert.ThrowsAsync<JsonRpcException>(() => second.AttachAsync())).Code);
        display.Card = new FakeCard(TestDisplay.Screen);
        display.Devices.Change();
        await TestDisplay.WaitUntilAsync(() => before.IsDisposed);
        preparation.SetResult();
        await Assert.ThrowsAsync<JsonRpcException>(() => drawing);
        await Assert.ThrowsAsync<JsonRpcException>(() => waiting);
        Assert.IsFalse(before.PreparedAfterDisposal);
    }

    [TestMethod]
    public async Task ManyImagesOfAGpu_AreMadeKnownOneByOne()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        List<TestSurface> surfaces = [];
        for (uint i = 1; i <= 4; i++) surfaces.Add(await display.CreateSurfaceAsync(i));
        await Task.WhenAll(surfaces.Select(static surface => surface.AttachAsync(memory: ImageMemory.DmaBuf)));
        Assert.AreEqual(1, display.Card!.MostPreparations, "The pictures of the others have to wait for all of them.");
    }

    [TestMethod]
    public async Task SurfaceWithTooManyCalls_Ends()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.CreateSurfaceAsync(1), bad = await display.CreateSurfaceAsync(2);
        await app.AttachAsync();
        await bad.AttachAsync();

        // The image loses its place each time, but the call of before still has its fence.
        var ends = new TaskCompletionSource();
        display.WaitUntilFinished = (_, _) => ends.Task;
        for (int i = 0; i < 16; i++)
        {
            await app.Surface.PresentAsync(1, null);
            await bad.Surface.PresentAsync(1, null);
        }
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await bad.PresentWrongAsync(1)).Code);
        ends.SetResult();
        await app.WaitForAsync(static item => item.Shown?.Image == 1);
    }

    [TestMethod]
    public async Task ServiceWithoutDescriptors_GoesOn()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        display.HasNoDescriptors = true;
        await using TestSurface one = await display.ShowSurfaceAsync(1);
        await TestDisplay.WaitUntilAsync(() => display.Log.Any(static line => line.Contains("The order of the apps")));
        display.HasNoDescriptors = false;
        await using TestSurface two = await display.ShowSurfaceAsync(2);
        await TestDisplay.WaitUntilAsync(() => display.LastFile?.Text == "app.2\napp.1");
    }

    [TestMethod]
    public async Task Pictures_NeedThePermission()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        IDisplay ordinary = TestSurface.Open(display.Machine, 2);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsAsync<JsonRpcException>(() => ordinary.CaptureAsync(null))).Code);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsAsync<JsonRpcException>(() => ordinary.CaptureAsync(1))).Code);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsAsync<JsonRpcException>(() => ordinary.ListSurfacesAsync())).Code);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsAsync<JsonRpcException>(() => ordinary.WaitUntilQuietAsync(default, default))).Code);

        CapturedImage picture = await display.OpenForCapture().CaptureAsync(null);
        using (picture.Pixels) Assert.AreEqual((640, 480), (picture.Width, picture.Height));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(() => display.OpenForCapture().CaptureAsync(9))).Code);
    }

    [TestMethod]
    public async Task Quiet_BeginsAfterTheLastPicture()
    {
        await using TestDisplay display = await TestDisplay.StartAsync();
        await using TestSurface app = await display.ShowSurfaceAsync(1);
        IDisplay all = display.OpenForCapture();
        Assert.IsTrue(await all.WaitUntilQuietAsync(TimeSpan.Zero, TimeSpan.Zero));
        Assert.IsFalse(await all.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.Zero));
        display.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue(await all.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.Zero));

        // It is not quiet anymore while the next picture is on its way to the screen.
        display.Card!.IsSlow = true;
        while (display.Card.HasNext) await display.Card.NextAsync();
        await app.Surface.PresentAsync(3, null);
        await display.Card.NextAsync();
        Assert.IsFalse(await all.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.Zero));
        display.Card.IsSlow = false;
        display.Card.Refresh();
        await app.WaitForAsync(static item => item.Shown?.Image == 3);

        // A new picture begins the time again, and the call waits for the rest of it.
        await app.Surface.PresentAsync(2, null);
        await app.WaitForAsync(static item => item.Shown?.Image == 2);
        Assert.IsFalse(await all.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.Zero));
        Task<bool> quiet = all.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        await display.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.IsTrue(await quiet);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, (await Assert.ThrowsAsync<JsonRpcException>(() => all.WaitUntilQuietAsync(TimeSpan.FromSeconds(-1), TimeSpan.Zero))).Code);
    }

    private static InputEvent Key(string name, int code, bool isDown, KeyModifiers modifiers = KeyModifiers.None, string? text = null) => new(1, Key: new KeyEvent(name, code, isDown, IsRepeat: false, modifiers, text));

    private static async Task<ScreenInfo> FirstAsync(IAsyncEnumerable<ScreenInfo[]> screens)
    {
        await foreach (ScreenInfo[] state in screens)
        {
            if (state is [{ } screen]) return screen;
        }
        throw new InvalidOperationException("The stream has ended.");
    }

    private static async Task<ScreenInfo[]> FirstArrayAsync(IDisplay display)
    {
        await foreach (ScreenInfo[] state in display.WatchScreensAsync()) return state;
        throw new InvalidOperationException("The stream has ended.");
    }
}
