// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Numerics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux.Devices;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;

namespace XenoAtom.Melody.InputService;

/// <summary>
/// Makes a pointer of the fingers on a touchpad: one finger moves it, two fingers scroll, and a short touch is a click. <see cref="DeviceDecoder"/> gives it the events of the device, and asks it
/// which button a press of the pad is.
/// </summary>
/// <remarks>
/// <para><b>Only the way of a finger counts, never its place.</b> When a finger comes or goes, each way begins again where the fingers are then. So the pointer cannot jump.</para>
/// <para><b>There is no timer.</b> The kernel gives a time to each packet, and what a touch means is decided when the next packet comes. An idle touchpad needs nothing.</para>
/// <para>The distances and times are those of libinput 1.28 (<c>evdev-mt-touchpad*.c</c>), and so is the speed of the pointer (<c>filter-touchpad.c</c>), whose curve is a simpler one here.</para>
/// </remarks>
internal sealed class Touchpad
{
    /// <summary>How far the pointer goes for each mm of a finger, at a normal speed. In libinput, these are 1000 dpi * 0.2968 * 0.9.</summary>
    internal const double PixelsPerMillimeter = 10.5;

    /// <summary>How far two fingers go for one step of a wheel, which most apps make three lines of text. So the text is about as fast as the pointer.</summary>
    internal const double MillimetersPerStep = 5;

    /// <summary>A touch is a click when no finger goes farther and all are lifted again so soon after the last one came. Until then nothing moves, so the click is where the pointer was.</summary>
    internal const double TapMillimeters = 1.3;

    /// <inheritdoc cref="TapMillimeters"/>
    internal const long TapMicroseconds = 180_000;

    /// <summary>A finger that presses the pad also moves on it. It has to go farther than this before it moves something again.</summary>
    internal const double PressMillimeters = 1.5;

    /// <summary>Two fingers are never lifted at the same moment. For so long after one has come or gone, the others move nothing.</summary>
    internal const long ChangeMicroseconds = 100_000;

    /// <summary>No finger goes so far from one packet to the next: it is another finger, or a fault of the device.</summary>
    internal const double JumpMillimeters = 20;

    /// <summary>Two fingers that are farther apart do not press together: one of them only lies there.</summary>
    internal const double TogetherWidth = 40, TogetherHeight = 30;

    /// <summary>The size of a touchpad in mm that does not say how large it is.</summary>
    internal const double AssumedWidth = 69, AssumedHeight = 50;

    /// <summary>The shortest and the longest time between two packets for the speed. A finger that lay still can send nothing for long, and a busy bus gives two packets at once.</summary>
    private const long MinMicroseconds = 1_000, MaxMicroseconds = 30_000;

    /// <summary>The kernel has no device with more.</summary>
    private const int MaxSlots = 1024;

    private static readonly int[] s_tools = [Codes.ToolFinger, Codes.ToolDoubleTap, Codes.ToolTripleTap, Codes.ToolQuadTap, Codes.ToolQuintTap];

    private readonly int _device;
    private readonly IInputFile _file;
    private readonly EventStream _events;
    private readonly bool _hasSlots, _isButtonPad;
    private readonly double _unitsX, _unitsY;

    /// <summary>What is in each slot. A device without slots has one place for all fingers together.</summary>
    private readonly Touch[] _touches;

    private int _slot;

    // The first packet after the state was read: whether it has named no slot yet, and which slot had a value before the first name.
    private bool _isStateNew;
    private int _unnamedSlot = -1;
    private bool _isStateWrong;

    private bool _isTouched;

    /// <summary>One bit for each number of fingers that the device tells.</summary>
    private int _tools;

    /// <summary>Whether a finger came or went in this packet.</summary>
    private bool _hasChanged;

    private int _count;

    // From the first finger that comes to the last one that goes.
    private bool _canBeTap, _hasMoved, _isSettling;
    private int _mostFingers;
    private long _lastCame, _lastChange;

    private long _lastPacket;

    /// <summary>How far the pointer's finger went lately, and in which time. Each older packet counts half as much, so two packets that come too close together do not look like a fast finger.</summary>
    private double _way, _time;

