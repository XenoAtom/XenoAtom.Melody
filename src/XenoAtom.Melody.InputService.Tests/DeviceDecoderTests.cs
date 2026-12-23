// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.Devices;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;
using KernelEvent = XenoAtom.Melody.Linux.Devices.InputEvent;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>What becomes of the bytes of a device, without the service.</summary>
[TestClass]
public sealed class DeviceDecoderTests
{
    private const EvdevEventType Key = EvdevEventType.Key, Rel = EvdevEventType.Rel, Abs = EvdevEventType.Abs, Syn = EvdevEventType.Syn;
    private const int Q = 16;

    private readonly EventStream _events = new();
    private readonly EventQueue _reader;
    private readonly Keyboard _keyboard;
    private int _powerPresses;
    private int _restartPresses;
    private int _lockChanges;
    private int _lastDevice;

    public DeviceDecoderTests()
    {
        _keyboard = new Keyboard(_events) { OnLocksChanged = () => _lockChanges++, OnPowerButton = () => _powerPresses++, OnRestartKeys = () => _restartPresses++ };
        _reader = _events.AddReader();
    }

    [TestMethod]
    public void Bytes_AreEventsOfTheKernel()
    {
        // struct input_event: two numbers of 8 bytes for the time, the type, the code and the value.
        FakeInputFile file = FakeInputFile.Keyboard();
        DeviceDecoder decoder = Open(file);
        decoder.Decode(Convert.FromHexString("0102030405060708" + "0102030405060708" + "0100" + "1E00" + "01000000"));
        Assert.IsEmpty(ReadAll(), "The packet is not complete.");
        decoder.Decode(Convert.FromHexString("0102030405060708" + "0102030405060708" + "0000" + "0000" + "00000000"));
        Assert.AreEqual(new InputEvent(1, Key: new KeyEvent("A", 30, IsDown: true, IsRepeat: false, KeyModifiers.None, "a")), ReadAll().Single());
    }

    [TestMethod]
    public void Key_HasItsTextAndTheOtherKeys()
    {
        FakeInputFile file = FakeInputFile.Keyboard();
        DeviceDecoder decoder = Open(file);
        Send(decoder, (Key, Codes.KeyRightShift, 1));
        Send(decoder, (Key, Codes.KeyA, 1));
        Send(decoder, (Key, Codes.KeyA, 2));
        Send(decoder, (Key, Codes.KeyA, 0));
        Send(decoder, (Key, Codes.KeyLeftShift, 1));
        Send(decoder, (Key, Codes.KeyRightShift, 0));
        Send(decoder, (Key, Codes.KeyLeftShift, 0));
        CollectionAssert.AreEqual(new KeyEvent[]
        {
            new("RightShift", 54, true, false, KeyModifiers.None, null),
            new("A", 30, true, false, KeyModifiers.Shift, "A"),
            new("A", 30, true, true, KeyModifiers.Shift, "A"),
            new("A", 30, false, false, KeyModifiers.Shift, null),
            new("LeftShift", 42, true, false, KeyModifiers.Shift, null),
            new("RightShift", 54, false, false, KeyModifiers.Shift, null),
            new("LeftShift", 42, false, false, KeyModifiers.None, null),
        }, ReadKeys());

        foreach ((int code, KeyModifiers modifier) in new[] { (29, KeyModifiers.Ctrl), (97, KeyModifiers.Ctrl), (56, KeyModifiers.Alt), (100, KeyModifiers.Alt), (125, KeyModifiers.Meta), (126, KeyModifiers.Meta) })
        {
            Send(decoder, (Key, code, 1), (Key, Q, 1), (Key, Q, 0), (Key, code, 0));
            Assert.AreEqual(new KeyEvent("Q", Q, true, false, modifier, null), ReadKeys()[1]);
        }
    }

    [TestMethod]
    public void Key_WithoutAName_IsToldWithItsNumber()
    {
        Send(Open(FakeInputFile.Keyboard()), (Key, 113, 1)); // KEY_MUTE
        Assert.AreEqual(new KeyEvent("", 113, true, false, KeyModifiers.None, null), ReadKeys().Single());
    }

    [TestMethod]
    public void Values_WithoutAMeaning_ChangeNothing()
    {
        DeviceDecoder decoder = Open(FakeInputFile.Keyboard());
        Send(decoder, (Key, Codes.KeyA, 0), (Key, Codes.KeyA, 2), (Key, Codes.KeyA, 3), (Key, Codes.KeyA, -1), (Key, 0x130, 1), (EvdevEventType.Msc, 4, 30), (EvdevEventType.Led, 1, 1), (Abs, 0, 5), (Rel, 9, 1));
        Assert.IsEmpty(ReadAll());
        Send(decoder, (Key, Codes.KeyA, 1), (Key, Codes.KeyA, 1));
        Assert.HasCount(1, ReadAll());
    }

