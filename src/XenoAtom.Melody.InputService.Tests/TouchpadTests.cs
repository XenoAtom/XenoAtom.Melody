// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.Devices;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>What the fingers on a touchpad do, from the bytes of the kernel. The places are in mm, and the times in milliseconds.</summary>
[TestClass]
public sealed class TouchpadTests
{
    /// <summary>The time between two packets, and the way of a finger in it that is a normal speed: 50 mm/s.</summary>
    private const double Interval = 10, Step = 0.5;

    private const double StepPixels = Step * Touchpad.PixelsPerMillimeter;

    private static readonly ButtonEvent s_leftDown = new(PointerButton.Left, true), s_leftUp = new(PointerButton.Left, false), s_rightDown = new(PointerButton.Right, true), s_rightUp = new(PointerButton.Right, false);

    private readonly EventStream _events = new();
    private readonly EventQueue _reader;

    public TouchpadTests() => _reader = _events.AddReader();

    [TestMethod]
    [DataRow(5, 40, true)]
    [DataRow(5, 12, true)]
    [DataRow(2, 100, true)]
    [DataRow(0, 40, true)]
    public void OneFinger_MovesThePointerByItsWay_OnEachPad(int slots, int unitsPerMillimeter, bool hasResolution)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots, unitsPerMillimeter, hasResolution));
        pad.Touch(0, 30, 20);
        pad.Wait(Touchpad.TapMicroseconds / 1000.0);
        pad.Slide(0, 0, 0, 2);
        AssertMoved(0, 0, "A finger that lies still.");
        pad.Slide(0, Step, 0, 20);
        AssertMoved(20 * StepPixels, 0);
        pad.Slide(0, 0, -Step, 20);
        AssertMoved(0, -20 * StepPixels);
    }

    [TestMethod]
    public void PadWithoutAResolution_HasTheSizeOfASmallOne()
    {
        // The pad is 100 x 60 mm, but nobody knows it.
        Pad pad = Open(FakeInputFile.Touchpad(hasResolution: false));
        pad.Touch(0, 30, 20);
        pad.Wait(200);
        pad.Slide(0, 0, 0, 1);
        pad.Slide(0, Step, 0, 20);
        AssertMoved(20 * StepPixels * Touchpad.AssumedWidth / 100, 0);
        pad.Slide(0, 0, Step, 20);
        AssertMoved(0, 20 * StepPixels * Touchpad.AssumedHeight / 60);
    }

    [TestMethod]
    [DataRow(0.0, 1.0 / 3)]
    [DataRow(3.5, 2.0 / 3)]
    [DataRow(7.0, 1.0)]
    [DataRow(130.0, 1.0)]
    [DataRow(260.0, 2.0)]
    [DataRow(520.0, 4.0)]
    [DataRow(5000.0, 4.0)]
    public void Acceleration_GrowsWithTheSpeed(double speed, double expected) => Assert.AreEqual(expected, Touchpad.GetAcceleration(speed), 1e-9);

    [TestMethod]
    public void FastFinger_MovesThePointerFarther_AndASlowOneLess()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 10, 10);
        pad.Wait(200);
        pad.Slide(0, 0, 0, 1);

        // 260 mm/s.
        pad.Slide(0, 2.6, 0, 10);
        AssertMoved(26 * Touchpad.PixelsPerMillimeter * 2, 0);

        // 2.5 mm/s. The speed falls with each packet.
        pad.Slide(0, 0, 0, 30);
        pad.Slide(0, 0.025, 0, 40);
        AssertMoved(Touchpad.PixelsPerMillimeter * Touchpad.GetAcceleration(2.5), 0, tolerance: 1);
    }

    [TestMethod]
    public void PacketsThatComeTogether_AreNoFastFinger()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 20);
        pad.Wait(200);
        pad.Slide(0, 0, 0, 1);

        // A busy bus gives them after 19 ms and 1 ms. By itself, the second one looks like 500 mm/s.
        for (int i = 0; i < 10; i++)
        {
            pad.Slide(0, Step, 0, 1, 19);
            pad.Slide(0, Step, 0, 1, 1);
        }

        AssertMoved(20 * StepPixels, 0);
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void FingerThatIsLiftedAndPutDownAgain_DoesNotMoveThePointer(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        for (int i = 0; i < 3; i++)
        {
            pad.Touch(0, 10, 10);
            pad.Slide(0, Step, Step, 2);
            Assert.IsEmpty(ReadAll(), "Until now it could be a click.");
            pad.Slide(0, Step, Step, 40);
            pad.Lift(0);
            AssertMoved(40 * StepPixels, 40 * StepPixels);

            // At the other end of the pad, at once and later.
            pad.Touch(0, 90, 50);
            pad.Wait(500);
            pad.Slide(0, 0, 0, 1);
            pad.Lift(0);
            pad.Wait(1000);
            Assert.IsEmpty(ReadAll());
        }
    }

    [TestMethod]
    public void AnotherFingerInTheSameSlot_DoesNotMoveThePointer()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 10, 10);
        pad.Slide(0, Step, 0, 10);
        ReadAll();

        // The kernel tells no end when it did not see one, but another number.
        pad.Touch(0, 25, 20);
        pad.Wait(200);
        pad.Slide(0, 0, 0, 1);
        Assert.IsEmpty(ReadAll());
        pad.Slide(0, Step, 0, 10);
        AssertMoved(10 * StepPixels, 0);
    }

    [TestMethod]
    public void PlaceThatIsTooFarAway_IsAFault()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 10, 10);
        pad.Wait(200);
        pad.Slide(0, Step, 0, 10);
        ReadAll();
        pad.Slide(0, 40, 0, 1);
        pad.Slide(0, -40, 0, 1);
        Assert.IsEmpty(ReadAll());
        pad.Slide(0, Step, 0, 10);
        AssertMoved(10 * StepPixels, 0);
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void TwoFingers_Scroll_AndTheContentFollowsThem(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        pad.Touch(0, 30, 30);
        pad.Touch(1, 50, 30);
        pad.Wait(200);
        pad.SlideAll(0, 0, 1);
        pad.SlideAll(0, -Step, 20);
        InputEvent[] events = ReadAll();
        Assert.IsTrue(events.All(static item => item.Scroll is not null));
        Assert.AreEqual(20 * Step / Touchpad.MillimetersPerStep, events.Sum(static item => item.Scroll!.Y), 1e-6, "Fingers that go up show what is below.");
        Assert.AreEqual(0, events.Sum(static item => item.Scroll!.X), 1e-6);
        pad.SlideAll(Step, 0, 20);
        Assert.AreEqual(-20 * Step / Touchpad.MillimetersPerStep, ReadAll().Sum(static item => item.Scroll!.X), 1e-6);
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void FingerThatComesOrGoes_MovesNothing(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        pad.Touch(0, 30, 30);
        pad.Slide(0, Step, 0, 20);
        ReadAll();

        // For a moment, nobody knows whether another finger follows. A pad without slots now gives the place of the new one.
        pad.Touch(1, 45, 40);
        pad.SlideAll(Step, 0, 9);
        Assert.IsEmpty(ReadAll());
        pad.SlideAll(0, Step, 20);
        Assert.IsTrue(ReadAll().All(static item => item.Scroll is not null));

        // The first finger goes, and the other one 50 ms later.
        pad.Lift(1);
        pad.Slide(0, 0, 1, 5);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        // When it stays, it moves the pointer.
        pad.Touch(0, 30, 30);
        pad.Touch(1, 45, 40);
        pad.SlideAll(0, Step, 30);
        ReadAll();
        pad.Lift(1);
        pad.Slide(0, 0, 0, 10);
        Assert.IsEmpty(ReadAll());
        pad.Slide(0, Step, 0, 20);
        AssertMoved(20 * StepPixels, 0);
    }

    [TestMethod]
    [DataRow(5, 3)]
    [DataRow(2, 3)]
    [DataRow(0, 3)]
    [DataRow(5, 4)]
    [DataRow(2, 4)]
    [DataRow(0, 4)]
    public void MoreFingers_DoNothing(int slots, int count)
    {
        // The device has no number for four fingers, and then tells none.
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        for (int i = 0; i < count; i++) pad.Touch(i, 20 + (15 * i), 30);
        pad.Wait(50);
        for (int i = count - 1; i >= 0; i--) pad.Lift(i);
        for (int i = 0; i < count; i++) pad.Touch(i, 20 + (15 * i), 30);
        pad.SlideAll(Step, Step, 30);
        for (int i = count - 1; i >= 0; i--) pad.Lift(i);
        Assert.IsEmpty(ReadAll());
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(2)]
    public void FingerThatOnlyHovers_IsNone(int slots)
    {
        // It has a slot, but the device tells one finger.
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        pad.Told = 1;
        pad.Touch(0, 30, 20);
        pad.Touch(1, 40, 20);
        pad.Wait(200);
        pad.SlideAll(0, 0, 1);
        pad.Slide(1, 0, 0.1, 1);
        pad.Slide(0, Step, 0, 20);
        pad.Slide(1, 0, Step, 20);
        AssertMoved(20 * StepPixels, 0);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void ShortTouch_IsAClick_WhereThePointerIs(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        for (int i = 0; i < 2; i++)
        {
            pad.Touch(0, 30, 20);
            pad.Slide(0, 0.1, 0.1, 5);
            Assert.IsEmpty(ReadAll());
            pad.Lift(0);
            CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp }, ReadButtons());
        }

        // The two fingers come and go one after the other.
        pad.Touch(0, 30, 20);
        pad.Wait(30);
        pad.Touch(1, 45, 20);
        pad.Wait(80);
        pad.SlideAll(0.1, 0, 3);
        pad.Lift(1);
        pad.Wait(20);
        pad.Lift(0);
        CollectionAssert.AreEqual(new[] { s_rightDown, s_rightUp }, ReadButtons());
    }

    [TestMethod]
    public void TouchThatIsLongOrMoves_IsNoClick()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 20);
        pad.Wait(181 - Interval);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        pad.Touch(0, 30, 20);
        pad.Wait(180 - Interval);
        pad.Lift(0);
        Assert.HasCount(2, ReadButtons());

        // There and back again: it has moved the pointer.
        pad.Touch(0, 30, 20);
        pad.Slide(0, Step, 0, 5);
        pad.Slide(0, -Step, 0, 5);
        pad.Lift(0);
        InputEvent[] events = ReadAll();
        Assert.IsNotEmpty(events);
        Assert.IsTrue(events.All(static item => item.Moved is not null));

        // Scrolling, whose fingers are soon lifted.
        pad.Touch(0, 30, 20);
        pad.Touch(1, 45, 20);
        pad.SlideAll(0, Step, 8);
        pad.Lift(1);
        pad.Lift(0);
        Assert.IsTrue(ReadAll().All(static item => item.Scroll is not null));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void PadThatIsPressed_IsTheLeftButton_AndTheRightOneWithTwoFingers(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        pad.Touch(0, 30, 30);
        pad.Press(Codes.ButtonLeft);
        pad.Release(Codes.ButtonLeft);
        pad.Lift(0);
        CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp }, ReadButtons());

        // Also when a finger is lifted before the button goes up.
        pad.Touch(0, 30, 30);
        pad.Touch(1, 50, 35);
        pad.Press(Codes.ButtonLeft);
        pad.Lift(1);
        pad.Release(Codes.ButtonLeft);
        pad.Lift(0);
        CollectionAssert.AreEqual(new[] { s_rightDown, s_rightUp }, ReadButtons());

        // And the next one is a new decision.
        pad.Touch(0, 30, 30);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());
    }

    [TestMethod]
    [DataRow(41, 0)]
    [DataRow(0, 31)]
    public void FingerThatOnlyLiesThere_MakesNoRightClick(int x, int y)
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 20);
        pad.Touch(1, 30 + x, 20 + y);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());
    }

    [TestMethod]
    public void PadWithButtons_UsesThem()
    {
        Pad pad = Open(FakeInputFile.Touchpad(hasRightButton: true));
        pad.Touch(0, 30, 30);
        pad.Touch(1, 45, 30);
        pad.Press(Codes.ButtonLeft);
        pad.Release(Codes.ButtonLeft);
        pad.Press(Codes.ButtonRight);
        pad.Release(Codes.ButtonRight);
        CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp, s_rightDown, s_rightUp }, ReadButtons());
        pad.Lift(1);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        // Somebody who holds the button moves something, and lifts the finger in between to come farther.
        pad.Press(Codes.ButtonLeft);
        pad.Touch(0, 30, 30);
        pad.Slide(0, Step, 0, 10);
        pad.Lift(0);
        InputEvent[] events = ReadAll();
        Assert.AreEqual(s_leftDown, events[0].Button);
        Assert.IsNotNull(events[^1].Moved);
        pad.Touch(0, 30, 30);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll(), "This would release the button.");
        pad.Release(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftUp }, ReadButtons());
    }

    [TestMethod]
    public void FingerThatPresses_HoldsThePointer_AndAnotherOneCanMoveIt()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 30);
        pad.Slide(0, Step, 0, 20);
        ReadAll();
        pad.Press(Codes.ButtonLeft);
        pad.Slide(0, 0.1, 0.1, 10);
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());

        // With the other hand, or with the finger beside it.
        pad.Touch(1, 45, 30);
        pad.Wait(100);
        pad.Slide(1, Step, 0, 20);
        AssertMoved(20 * StepPixels, 0);
        pad.Release(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftUp }, ReadButtons());

        // The finger that has pressed can also go on alone.
        pad.Lift(1);
        pad.Press(Codes.ButtonLeft);
        pad.Wait(100);
        ReadAll();
        pad.Slide(0, 0, Step, 24);
        AssertMoved(0, 20 * StepPixels);
    }

    [TestMethod]
    public void FingerThatPresses_AndIsLiftedInTheSamePacket_ClicksOnce()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 30);
        pad.Lift(0, (EvdevEventType.Key, Codes.ButtonLeft, 1));
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());
        pad.Release(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftUp }, ReadButtons());
    }

    [TestMethod]
    public void Palm_IsNoFinger_WhenTheDeviceSaysSo()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 90, 50, isPalm: true);
        pad.Slide(0, Step, 0, 20);
        Assert.IsEmpty(ReadAll());

        // A finger beside it moves the pointer and clicks.
        pad.Touch(1, 30, 20);
        pad.Lift(1);
        CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp }, ReadButtons());
        pad.Touch(1, 30, 20);
        pad.Wait(200);
        pad.Slide(1, 0, 0, 1);
        pad.SlideAll(Step, 0, 20);
        AssertMoved(20 * StepPixels, 0);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_leftDown }, ReadButtons());
        pad.Release(Codes.ButtonLeft);
        ReadAll();
        pad.Lift(1);
        pad.Lift(0);

        // The device sees only after a while that it is a palm.
        pad.Touch(0, 90, 50);
        pad.SetPalm(0);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        // The slot can be empty before the device says that nothing touches it.
        pad.Touch(0, 90, 50, isPalm: true);
        pad.Told = 1;
        pad.LiftFromSlot(0);
        pad.Told = null;
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        // The next finger in its slot is one again.
        pad.Touch(0, 30, 20);
        pad.Lift(0);
        CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp }, ReadButtons());
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void LostEvents_DoNotMoveThePointer(int slots)
    {
        Pad pad = Open(FakeInputFile.Touchpad(slots));
        pad.Touch(0, 30, 20);
        pad.Slide(0, Step, 0, 20);
        ReadAll();

        // The finger is somewhere else, and goes on.
        pad.IsLosing = true;
        pad.Slide(0, 3, 3, 5);
        pad.IsLosing = false;
        pad.Slide(0, Step, 0, 9);
        Assert.IsEmpty(ReadAll());
        pad.Slide(0, Step, 0, 20);
        AssertMoved(20 * StepPixels, 0);

        // It was lifted. The next touch is a click.
        pad.IsLosing = true;
        pad.Lift(0);
        pad.IsLosing = false;
        Assert.IsEmpty(ReadAll());
        pad.Touch(0, 80, 50);
        Assert.IsEmpty(ReadAll());
        pad.Lift(0);
        CollectionAssert.AreEqual(new[] { s_leftDown, s_leftUp }, ReadButtons());

        // It came. Nobody knows for how long it is there.
        pad.IsLosing = true;
        pad.Touch(0, 30, 20);
        pad.IsLosing = false;
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());
    }

    [TestMethod]
    public void LostEvents_KeepTheButtonOfThePad()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 20);
        pad.Touch(1, 45, 20);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_rightDown }, ReadButtons());
        pad.IsLosing = true;
        pad.Lift(1);
        Assert.IsEmpty(ReadAll(), "It is still down.");
        pad.Release(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_rightUp }, ReadButtons());
        pad.Touch(1, 45, 20);
        pad.Press(Codes.ButtonLeft);
        CollectionAssert.AreEqual(new[] { s_rightDown }, ReadButtons());
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public void EventsThatComeWhileTheStateIsRead_BelongToTheirFinger(bool isStart, bool isOnePacket)
    {
        FakeInputFile file = FakeInputFile.Touchpad();
        Pad pad = Open(file);
        pad.Touch(0, 30, 20);
        pad.Touch(1, 45, 40);
        pad.Slide(0, 1, 0, 1);

        // Both fingers move. The kernel does not name the slot of the first one, because it is the same as before. The state that is read then has the slot of the second one already.
        (EvdevEventType, int, int)[] first = [(EvdevEventType.Abs, Codes.Slot, 0), (EvdevEventType.Abs, Codes.SlotX, 1000 + (32 * 40))], second = [(EvdevEventType.Abs, Codes.Slot, 1), (EvdevEventType.Abs, Codes.SlotY, 1000 + (41 * 40))];
        file.OnKeysRead = () =>
        {
            if (isOnePacket)
            {
                file.SendLater([.. first, .. second]);
                return;
            }

            file.Send(first);
            file.Send(second);
        };
        if (isStart) pad = Open(file, pad);
        else pad.Lose();
        pad.SlideAll(0, 0, 15);
        Assert.IsEmpty(ReadAll());
        pad.SlideAll(Step, 0, 10);
        Assert.AreEqual(-10 * Step / Touchpad.MillimetersPerStep, ReadAll().Sum(static item => item.Scroll!.X), 1e-6);
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(0)]
    public void FingerThatWasThereBefore_MovesThePointer_ButDoesNotClick(int slots)
    {
        FakeInputFile file = FakeInputFile.Touchpad(slots);
        Pad before = Open(file);
        before.Touch(0, 70, 40);
        Pad pad = Open(file, before);
        pad.Lift(0);
        Assert.IsEmpty(ReadAll());

        before.Touch(0, 70, 40);
        ReadAll();
        pad = Open(file, before);
        pad.Slide(0, 0, 0, 11);
        Assert.IsEmpty(ReadAll());
        pad.Slide(0, -Step, 0, 20);
        AssertMoved(-20 * StepPixels, 0);
    }

    [TestMethod]
    public void PadThatIsGone_ReleasesTheButtonThatItHasPressed()
    {
        Pad pad = Open(FakeInputFile.Touchpad());
        pad.Touch(0, 30, 20);
        pad.Touch(1, 45, 20);
        pad.Press(Codes.ButtonLeft);
        ReadAll();
        pad.Decoder.ReleaseAll();
        CollectionAssert.AreEqual(new[] { s_rightUp }, ReadButtons());
    }

    [TestMethod]
    public void Description_SaysWhatTheDeviceTells()
    {
        Assert.AreEqual("100 x 60 mm, 5 slots, the pad is the button", Open(FakeInputFile.Touchpad()).Decoder.Description);
        Assert.AreEqual("69 x 50 mm assumed, no slots, with buttons", Open(FakeInputFile.Touchpad(slots: 0, hasResolution: false, hasRightButton: true)).Decoder.Description);
    }

    private Pad Open(FakeInputFile file, Pad? before = null) => new(file, new DeviceDecoder(1, file, new Keyboard(_events) { OnLocksChanged = static () => { }, OnPowerButton = static () => { }, OnRestartKeys = static () => { } }, _events), before);

    private void AssertMoved(double x, double y, string? message = null, double tolerance = 1e-6)
    {
        InputEvent[] events = ReadAll();
        Assert.IsTrue(events.All(static item => item.Moved is not null), string.Join(", ", events.Select(static item => item.ToString())));
        Assert.AreEqual(x, events.Sum(static item => item.Moved!.X), tolerance, message);
        Assert.AreEqual(y, events.Sum(static item => item.Moved!.Y), tolerance, message);
    }

    private ButtonEvent[] ReadButtons()
    {
        InputEvent[] events = ReadAll();
        Assert.IsTrue(events.All(static item => item.Button is not null), string.Join(", ", events.Select(static item => item.ToString())));
        return [.. events.Select(static item => item.Button!)];
    }

    private InputEvent[] ReadAll()
    {
        var events = new List<InputEvent>();
        while (_reader.TryTake(out InputEvent? value)) events.Add(value);
        return [.. events];
    }

    /// <summary>The fingers of a person. Each call is one packet, 10 ms after the one before, or as many as it says.</summary>
    private sealed class Pad
    {
        private readonly FakeInputFile _file;
        private readonly bool _hasSlots;
        private readonly SortedDictionary<int, (double X, double Y)> _fingers;
        private int _lastNumber;

        internal Pad(FakeInputFile file, DeviceDecoder decoder, Pad? before)
        {
            _file = file;
            _hasSlots = file.Abilities.HasSlots;
            Decoder = decoder;
            _fingers = before?._fingers ?? [];
            _lastNumber = before?._lastNumber ?? 0;
        }

        internal DeviceDecoder Decoder { get; }

        /// <summary>Gets or sets how many fingers the device tells, when it is not the number of them.</summary>
        internal int? Told { get; set; }

        /// <summary>Gets or sets whether the kernel drops each packet.</summary>
        internal bool IsLosing { get; set; }

        internal void Wait(double milliseconds) => _file.Time += milliseconds;

        internal void Touch(int finger, double x, double y, bool isPalm = false)
        {
            _fingers[finger] = (x, y);
            Send(finger, [(Codes.SlotTouch, ++_lastNumber), (Codes.SlotTool, isPalm ? Codes.Palm : 0)]);
        }

        internal void SetPalm(int finger) => Send(finger, [(Codes.SlotTool, Codes.Palm)]);

        internal void Lift(int finger, params (EvdevEventType, int, int)[] more)
        {
            _fingers.Remove(finger);
            Send(finger, [(Codes.SlotTouch, -1)], more: more);
        }

        /// <summary>Empties the slot of a finger, which still touches the device.</summary>
        internal void LiftFromSlot(int finger) => Send(finger, [(Codes.SlotTouch, -1)]);

        internal void Press(int button) => Send((EvdevEventType.Key, button, 1));

        internal void Release(int button) => Send((EvdevEventType.Key, button, 0));

        internal void Slide(int finger, double x, double y, int count, double interval = Interval)
        {
            for (int i = 0; i < count; i++)
            {
                _fingers[finger] = (_fingers[finger].X + x, _fingers[finger].Y + y);
                Send(finger, [], interval);
            }
        }

        internal void SlideAll(double x, double y, int count)
        {
            for (int i = 0; i < count; i++)
            {
                foreach (int finger in _fingers.Keys.ToArray()) _fingers[finger] = (_fingers[finger].X + x, _fingers[finger].Y + y);
                Send();
            }
        }

        /// <summary>Loses events that nobody knows.</summary>
        internal void Lose()
        {
            _file.Lose();
            ReadEvents();
        }

        /// <summary>Sends what a slot has besides its place, and where all fingers are.</summary>
        private void Send(int finger, (int Code, int Value)[] values, double interval = Interval, (EvdevEventType, int, int)[]? more = null)
        {
            List<(EvdevEventType, int, int)> packet = [];
            if (_hasSlots && finger < SlotCount && values.Length > 0)
            {
                packet.Add((EvdevEventType.Abs, Codes.Slot, finger));
                packet.AddRange(values.Select(static item => (EvdevEventType.Abs, item.Code, item.Value)));
            }

            packet.AddRange(more ?? []);
            Send(packet, interval);
        }

        private void Send(params (EvdevEventType, int, int)[] first) => Send([.. first], Interval);

        private int SlotCount => _file.ReadAxis(Codes.Slot).Value.Maximum + 1;

        private void Send(List<(EvdevEventType, int, int)> packet, double interval)
        {
            foreach ((int finger, (double x, double y)) in _fingers)
            {
                if (!_hasSlots || finger >= SlotCount) continue;
                packet.Add((EvdevEventType.Abs, Codes.Slot, finger));
                AddPlace(Codes.SlotX, Codes.SlotY, x, y);
            }

            // The place for programs that know no slots is the one of a single finger. Without slots it changes with their number.
            if (_fingers.Count > 0) AddPlace(Codes.AbsX, Codes.AbsY, _fingers.Values.Last().X, _fingers.Values.Last().Y);
            packet.Add((EvdevEventType.Key, Codes.Touch, _fingers.Count > 0 ? 1 : 0));
            foreach ((int code, int count) in new[] { (Codes.ToolFinger, 1), (Codes.ToolDoubleTap, 2), (Codes.ToolTripleTap, 3) }) packet.Add((EvdevEventType.Key, code, (Told ?? _fingers.Count) == count ? 1 : 0));

            _file.Time += interval;
            if (IsLosing) _file.Lose([.. packet]);
            else _file.Send([.. packet]);
            ReadEvents();

            void AddPlace(int xAxis, int yAxis, double x, double y)
            {
                foreach ((int axis, double place) in new[] { (xAxis, x), (yAxis, y) })
                {
                    EvdevAbsInfo info = _file.ReadAxis(axis).Value;
                    int size = axis is Codes.AbsX or Codes.SlotX ? 100 : 60;
                    packet.Add((EvdevEventType.Abs, axis, (int)Math.Round(info.Minimum + (place * (info.Maximum - info.Minimum) / size))));
                }
            }
        }

        private void ReadEvents()
        {
            byte[] buffer = new byte[DeviceDecoder.BufferSize];
            while (_file.Read(buffer) is { IsSuccess: true } read) Decoder.Decode(buffer.AsSpan(0, read.Value));
        }
    }
}
