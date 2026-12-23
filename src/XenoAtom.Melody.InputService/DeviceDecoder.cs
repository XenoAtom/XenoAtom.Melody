// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;
using KernelEvent = XenoAtom.Melody.Linux.Devices.InputEvent;

namespace XenoAtom.Melody.InputService;

/// <summary>
/// Makes events of what the kernel says of one device. The kernel sends packets, such as a movement along both axes. The place comes first of each packet, so a click is where the pointer is.
/// </summary>
/// <remarks>What is typed is a secret: no message of an exception here may contain a key.</remarks>
internal sealed class DeviceDecoder
{
    /// <summary>The size of one read: 64 events.</summary>
    internal const int BufferSize = 64 * 24;

    /// <summary>How often the state of a touchpad is read when new events come meanwhile.</summary>
    private const int MaxAttempts = 4;

    private readonly int _device;
    private readonly IInputFile _file;
    private readonly Keyboard _keyboard;
    private readonly EventStream _events;
    private readonly bool _hasPosition;
    private readonly bool _hasFineWheel, _hasFineHWheel;
    private readonly Touchpad? _touchpad;

    /// <summary>The buttons that are down, also those without a meaning here. What touches a touchpad is not one of them.</summary>
    private readonly HashSet<int> _buttons = [];

    /// <summary>What <see cref="Codes.ButtonLeft"/> has meant when it went down. The pad of a touchpad is also the right button.</summary>
    private PointerButton _leftButton = PointerButton.Left;

    private Axis _x, _y;

    // The packet that is not complete.
    private readonly List<(int Code, int Value)> _changes = [];
    private bool _isAtNewPosition;
    private long _movedX, _movedY, _wheel, _hWheel;

    /// <summary>Begins with the state that the device has now. A key that is already down is not told.</summary>
    internal DeviceDecoder(int device, IInputFile file, Keyboard keyboard, EventStream events)
    {
        _device = device;
        _file = file;
        _keyboard = keyboard;
        _events = events;
        _hasPosition = file.Abilities.HasPosition;
        _hasFineWheel = file.Abilities.HasMovement(Codes.RelWheelHighResolution);
        _hasFineHWheel = file.Abilities.HasMovement(Codes.RelHWheelHighResolution);
        if (_hasPosition) ReadPosition();

        Span<byte> down = stackalloc byte[Codes.KeyCount / 8];
        if (file.Abilities.IsTouchpad) _touchpad = new Touchpad(device, file, events);
        ReadState(down);
        for (int code = 0; code < Codes.KeyCount; code++)
        {
            if (!Codes.Has(down, code) || IsTool(code)) continue;
            if (Codes.IsButton(code)) _buttons.Add(code);
            else _keyboard.Adopt(device, code);
        }
    }

    /// <summary>Gets what a touchpad says of itself, for the log.</summary>
    internal string? Description => _touchpad?.Description;

    private record struct Axis(int Minimum, int Maximum, int Value)
    {
        /// <summary>Gets the place from 0 to 1. A device can say what it wants, also that it has no width.</summary>
        internal readonly double Position => Maximum <= Minimum ? 0 : Math.Clamp(((double)Value - Minimum) / ((double)Maximum - Minimum), 0, 1);
    }