    [TestMethod]
    public void Locks_ChangeWithEachPress_ForAllKeyboards()
    {
        DeviceDecoder one = Open(FakeInputFile.Keyboard()), two = Open(FakeInputFile.Keyboard());
        Send(one, (Key, Codes.KeyCapsLock, 1), (Key, Codes.KeyCapsLock, 2), (Key, Codes.KeyCapsLock, 0));
        Assert.AreEqual(1, _lockChanges);
        KeyEvent[] caps = ReadKeys();
        Assert.IsTrue(caps.All(static key => key.Modifiers == KeyModifiers.CapsLock));

        Send(two, (Key, Codes.KeyA, 1), (Key, 2, 1), (Key, Codes.KeyLeftShift, 1), (Key, Q, 1), (Key, Codes.KeyLeftShift, 0));
        KeyEvent[] keys = ReadKeys();
        Assert.AreEqual(("A", "1", "q"), (keys[0].Text, keys[1].Text, keys[3].Text));

        Send(two, (Key, Codes.KeyCapsLock, 1), (Key, Codes.KeyNumLock, 1), (Key, 71, 1));
        Assert.AreEqual(3, _lockChanges);
        Assert.AreEqual(new KeyEvent("Keypad7", 71, true, false, KeyModifiers.NumLock, "7"), ReadKeys()[^1]);
    }

    [TestMethod]
    public void Shift_OfOneKeyboard_IsForAll_ButNotForTheCallsOfThePC()
    {
        DeviceDecoder one = Open(FakeInputFile.Keyboard()), two = Open(FakeInputFile.Keyboard());
        Send(one, (Key, Codes.KeyLeftShift, 1));
        Send(two, (Key, Codes.KeyA, 1));
        _keyboard.Change(Keyboard.CallsDevice, Codes.KeyA, 1);
        KeyEvent[] keys = ReadKeys();
        Assert.AreEqual(("A", "a"), (keys[1].Text, keys[2].Text));

        // The same key of two keyboards stays down until both let it go.
        Send(two, (Key, Codes.KeyLeftShift, 1));
        Send(one, (Key, Codes.KeyLeftShift, 0));
        Send(one, (Key, Q, 1));
        Assert.AreEqual("Q", ReadKeys()[^1].Text);
    }

    [TestMethod]
    public void LostEvents_ReleaseWhatIsUp_AndPressWhatIsDown()
    {
        FakeInputFile file = FakeInputFile.Keyboard();
        DeviceDecoder decoder = Open(file);
        Run(file, decoder, static file => file.Send((Key, Codes.KeyLeftShift, 1), (Key, Codes.KeyA, 1), (Key, 31, 1)));
        ReadAll();

        // Of the events before the loss, nothing is used. S stays down, so there is no event for it.
        file.Lose((Key, Codes.KeyLeftShift, 0), (Key, Codes.KeyA, 0), (Key, Q, 1));
        Run(file, decoder, static file => file.Send((Rel, 0, 5)));
        CollectionAssert.AreEqual(new KeyEvent[]
        {
            new("A", 30, false, false, KeyModifiers.Shift, null),
            new("LeftShift", 42, false, false, KeyModifiers.None, null),
            new("Q", Q, true, false, KeyModifiers.None, "q"),
        }, ReadKeys());

        Run(file, decoder, static file => file.Send((Key, Q, 0), (Key, 31, 0)));
        Assert.HasCount(2, ReadKeys());
    }

    [TestMethod]
    public void LostEvents_WithOldOnesBehindThem_LeaveNoKeyDown()
    {
        FakeInputFile file = FakeInputFile.Keyboard();
        DeviceDecoder decoder = Open(file);
        file.Lose();

        // More than one read: the press is in the first one, and its release is still in the kernel, which drops it with the state.
        for (int i = 0; i < 100; i++) file.Send((Key, Codes.KeyA, 1), (Key, Codes.KeyA, 0));
        file.Send((Key, Q, 1));
        ReadOnce(file, decoder);
        Assert.IsTrue(file.IsRead);
        Assert.AreEqual("Q", ReadKeys().Single().Key);
    }