    /// <summary>Reads how large the pad is. It has no fingers before the first <see cref="ReadState"/>.</summary>
    internal Touchpad(int device, IInputFile file, EventStream events)
    {
        _device = device;
        _file = file;
        _events = events;
        _hasSlots = file.Abilities.HasSlots;
        _isButtonPad = file.Abilities.IsButtonPad;
        _touches = new Touch[_hasSlots && file.ReadAxis(Codes.Slot).TryGetValue(out EvdevAbsInfo slot) ? Math.Clamp(slot.Maximum, 0, MaxSlots - 1) + 1 : 1];
        for (int i = 0; i < _touches.Length; i++) _touches[i] = new Touch();

        _ = file.ReadAxis(_hasSlots ? Codes.SlotX : Codes.AbsX).TryGetValue(out EvdevAbsInfo x);
        _ = file.ReadAxis(_hasSlots ? Codes.SlotY : Codes.AbsY).TryGetValue(out EvdevAbsInfo y);
        double width = Math.Max(1, (double)x.Maximum - x.Minimum), height = Math.Max(1, (double)y.Maximum - y.Minimum);
        bool hasSize = x.Resolution > 0 && y.Resolution > 0;
        (_unitsX, _unitsY) = hasSize ? (x.Resolution, y.Resolution) : (width / AssumedWidth, height / AssumedHeight);
        Description = $"{width / _unitsX:0} x {height / _unitsY:0} mm{(hasSize ? "" : " assumed")}, {(_hasSlots ? $"{_touches.Length} slots" : "no slots")}, {(_isButtonPad ? "the pad is the button" : "with buttons")}";
    }

    private sealed class Touch
    {
        /// <summary>The number of the finger, or a negative one without a finger.</summary>
        internal int Id;

        internal bool IsPalm;

        /// <summary>Where it is, and where it was in the packet before.</summary>
        internal int X, Y, LastX, LastY;

        /// <summary>The way in mm since it came, or since the pad was pressed.</summary>
        internal double WayX, WayY;

        /// <summary>Whether it moves nothing, because it has pressed the pad.</summary>
        internal bool IsHeld;

        internal bool IsFinger => Id >= 0 && !IsPalm;

        internal double Way => Length(WayX, WayY);

        internal void BeginWay(bool isHeld)
        {
            WayX = WayY = 0;
            IsHeld = isHeld;
        }
    }

    /// <summary>Gets what the device says of itself, for the log.</summary>
    internal string Description { get; }

    /// <summary>Gets what the button of the pad means with the fingers that are on it: the right one with two.</summary>
    internal PointerButton PadButton => _isButtonPad && _count == 2 && AreTogether() ? PointerButton.Right : PointerButton.Left;

    /// <summary>Handles a code of <see cref="Codes.IsTool"/>.</summary>
    internal void ChangeTool(int code, int value)
    {
        (bool wasTouched, int before) = (_isTouched, _tools);
        int index = Array.IndexOf(s_tools, code);
        if (code == Codes.Touch) _isTouched = value != 0;
        else if (index >= 0) _tools = value != 0 ? _tools | (1 << index) : _tools & ~(1 << index);
        _hasChanged |= wasTouched != _isTouched || before != _tools;
    }

    internal void ChangeAxis(int code, int value)
    {
        if (!_hasSlots)
        {
            if (code == Codes.AbsX) _touches[0].X = value;
            else if (code == Codes.AbsY) _touches[0].Y = value;
            return;
        }

        if (code == Codes.Slot)
        {
            // The kernel names a slot only when it is another one than before. So the values before this were for another slot than the one of the state.
            _isStateWrong |= value == _unnamedSlot;
            _isStateNew = false;
            _slot = value;
        }

        if (code is not (Codes.SlotX or Codes.SlotY or Codes.SlotTouch or Codes.SlotTool) || (uint)_slot >= (uint)_touches.Length) return;
        if (_isStateNew) _unnamedSlot = _slot;
        Touch touch = _touches[_slot];
        switch (code)
        {
            case Codes.SlotX:
                touch.X = value;
                break;
            case Codes.SlotY:
                touch.Y = value;
                break;
            case Codes.SlotTouch when value != touch.Id:
                // Another number without an end of the one before is another finger, too.
                touch.Id = value;
                touch.BeginWay(isHeld: false);
                _hasChanged = true;
                break;
            case Codes.SlotTool when value == Codes.Palm != touch.IsPalm:
                // The device often sees only after a while that a finger is a palm. This finger then has not clicked.
                touch.IsPalm = !touch.IsPalm;
                if (touch.IsPalm) _canBeTap = false;
                _hasChanged = true;
                break;
        }
    }

