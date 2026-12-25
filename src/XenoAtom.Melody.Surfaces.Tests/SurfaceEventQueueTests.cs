// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Surfaces.Tests;

[TestClass]
public sealed class SurfaceEventQueueTests
{
    private readonly SurfaceEventQueue _queue = new();

    [TestMethod]
    public void Pointer_KeepsOnlyTheLastPositionBetweenOtherEvents()
    {
        _queue.Add(Pointer(1));
        _queue.Add(Pointer(2));
        _queue.Add(Button(isDown: true));
        _queue.Add(Pointer(3));
        _queue.Add(Pointer(4));
        _queue.Add(Button(isDown: false));
        Assert.AreEqual("pointer 2, Left down, pointer 4, Left up", ReadAll());
    }

    /// <summary>The user can have moved the pointer by one pixel only, from a place that a program has chosen.</summary>
    [TestMethod]
    public void PointerOfAProgram_IsNotHiddenByTheNextPosition()
    {
        _queue.Add(Pointer(1) with { IsFromProgram = true });
        _queue.Add(Pointer(2));
        _queue.Add(Pointer(3));
        _queue.Add(Button(isDown: true));
        _queue.Add(Pointer(4));
        bool[] marks = new bool[3];
        for (int i = 0; i < marks.Length; i++)
        {
            Assert.IsTrue(_queue.TryRead(out SurfaceEvent? item));
            marks[i] = item.IsFromProgram;
        }
        CollectionAssert.AreEqual(new[] { true, false, false }, marks);
    }

    [TestMethod]
    public void State_KeepsOnlyTheLastValue()
    {
        for (int i = 1; i <= 5000; i++)
        {
            _queue.Add(new SurfaceEvent(Resized: new SurfaceSize(i, i)));
            _queue.Add(new SurfaceEvent(CloseRequested: true));
            _queue.Add(new SurfaceEvent(HasFocus: i % 2 == 1));
        }
        Assert.AreEqual("5000x5000, close, focus False", ReadAll());
    }

    [TestMethod]
    public void FocusAndSize_DoNotMovePastInput()
    {
        _queue.Add(new SurfaceEvent(HasFocus: true));
        Assert.AreEqual("focus True", ReadAll());
        for (int i = 1; i <= 2; i++)
        {
            _queue.Add(new SurfaceEvent(HasFocus: false));
            _queue.Add(new SurfaceEvent(HasFocus: true));
            _queue.Add(new SurfaceEvent(Resized: new SurfaceSize(i, i)));
            _queue.Add(Button(isDown: true));
            _queue.Add(Button(isDown: false));
        }
        Assert.AreEqual("focus True, 1x1, Left down, Left up, focus True, 2x2, Left down, Left up", ReadAll());
    }

    [TestMethod]
    public void DroppedPointer_DoesNotLeaveClicksAtTheOldPlace()
    {
        _queue.Add(Pointer(1));
        for (int i = 1; i < SurfaceEventQueue.MaxCount; i++) _queue.Add(new SurfaceEvent(Scroll: new ScrollEvent(0, 1)));
        _queue.Add(Pointer(2) with { IsFromProgram = true });
        while (_queue.TryRead(out _)) { }
        _queue.Add(Button(isDown: true));
        _queue.Add(Button(isDown: false));
        Assert.AreEqual("", ReadAll());
        _queue.Add(Pointer(3));
        _queue.Add(Button(isDown: true));
        Assert.AreEqual("pointer 3, Left down", ReadAll());
    }

    [TestMethod]
    public void Overflow_StillTellsTheAppThatAProgramIntervened()
    {
        for (int i = 0; i < SurfaceEventQueue.MaxCount; i++) _queue.Add(new SurfaceEvent(Scroll: new ScrollEvent(0, 1)));
        for (int i = 0; i < SurfaceEventQueue.MaxCount; i++)
        {
            _queue.Add(Key("A", isDown: true) with { IsFromProgram = true });
            _queue.Add(new SurfaceEvent(Resized: new SurfaceSize(i, i)));
        }
        Assert.IsLessThanOrEqualTo(SurfaceEventQueue.MaxCount + 2, _queue.Count);
        bool marked = false;
        while (_queue.TryRead(out SurfaceEvent? item)) marked |= item.IsFromProgram;
        Assert.IsTrue(marked);
    }