    /// <summary>Handles what was read.</summary>
    /// <param name="bytes">Whole events: the kernel never gives a part of one.</param>
    internal void Decode(ReadOnlySpan<byte> bytes)
    {
        foreach (KernelEvent value in MemoryMarshal.Cast<byte, KernelEvent>(bytes))
        {
            switch (value.Type)
            {
                case EvdevEventType.Syn when value.Code == Codes.SynDropped || (value.Code == Codes.SynReport && _touchpad?.CheckState() == false):
                    // The rest is older than the state that is read now.
                    ReadStateAgain(GetMicroseconds(value));
                    return;
                case EvdevEventType.Syn when value.Code == Codes.SynReport:
                    EndPacket(GetMicroseconds(value));
                    break;
                case EvdevEventType.Key when IsTool(value.Code):
                    _touchpad!.ChangeTool(value.Code, value.Value);
                    break;
                case EvdevEventType.Key:
                    _changes.Add((value.Code, value.Value));
                    break;
                case EvdevEventType.Rel:
                    AddMovement(value.Code, value.Value);
                    break;
                case EvdevEventType.Abs when _touchpad is not null:
                    _touchpad.ChangeAxis(value.Code, value.Value);
                    break;
                case EvdevEventType.Abs when _hasPosition && value.Code == Codes.AbsX:
                    _x.Value = value.Value;
                    _isAtNewPosition = true;
                    break;
                case EvdevEventType.Abs when _hasPosition && value.Code == Codes.AbsY:
                    _y.Value = value.Value;
                    _isAtNewPosition = true;
                    break;
            }
        }
    }

    /// <summary>Releases all keys and buttons that are down, because the device is gone.</summary>
    internal void ReleaseAll()
    {
        _keyboard.ReleaseAll(_device);
        foreach (int code in _buttons.ToArray()) ChangeButton(code, 0);
    }

    private static long GetMicroseconds(in KernelEvent value) => (value.Seconds * 1_000_000) + value.Microseconds;

    /// <summary>Gets whether a code only tells what is on the touchpad. On other devices, a touch is a button.</summary>
    private bool IsTool(int code) => _touchpad is not null && Codes.IsTool(code);

    private void AddMovement(int code, int value)
    {
        switch (code)
        {
            case Codes.RelX:
                _movedX += value;
                break;
            case Codes.RelY:
                _movedY += value;
                break;

            // A wheel with a high resolution sends each turn twice: in small parts, and as whole steps.
            case Codes.RelWheelHighResolution:
                _wheel += value;
                break;
            case Codes.RelWheel when !_hasFineWheel:
                _wheel += (long)value * Codes.WheelStep;
                break;
            case Codes.RelHWheelHighResolution:
                _hWheel += value;
                break;
            case Codes.RelHWheel when !_hasFineHWheel:
                _hWheel += (long)value * Codes.WheelStep;
                break;
        }
    }

    private void EndPacket(long microseconds)
    {
        _touchpad?.EndPacket(microseconds, isPress: _changes.Exists(static change => change.Value == 1 && Codes.IsButton(change.Code)), wasButtonDown: _buttons.Count > 0);

        // The kernel is silent about a place that is the same as the last one of this device, also when another one has moved the pointer since then.
        if (_hasPosition && (_isAtNewPosition || _changes.Exists(static change => change.Value == 1 && FindButton(change.Code) is not null)))
            _events.Send(new InputEvent(_device, Pointer: new PointerEvent(_x.Position, _y.Position)));
        if (_movedX != 0 || _movedY != 0) _events.Send(new InputEvent(_device, Moved: new PointerMovement(_movedX, _movedY)));

        foreach ((int code, int value) in _changes)
        {
            if (Codes.IsButton(code)) ChangeButton(code, value);
            else _keyboard.Change(_device, code, value);
        }

        // For the kernel, a turn away from the person is positive.
        if (_wheel != 0 || _hWheel != 0) _events.Send(new InputEvent(_device, Scroll: new ScrollEvent(_hWheel / (double)Codes.WheelStep, -_wheel / (double)Codes.WheelStep)));
        ClearPacket();
    }

    private void ClearPacket()
    {
        _changes.Clear();
        _isAtNewPosition = false;
        _movedX = _movedY = _wheel = _hWheel = 0;
    }