    [TestMethod]
    public void LostEvents_WithoutAState_ReleaseEverything()
    {
        FakeInputFile file = FakeInputFile.Tablet();
        DeviceDecoder decoder = Open(file);
        Run(file, decoder, static file => file.Send((Key, Codes.ButtonLeft, 1)));
        ReadAll();
        file.KnowsKeys = false;
        file.Lose();
        ReadOnce(file, decoder);
        Assert.AreEqual(new ButtonEvent(PointerButton.Left, false), ReadAll().Single().Button);
    }

    [TestMethod]
    public void LostEvents_TellTheNewPosition()
    {
        FakeInputFile file = FakeInputFile.Tablet();
        DeviceDecoder decoder = Open(file);
        file.Lose((Abs, Codes.AbsX, 32767), (Key, Codes.ButtonLeft, 1));
        ReadOnce(file, decoder);
        CollectionAssert.AreEqual(new InputEvent[] { new(1, Pointer: new PointerEvent(1, 0)), new(1, Button: new ButtonEvent(PointerButton.Left, true)) }, ReadAll());
    }

    [TestMethod]
    public void Device_ThatIsGone_ReleasesItsKeysAndButtons()
    {
        DeviceDecoder one = Open(new FakeInputFile(keys: [30, 42, 0x110, 0x111, 0x130], movements: [0, 1])), other = Open(FakeInputFile.Keyboard());
        Send(one, (Key, Codes.KeyLeftShift, 1), (Key, Codes.KeyA, 1), (Key, 0x110, 1), (Key, 0x111, 1), (Key, 0x130, 1));
        Send(other, (Key, Q, 1));
        ReadAll();
        one.ReleaseAll();
        InputEvent[] events = ReadAll();
        Assert.IsTrue(events.All(static e => e.Device == 1));
        CollectionAssert.AreEqual(new[] { "A", "LeftShift" }, events.Where(static e => e.Key is not null).Select(static e => e.Key!.Key).ToArray());
        CollectionAssert.AreEquivalent(new ButtonEvent[] { new(PointerButton.Left, false), new(PointerButton.Right, false) }, events.Where(static e => e.Button is not null).Select(static e => e.Button).ToArray());
        one.ReleaseAll();
        Assert.IsEmpty(ReadAll());
    }

    [TestMethod]
    public void Key_ThatWasDownBefore_IsNotTold_ButChangesOthersAndGoesUp()
    {
        FakeInputFile file = FakeInputFile.Keyboard();
        file.Key(Codes.KeyLeftShift, 1);
        file.Key(Codes.KeyPower, 1);
        DeviceDecoder decoder = Open(file);
        Assert.IsEmpty(ReadAll());
        Assert.AreEqual(0, _powerPresses);
        Send(decoder, (Key, Codes.KeyA, 1), (Key, Codes.KeyLeftShift, 0));
        KeyEvent[] keys = ReadKeys();
        Assert.AreEqual("A", keys[0].Text);
        Assert.IsFalse(keys[1].IsDown);
    }

    [TestMethod]
    public void PowerButton_CountsWhenItGoesDown()
    {
        DeviceDecoder decoder = Open(FakeInputFile.Keyboard());
        Send(decoder, (Key, Codes.KeyPower, 1));
        Assert.AreEqual(1, _powerPresses);
        Send(decoder, (Key, Codes.KeyPower, 2), (Key, Codes.KeyPower, 0));
        Assert.AreEqual(1, _powerPresses);
        Send(decoder, (Key, Codes.KeyPower, 1));
        Assert.AreEqual(2, _powerPresses);
    }

    [TestMethod]
    [DataRow(Codes.KeyLeftCtrl, Codes.KeyLeftAlt, Codes.KeyDelete, 1)]
    [DataRow(Codes.KeyRightAlt, Codes.KeyRightCtrl, Codes.KeyKeypadDecimal, 1)]
    [DataRow(Codes.KeyLeftCtrl, Codes.KeyRightCtrl, Codes.KeyDelete, 0)]
    [DataRow(Codes.KeyLeftAlt, Codes.KeyDelete, Codes.KeyLeftCtrl, 0)]
    public void CtrlAltDel_RestartsWhenDelGoesDownLast(int first, int second, int last, int expected)
    {
        DeviceDecoder decoder = Open(FakeInputFile.Keyboard());
        Send(decoder, (Key, first, 1), (Key, second, 1));
        Assert.AreEqual(0, _restartPresses);
        Send(decoder, (Key, last, 1), (Key, last, 2), (Key, last, 0));
        Assert.AreEqual(expected, _restartPresses);
        Assert.AreEqual(0, _powerPresses);
    }