    [TestMethod]
    public void Focus_IsToldOnlyWhenItChanges()
    {
        _queue.Add(new SurfaceEvent(HasFocus: false));
        Assert.AreEqual("", ReadAll());
        _queue.Add(new SurfaceEvent(HasFocus: true));
        Assert.AreEqual("focus True", ReadAll());
        _queue.Add(new SurfaceEvent(HasFocus: true));
        Assert.AreEqual("", ReadAll());
    }

    [TestMethod]
    public void KeysThatAreDown_GoUpBeforeTheFocusIsLost()
    {
        _queue.Add(new SurfaceEvent(HasFocus: true));
        _queue.Add(Key("A", isDown: true));
        _queue.Add(Key("B", isDown: true));
        _queue.Add(Key("B", isDown: false));
        _queue.Add(Button(isDown: true));
        _queue.Add(new SurfaceEvent(HasFocus: false));
        Assert.AreEqual("focus True, A down, B down, B up, Left down, A up, Left up, focus False", ReadAll());

        // What the user still holds is nothing for the app until it is pressed again.
        _queue.Add(new SurfaceEvent(HasFocus: true));
        _queue.Add(Key("A", isDown: true, isRepeat: true));
        _queue.Add(Key("A", isDown: false));
        _queue.Add(Button(isDown: false));
        _queue.Add(Key("A", isDown: true));
        _queue.Add(Key("A", isDown: true, isRepeat: true));
        Assert.AreEqual("focus True, A down, A repeat", ReadAll());
    }

    [TestMethod]
    public void AppThatDoesNotRead_LosesInputAndHasNoKeyThatStaysDown()
    {
        _queue.Add(Key("Held", isDown: true));
        for (int i = 0; i < 3000; i++)
        {
            _queue.Add(Key("A", isDown: true));
            _queue.Add(Key("A", isDown: false));
            _queue.Add(new SurfaceEvent(Scroll: new ScrollEvent(0, 1)));
        }
        _queue.Add(Key("Held", isDown: false));
        _queue.Add(new SurfaceEvent(CloseRequested: true));
        Assert.IsLessThanOrEqualTo(SurfaceEventQueue.MaxCount + 3, _queue.Count);

        var down = new HashSet<string>();
        string last = "";
        while (_queue.TryRead(out SurfaceEvent? surfaceEvent))
        {
            last = Format(surfaceEvent);
            if (surfaceEvent.Key is { } key) Assert.IsTrue(key.IsDown ? down.Add(key.Key) : down.Remove(key.Key), last);
        }
        Assert.IsEmpty(down);
        Assert.AreEqual("close", last);

        _queue.Add(Key("A", isDown: true));
        Assert.AreEqual("A down", ReadAll());
    }

    [TestMethod]
    public void EventsThatAreNotForTheApp_AreIgnored()
    {
        _queue.Add(new SurfaceEvent());
        _queue.Add(new SurfaceEvent(FreeImage: 1));
        _queue.Add(new SurfaceEvent(Shown: new ShownImage(1, default, default)));
        _queue.Add(new SurfaceEvent(CloseRequested: false));
        Assert.AreEqual("", ReadAll());
        Assert.AreEqual(0, _queue.Version);
    }

    internal static SurfaceEvent Key(string name, bool isDown, bool isRepeat = false) => new(Key: new KeyEvent(name, name[0], isDown, isRepeat, KeyModifiers.None, null));

    private static SurfaceEvent Button(bool isDown) => new(Button: new ButtonEvent(PointerButton.Left, isDown));

    private static SurfaceEvent Pointer(double x) => new(Pointer: new PointerEvent(x, 0));

    internal static string Format(SurfaceEvent surfaceEvent) => surfaceEvent switch
    {
        { Resized: { } size } => $"{size.Width}x{size.Height}",
        { HasFocus: { } hasFocus } => $"focus {hasFocus}",
        { CloseRequested: not null } => "close",
        { Key: { } key } => $"{key.Key} {(key.IsRepeat ? "repeat" : key.IsDown ? "down" : "up")}",
        { Button: { } button } => $"{button.Button} {(button.IsDown ? "down" : "up")}",
        { Pointer: { } pointer } => $"pointer {pointer.X}",
        { Scroll: { } scroll } => $"scroll {scroll.Y}",
        _ => surfaceEvent.ToString(),
    };

    private string ReadAll()
    {
        var events = new List<string>();
        while (_queue.TryRead(out SurfaceEvent? surfaceEvent)) events.Add(Format(surfaceEvent));
        return string.Join(", ", events);
    }
}
