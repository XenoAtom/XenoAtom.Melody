// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.DisplayService;

/// <summary>Gives the events of the keyboards and mice to the surface that has the focus, and to no other one. <c>Alt+Tab</c> and <c>Alt+F4</c> belong to the display.</summary>
/// <remarks>
/// <para>A key that goes up belongs to the surface in which it went down. So a surface that comes to the front never sees the end of a key that was typed in another one.</para>
/// <para>For an app, all keyboards are one, and all mice too: a key is down until nobody holds it anymore, on whichever keyboard.</para>
/// <para>What a program has made with <see cref="IInput"/> has a mark, because some apps only believe a person.</para>
/// </remarks>
internal sealed class InputRouter
{
    private readonly Dictionary<(int Device, int Code), KeyEvent> _keys = [];
    private readonly HashSet<(int Device, PointerButton Button)> _buttons = [];
    private Surface? _focus;
    private int _width, _height;
    private double _x, _y;
    private bool _isPointerOfProgram; // The last movement was one of a program, or its origin is unknown.

    /// <summary>Creates the router.</summary>
    /// <param name="pointer">Where the pointer was for the process before, or <see langword="null"/>. <see cref="Resize"/> limits it to the screen.</param>
    internal InputRouter((int X, int Y)? pointer = null)
    {
        // The position that survives a crash has no record of who moved it.
        _isPointerOfProgram = pointer is not null;
        Pointer = pointer;
        if (pointer is not null) (_x, _y) = pointer.Value;
    }

    /// <summary>Gets what is called for <c>Alt+Tab</c>.</summary>
    internal required Action OnNextSurface { get; init; }

    /// <summary>Gets what is called when the pointer is at another place.</summary>
    internal required Action OnPointerMoved { get; init; }

    /// <summary>Gets where the pointer is on the screen in pixels, or <see langword="null"/> before the first movement.</summary>
    internal (int X, int Y)? Pointer { get; private set; }

    /// <summary>Gets the surface that gets the keys, or <see langword="null"/> when nobody does.</summary>
    internal Surface? Focused => _focus;

    /// <summary>Gives the focus to a surface, and tells it where the pointer is.</summary>
    /// <param name="next">The surface, or <see langword="null"/> when the screen shows none.</param>
    internal void Focus(Surface? next)
    {
        if (next == _focus) return;
        _keys.Clear();
        _buttons.Clear();
        Surface? previous = _focus;
        _focus = next;
        previous?.Notify(new SurfaceEvent(HasFocus: false));
        next?.Notify(new SurfaceEvent(HasFocus: true));
        if (Pointer is not null) next?.Notify(new SurfaceEvent(Pointer: new PointerEvent(_x, _y), IsFromProgram: _isPointerOfProgram));
    }

    /// <summary>Takes the focus away from a surface that has ended.</summary>
    internal void Remove(Surface surface)
    {
        if (surface == _focus) Focus(null);
    }

    /// <summary>Tells how large the screen is.</summary>
    internal void Resize(int width, int height)
    {
        if (Pointer is not null) MovePointer(_width > 0 ? _x * width / _width : _x, _height > 0 ? _y * height / _height : _y, width, height);
        (_width, _height) = (width, height);
    }

    internal void Handle(InputEvent input)
    {
        if (input.Key is { } key) Handle(input.Device, key);
        if (input.Pointer is not null || input.Moved is not null) _isPointerOfProgram = IsProgram(input.Device);
        if (input.Pointer is { } position) MovePointer(position.X * _width, position.Y * _height, _width, _height);
        if (input.Moved is { } movement)
        {
            // The first movement begins in the middle.
            if (Pointer is null) (_x, _y) = (_width / 2.0, _height / 2.0);
            MovePointer(_x + movement.X, _y + movement.Y, _width, _height);
        }
        if (input.Button is { } button) Handle(input.Device, button);
        if (input.Scroll is { } scroll) _focus?.Notify(new SurfaceEvent(Scroll: scroll, IsFromProgram: IsProgram(input.Device)));
    }

    /// <summary>Gets whether a device is none, but the calls of <see cref="IInput"/>.</summary>
    private static bool IsProgram(int device) => device == 0;

    /// <summary>Releases everything that is down, because nobody will tell when it goes up.</summary>
    internal void ReleaseAll()
    {
        // An app that has not read its events loses its surface with the next one, and then another surface has the focus.
        Surface? focus = _focus;
        KeyEvent[] keys = [.. _keys.Values.DistinctBy(static key => key.Code)];
        PointerButton[] buttons = [.. _buttons.Select(static item => item.Button).Distinct()];
        _keys.Clear();
        _buttons.Clear();
        foreach (KeyEvent key in keys) focus!.Notify(new SurfaceEvent(Key: key with { IsDown = false, IsRepeat = false, Modifiers = KeyModifiers.None, Text = null }));
        foreach (PointerButton button in buttons) focus!.Notify(new SurfaceEvent(Button: new ButtonEvent(button, IsDown: false)));
    }

    private void Handle(int device, KeyEvent key)
    {
        if (key is { IsDown: true, Key: KeyNames.Tab or "F4" } && (key.Modifiers & KeyModifiers.Alt) != 0)
        {
            if (key.IsRepeat) return;
            if (key.Key == KeyNames.Tab) OnNextSurface();
            else _focus?.Notify(new SurfaceEvent(CloseRequested: true));
            return;
        }

        if (key.IsDown)
        {
            if (_focus is null || key.IsRepeat && !_keys.ContainsKey((device, key.Code))) return;

            // On a second keyboard it types its text again, but for the app it is down already.
            if (IsDown(key.Code)) key = key with { IsRepeat = true };
            _keys[(device, key.Code)] = key;
        }
        else if (!_keys.Remove((device, key.Code)) || IsDown(key.Code)) return;
        _focus!.Notify(new SurfaceEvent(Key: key, IsFromProgram: IsProgram(device)));

        bool IsDown(int code) => _keys.Keys.Any(item => item.Code == code);
    }

    private void Handle(int device, ButtonEvent button)
    {
        bool wasDown = IsDown();
        if (button.IsDown && _focus is not null) _buttons.Add((device, button.Button));
        else if (!button.IsDown) _buttons.Remove((device, button.Button));
        if (IsDown() != wasDown) _focus!.Notify(new SurfaceEvent(Button: button, IsFromProgram: IsProgram(device)));

        bool IsDown() => _buttons.Any(item => item.Button == button.Button);
    }

    private void MovePointer(double x, double y, int width, int height)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(x) || !double.IsFinite(y)) return;
        (_x, _y) = (Math.Clamp(x, 0, width - 1), Math.Clamp(y, 0, height - 1));
        Pointer = ((int)_x, (int)_y);
        OnPointerMoved();
        _focus?.Notify(new SurfaceEvent(Pointer: new PointerEvent(_x, _y), IsFromProgram: _isPointerOfProgram));
    }
}