    [TestMethod]
    public void Mouse_MovesInItsSteps_AndMovementsThatWaitAreOne()
    {
        DeviceDecoder mouse = Open(FakeInputFile.Mouse()), other = Open(FakeInputFile.Mouse());
        Send(mouse, (Rel, Codes.RelX, 3), (Rel, Codes.RelY, -2));
        Send(mouse, (Rel, Codes.RelX, int.MaxValue), (Rel, Codes.RelX, int.MaxValue));
        Send(mouse, (Rel, Codes.RelY, 1), (Key, Codes.ButtonLeft, 1));
        Send(mouse, (Rel, Codes.RelX, 1));
        Send(other, (Rel, Codes.RelX, 1));
        CollectionAssert.AreEqual(new InputEvent[]
        {
            new(1, Moved: new PointerMovement(3 + (2.0 * int.MaxValue), -1)),
            new(1, Button: new ButtonEvent(PointerButton.Left, true)),
            new(1, Moved: new PointerMovement(1, 0)),
            new(2, Moved: new PointerMovement(1, 0)),
        }, ReadAll());
    }

    [TestMethod]
    public void Buttons_HaveTheirNames()
    {
        DeviceDecoder mouse = Open(FakeInputFile.Mouse());
        foreach ((int code, PointerButton button) in new[] { (0x110, PointerButton.Left), (0x111, PointerButton.Right), (0x112, PointerButton.Middle), (0x113, PointerButton.Back), (0x114, PointerButton.Forward), (0x115, PointerButton.Forward), (0x116, PointerButton.Back) })
        {
            Send(mouse, (Key, code, 1));
            Send(mouse, (Key, code, 0));
            CollectionAssert.AreEqual(new ButtonEvent[] { new(button, true), new(button, false) }, ReadAll().Select(static e => e.Button).ToArray());
        }

        // Two for one: only the first press and the last release count.
        Send(mouse, (Key, 0x113, 1), (Key, 0x116, 1), (Key, 0x113, 0));
        Assert.HasCount(1, ReadAll());
        Send(mouse, (Key, 0x116, 0));
        Assert.HasCount(1, ReadAll());
    }

    [TestMethod]
    public void Tablet_GivesPositionsFrom0To1()
    {
        FakeInputFile file = FakeInputFile.Tablet();
        file.SetAxis(Codes.AbsY, -100, 100);
        DeviceDecoder tablet = Open(file);
        foreach ((int x, int y, PointerEvent expected) in new[] { (0, -100, new PointerEvent(0, 0)), (32767, 100, new(1, 1)), (40000, -5000, new(1, 0)), (32767, 0, new(1, 0.5)) })
        {
            Send(tablet, (Abs, Codes.AbsX, x), (Abs, Codes.AbsY, y));
            Assert.AreEqual(expected, ReadAll().Single().Pointer);
        }

        Send(tablet, (Abs, Codes.AbsX, 0));
        Send(tablet, (Abs, Codes.AbsX, 32767));
        Assert.AreEqual(new PointerEvent(1, 0.5), ReadAll().Single().Pointer, "Only the last position that waits counts.");
    }

    [TestMethod]
    public void Axis_WithoutAWidth_IsNoNumberThatNobodyKnows()
    {
        FakeInputFile file = FakeInputFile.Tablet();
        file.SetAxis(Codes.AbsX, 5, 5);
        file.SetAxis(Codes.AbsY, int.MinValue, int.MaxValue);
        DeviceDecoder tablet = Open(file);
        Send(tablet, (Abs, Codes.AbsX, 5), (Abs, Codes.AbsY, int.MaxValue));
        Assert.AreEqual(new PointerEvent(0, 1), ReadAll().Single().Pointer);
    }

    [TestMethod]
    public void Touch_IsTheLeftButton_AtItsPlace()
    {
        DeviceDecoder screen = Open(FakeInputFile.Tablet());
        Send(screen, (Key, Codes.Touch, 1), (Abs, Codes.AbsX, 32767), (Abs, Codes.AbsY, 0));
        Send(screen, (Key, Codes.Touch, 0));

        // The kernel does not repeat the same place, but another device can have moved the pointer.
        Send(screen, (Key, Codes.Touch, 1));
        CollectionAssert.AreEqual(new InputEvent[]
        {
            new(1, Pointer: new PointerEvent(1, 0)),
            new(1, Button: new ButtonEvent(PointerButton.Left, true)),
            new(1, Button: new ButtonEvent(PointerButton.Left, false)),
            new(1, Pointer: new PointerEvent(1, 0)),
            new(1, Button: new ButtonEvent(PointerButton.Left, true)),
        }, ReadAll());
    }