    /// <summary>Checks the packet that is complete now. When the state was read, the kernel can have had the first part of the packet already, and the state then has the slot of a later part.</summary>
    /// <returns><see langword="false"/> when values went to the wrong slot, and the state has to be read again.</returns>
    internal bool CheckState()
    {
        bool isRight = !_isStateWrong;
        (_isStateNew, _unnamedSlot, _isStateWrong) = (false, -1, false);
        return isRight;
    }

    /// <summary>Handles the packet that is complete now.</summary>
    /// <param name="microseconds">When it happened.</param>
    /// <param name="isPress">Whether a button goes down with it.</param>
    /// <param name="wasButtonDown">Whether a button was down before it.</param>
    internal void EndPacket(long microseconds, bool isPress, bool wasButtonDown)
    {
        double seconds = Math.Clamp(microseconds - _lastPacket, MinMicroseconds, MaxMicroseconds) / 1e6;
        _lastPacket = microseconds;
        if (isPress) _canBeTap = false;
        if (_hasChanged) ChangeFingers(microseconds, isPress || wasButtonDown);
        if (isPress && _isButtonPad) Array.ForEach(_touches, static touch => touch.BeginWay(isHeld: true));

        if (_hasChanged || isPress)
        {
            BeginWays();
            _hasChanged = false;
        }
        else if (_count > 0) Move(microseconds, seconds, isPadDown: _isButtonPad && wasButtonDown);
    }

    /// <summary>Reads which fingers are on the pad now, at the start and when events are lost. They move the pointer from the next packet on, but lifting them is no click.</summary>
    /// <param name="down">The keys and buttons that are down.</param>
    internal void ReadState(ReadOnlySpan<byte> down)
    {
        _isTouched = Codes.Has(down, Codes.Touch);
        _tools = 0;
        for (int i = 0; i < s_tools.Length; i++) _tools |= Codes.Has(down, s_tools[i]) ? 1 << i : 0;
        if (_hasSlots)
        {
            (_isStateNew, _unnamedSlot, _isStateWrong) = (true, -1, false);
            if (_file.ReadAxis(Codes.Slot).TryGetValue(out EvdevAbsInfo slot)) _slot = slot.Value;
            int[] ids = ReadSlots(Codes.SlotTouch, -1), x = ReadSlots(Codes.SlotX, 0), y = ReadSlots(Codes.SlotY, 0), tools = ReadSlots(Codes.SlotTool, 0);
            for (int i = 0; i < _touches.Length; i++) (_touches[i].Id, _touches[i].X, _touches[i].Y, _touches[i].IsPalm) = (ids[i], x[i], y[i], tools[i] == Codes.Palm);
        }
        else
        {
            if (_file.ReadAxis(Codes.AbsX).TryGetValue(out EvdevAbsInfo x)) _touches[0].X = x.Value;
            if (_file.ReadAxis(Codes.AbsY).TryGetValue(out EvdevAbsInfo y)) _touches[0].Y = y.Value;
        }

        Array.ForEach(_touches, static touch => touch.BeginWay(isHeld: false));
        _count = CountFingers();
        _canBeTap = false;
        _hasMoved = true;
        _hasChanged = true;
    }

    private int[] ReadSlots(int axis, int missing)
    {
        int[] values = new int[_touches.Length];
        Array.Fill(values, missing);
        if (_file.ReadSlots(axis, values).IsError) Array.Fill(values, missing);
        return values;
    }

    /// <summary>Counts the fingers, from the number that the device tells and from its slots.</summary>
    private int CountFingers()
    {
        if (!_isTouched) return 0;
        int touches = 0, palms = 0;
        foreach (Touch touch in _touches)
        {
            if (touch.Id < 0) continue;
            touches++;
            if (touch.IsPalm) palms++;
        }

        int told = BitOperations.Log2((uint)_tools << 1);
        if (told == 0)
        {
            // Without a number, there are more fingers than the device has numbers for, if it has one for those in the slots.
            bool isTooMany = touches == _touches.Length && touches <= s_tools.Length && _file.Abilities.HasKey(s_tools[touches - 1]);
            told = isTooMany ? int.MaxValue : touches;
        }

        // More than there are slots: nobody knows where the others are. Fewer than are in the slots: the others only hover. A slot can also be empty before the number changes.
        return Math.Max(0, (told > _touches.Length ? told : Math.Min(told, touches)) - palms);
    }