    /// <summary>The kernel has dropped events. What has changed meanwhile becomes one packet, so no key stays down.</summary>
    private void ReadStateAgain(long microseconds)
    {
        ClearPacket();

        // An old event that is read after the state would bring a key back that is up.
        SkipEvents();
        Span<byte> down = stackalloc byte[Codes.KeyCount / 8];
        ReadState(down);
        AddChanges(down, isDown: false);
        AddChanges(down, isDown: true);
        if (_hasPosition)
        {
            (Axis x, Axis y) = (_x, _y);
            ReadPosition();
            _isAtNewPosition = (x, y) != (_x, _y);
        }

        EndPacket(microseconds);
    }

    /// <summary>Reads what waits, and forgets it.</summary>
    /// <returns><see langword="false"/> when nothing did.</returns>
    private bool SkipEvents()
    {
        Span<byte> old = stackalloc byte[BufferSize];
        bool hasRead = false;
        while (_file.Read(old) is { IsSuccess: true } read)
        {
            hasRead |= read.Value > 0;
            if (read.Value < old.Length) break;
        }

        return hasRead;
    }

    private void AddChanges(ReadOnlySpan<byte> down, bool isDown)
    {
        for (int code = 0; code < Codes.KeyCount; code++)
        {
            if (IsTool(code)) continue;
            bool wasDown = Codes.IsButton(code) ? _buttons.Contains(code) : _keyboard.IsDown(_device, code);
            if (wasDown != isDown && Codes.Has(down, code) == isDown) _changes.Add((code, isDown ? 1 : 0));
        }
    }

    /// <summary>Reads what is down, and which fingers are on a touchpad. An event that came meanwhile can belong to another slot than the one that the state tells, so the state is then read again.</summary>
    private void ReadState(Span<byte> down)
    {
        int attempts = 0;
        do
        {
            ReadKeys(down);
            _touchpad?.ReadState(down);
        } while (_touchpad is not null && ++attempts < MaxAttempts && SkipEvents());
    }

    /// <summary>Reads what is down. Without an answer it is nothing: a key that goes up too early is better than one that stays down.</summary>
    private void ReadKeys(Span<byte> down)
    {
        down.Clear();
        if (_file.ReadKeys(down).IsError) down.Clear();
    }

    private void ReadPosition()
    {
        if (_file.ReadAxis(Codes.AbsX).TryGetValue(out EvdevAbsInfo x)) _x = new Axis(x.Minimum, x.Maximum, x.Value);
        if (_file.ReadAxis(Codes.AbsY).TryGetValue(out EvdevAbsInfo y)) _y = new Axis(y.Minimum, y.Maximum, y.Value);
    }

    private void ChangeButton(int code, int value)
    {
        if (code == Codes.ButtonLeft && value == 1 && _touchpad is not null && !_buttons.Contains(code)) _leftButton = _touchpad.PadButton;
        PointerButton? button = GetButton(code);
        bool wasDown = IsDown(button);
        if (value == 0) _buttons.Remove(code);
        else if (value == 1) _buttons.Add(code);

        // A device can have two for the same one, such as the tip of a pen and a button.
        bool isDown = IsDown(button);
        if (button is not null && isDown != wasDown) _events.Send(new InputEvent(_device, Button: new ButtonEvent(button.Value, isDown)));
    }

    private bool IsDown(PointerButton? button)
    {
        foreach (int code in _buttons)
        {
            if (GetButton(code) == button) return true;
        }

        return false;
    }

    private PointerButton? GetButton(int code) => code == Codes.ButtonLeft ? _leftButton : FindButton(code);

    private static PointerButton? FindButton(int code) => code switch
    {
        Codes.ButtonLeft or Codes.Touch => PointerButton.Left,
        Codes.ButtonRight or Codes.Stylus => PointerButton.Right,
        Codes.ButtonMiddle or Codes.Stylus2 => PointerButton.Middle,
        Codes.ButtonSide or Codes.ButtonBack => PointerButton.Back,
        Codes.ButtonExtra or Codes.ButtonForward => PointerButton.Forward,
        _ => null,
    };
}