    [TestMethod]
    public void Wheel_CountsATurnOnce()
    {
        DeviceDecoder old = Open(FakeInputFile.Mouse(Codes.RelWheel, Codes.RelHWheel));
        Send(old, (Rel, Codes.RelWheel, 1), (Rel, Codes.RelHWheel, 2));
        Assert.AreEqual(new ScrollEvent(2, -1), ReadAll().Single().Scroll);

        DeviceDecoder fine = Open(FakeInputFile.Mouse(Codes.RelWheel, Codes.RelHWheel, Codes.RelWheelHighResolution, Codes.RelHWheelHighResolution));
        Send(fine, (Rel, Codes.RelWheelHighResolution, -30));
        Send(fine, (Rel, Codes.RelWheelHighResolution, -90), (Rel, Codes.RelWheel, -1));
        Send(fine, (Rel, Codes.RelHWheelHighResolution, 120), (Rel, Codes.RelHWheel, 1));
        CollectionAssert.AreEqual(new ScrollEvent[] { new(0, 0.25), new(0, 0.75), new(1, 0) }, ReadAll().Select(static e => e.Scroll).ToArray());

        // Only one of the two wheels is a fine one.
        DeviceDecoder mixed = Open(FakeInputFile.Mouse(Codes.RelWheel, Codes.RelHWheel, Codes.RelWheelHighResolution));
        Send(mixed, (Rel, Codes.RelWheelHighResolution, 120), (Rel, Codes.RelWheel, 1), (Rel, Codes.RelHWheel, 1));
        Assert.AreEqual(new ScrollEvent(1, -1), ReadAll().Single().Scroll);
    }

    [TestMethod]
    public void Kind_IsWhatADeviceIsFor()
    {
        Assert.AreEqual("keyboard", FakeInputFile.Keyboard().Abilities.Kind);
        Assert.AreEqual("mouse", FakeInputFile.Mouse().Abilities.Kind);
        Assert.AreEqual("tablet", FakeInputFile.Tablet().Abilities.Kind);
        Assert.AreEqual("buttons", new FakeInputFile(keys: [Codes.KeyPower]).Abilities.Kind);
        Assert.AreEqual("tablet", new FakeInputFile(keys: [Codes.Touch], axes: [0, 1], properties: [Codes.PropertyDirect]).Abilities.Kind);
        Assert.AreEqual("tablet", new FakeInputFile(keys: [Codes.ToolPen, Codes.ToolFinger, Codes.Touch], axes: [0, 1]).Abilities.Kind);
        Assert.AreEqual("mouse", new FakeInputFile(movements: [Codes.RelWheel]).Abilities.Kind);

        var touchpad = new FakeInputFile(keys: [Codes.ButtonLeft, Codes.Touch, Codes.ToolFinger], axes: [0, 1]).Abilities;
        Assert.IsTrue(touchpad.IsTouchpad);
        Assert.IsNull(touchpad.Kind);
        Assert.IsNull(new FakeInputFile(keys: [0x130, 0x131, 0x220, 0x2c0], axes: [0, 1]).Abilities.Kind, "A game controller.");
        Assert.IsNull(new FakeInputFile(axes: [0, 1], properties: [Codes.PropertyAccelerometer]).Abilities.Kind);
        Assert.IsNull(new FakeInputFile().Abilities.Kind, "A switch, such as the one of a lid.");
    }

    private DeviceDecoder Open(FakeInputFile file) => new(++_lastDevice, file, _keyboard, _events);

    /// <summary>Gives a packet to the decoder.</summary>
    private static void Send(DeviceDecoder decoder, params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> packet)
    {
        var events = new List<KernelEvent>();
        foreach ((EvdevEventType type, int code, int value) in packet) events.Add(new KernelEvent { Type = type, Code = (ushort)code, Value = value });
        events.Add(new KernelEvent { Type = Syn });
        decoder.Decode(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(events)));
    }

    private static void Run(FakeInputFile file, DeviceDecoder decoder, Action<FakeInputFile> send)
    {
        send(file);
        while (!file.IsRead) ReadOnce(file, decoder);
    }

    private static void ReadOnce(FakeInputFile file, DeviceDecoder decoder)
    {
        byte[] buffer = new byte[DeviceDecoder.BufferSize];
        decoder.Decode(buffer.AsSpan(0, file.Read(buffer).Value));
    }

    private KeyEvent[] ReadKeys() => [.. ReadAll().Select(static e => e.Key!)];

    private InputEvent[] ReadAll()
    {
        var events = new List<InputEvent>();
        while (_reader.TryTake(out InputEvent? value)) events.Add(value);
        return [.. events];
    }
}