    private void ChangeFingers(long microseconds, bool isButtonDown)
    {
        int count = CountFingers();
        if (_count == 0 && count > 0)
        {
            // Somebody who holds a button and lifts the finger to go on with a movement does not click.
            _canBeTap = !isButtonDown;
            _hasMoved = false;
            _mostFingers = 0;
            Array.ForEach(_touches, static touch => touch.BeginWay(isHeld: false));
        }

        if (count > _count) _lastCame = microseconds;
        _mostFingers = Math.Max(_mostFingers, count);
        _lastChange = microseconds;
        _isSettling = _hasMoved;
        (_way, _time) = (0, 0);
        if (_count > 0 && count == 0 && _canBeTap && microseconds - _lastCame <= TapMicroseconds) Tap();
        _count = count;
    }

    private void Tap()
    {
        if (_mostFingers > 2) return;
        PointerButton button = _mostFingers == 2 ? PointerButton.Right : PointerButton.Left;
        _events.Send(new InputEvent(_device, Button: new ButtonEvent(button, IsDown: true)));
        _events.Send(new InputEvent(_device, Button: new ButtonEvent(button, IsDown: false)));
    }

    private void BeginWays()
    {
        foreach (Touch touch in _touches) (touch.LastX, touch.LastY) = (touch.X, touch.Y);
    }

    private void Move(long microseconds, double seconds, bool isPadDown)
    {
        bool isUndecided = _canBeTap;
        if (microseconds - _lastCame > TapMicroseconds) _canBeTap = false;

        double sumX = 0, sumY = 0, farthestX = 0, farthestY = 0;
        int count = 0, seen = 0;
        foreach (Touch touch in _touches)
        {
            // The last ones are those that only hover.
            if (!touch.IsFinger || seen++ >= _count) continue;
            double x = ((double)touch.X - touch.LastX) / _unitsX, y = ((double)touch.Y - touch.LastY) / _unitsY;
            (touch.LastX, touch.LastY) = (touch.X, touch.Y);
            if (Length(x, y) > JumpMillimeters) continue;
            touch.WayX += x;
            touch.WayY += y;
            if (touch.Way > TapMillimeters) _canBeTap = false;
            if (touch.IsHeld)
            {
                touch.IsHeld = touch.Way <= PressMillimeters;
                continue;
            }

            count++;
            sumX += x;
            sumY += y;
            if (Length(x, y) > Length(farthestX, farthestY)) (farthestX, farthestY) = (x, y);
        }

        // What came before the decision is not told, so the pointer begins to move from its place.
        if (isUndecided || count == 0 || _isSettling && microseconds - _lastChange < ChangeMicroseconds) return;

        // While one finger holds the pad down, another one can move the pointer.
        if (_count == 1 || isPadDown) MovePointer(farthestX, farthestY, seconds);
        else if (_count == 2) Scroll(sumX / count, sumY / count);
    }

    private void MovePointer(double x, double y, double seconds)
    {
        double length = Length(x, y);
        _way = (_way / 2) + length;
        _time = (_time / 2) + seconds;
        if (length == 0) return;
        double pixels = PixelsPerMillimeter * GetAcceleration(_way / _time);
        _hasMoved = true;
        _events.Send(new InputEvent(_device, Moved: new PointerMovement(x * pixels, y * pixels)));
    }

    /// <summary>The content follows the fingers, as on a touch screen: fingers that go up show what is below.</summary>
    private void Scroll(double x, double y)
    {
        if (x == 0 && y == 0) return;
        _hasMoved = true;
        _events.Send(new InputEvent(_device, Scroll: new ScrollEvent(0 - (x / MillimetersPerStep), 0 - (y / MillimetersPerStep))));
    }

    /// <summary>Gets how much farther than normal the pointer goes: a third for a finger that hardly moves, so that it can reach each pixel, and from 130 mm/s on as much as the finger is faster, but at most 4 times.</summary>
    /// <param name="speed">The speed of the finger in mm/s.</param>
    internal static double GetAcceleration(double speed)
    {
        const double Slow = 7, Fast = 130, Most = 4;
        return speed < Slow ? (1 + (2 * speed / Slow)) / 3 : Math.Clamp(speed / Fast, 1, Most);
    }

    /// <summary>Gets whether two fingers are close to each other. Without the place of both, they are.</summary>
    private bool AreTogether()
    {
        Touch[] fingers = [.. _touches.Where(static touch => touch.IsFinger).Take(_count)];
        return fingers.Length != 2 || Math.Abs((double)fingers[0].X - fingers[1].X) / _unitsX <= TogetherWidth && Math.Abs((double)fingers[0].Y - fingers[1].Y) / _unitsY <= TogetherHeight;
    }

    private static double Length(double x, double y) => Math.Sqrt((x * x) + (y * y));
}
