// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;

namespace XenoAtom.Melody.Surfaces;

/// <summary>
/// The events that the app has not read yet. An app sees no key that goes up without having gone down, or that never goes up. The surface uses it under its lock.
/// </summary>
internal sealed class SurfaceEventQueue
{
    /// <summary>An app that does not read its events loses the input after this many.</summary>
    internal const int MaxCount = 1000;

    private readonly List<SurfaceEvent> _events = [];

    // What is down after the last event of the queue.
    private readonly Dictionary<int, KeyEvent> _keys = [];
    private readonly HashSet<PointerButton> _buttons = [];
    private bool _hasFocus;

    /// <summary>Gets the number of events that wait.</summary>
    internal int Count => _events.Count;

    /// <summary>Gets a number that is another one after each new event.</summary>
    internal int Version { get; private set; }

    internal bool TryRead([NotNullWhen(true)] out SurfaceEvent? surfaceEvent)
    {
        surfaceEvent = _events.Count == 0 ? null : _events[0];
        if (surfaceEvent is null) return false;
        _events.RemoveAt(0);
        return true;
    }

    /// <summary>Adds an event of the display, if it is one for the app.</summary>
    internal void Add(SurfaceEvent surfaceEvent)
    {
        switch (surfaceEvent)
        {
            case { Resized: not null }:
                ReplaceState(surfaceEvent, static other => other.Resized is not null);
                break;
            case { CloseRequested: true }:
                ReplaceState(surfaceEvent, static other => other.CloseRequested is not null);
                break;
            case { HasFocus: { } hasFocus }:
                SetFocus(hasFocus);
                break;
            case { Key: { } key }:
                AddKey(surfaceEvent, key);
                break;
            case { Button: { } button }:
                AddButton(surfaceEvent, button);
                break;
            case { Pointer: not null }:
                if (_events is [.., { Pointer: not null } last])
                {
                    _events.RemoveAt(_events.Count - 1);
                    if (last.IsFromProgram) surfaceEvent = surfaceEvent with { IsFromProgram = true };
                }
                AddInput(surfaceEvent);
                break;
            case { Scroll: not null }:
                AddInput(surfaceEvent);
                break;
        }
    }

    /// <summary>Tells the app that all keys and buttons are up, because nobody will say it: the surface has no focus or no display.</summary>
    internal void ReleaseAll()
    {
        foreach (KeyEvent key in _keys.Values) Append(new SurfaceEvent(Key: key with { IsDown = false, IsRepeat = false, Modifiers = KeyModifiers.None, Text = null }));
        foreach (PointerButton button in _buttons) Append(new SurfaceEvent(Button: new ButtonEvent(button, IsDown: false)));
        _keys.Clear();
        _buttons.Clear();
    }

    private void SetFocus(bool hasFocus)
    {
        if (!hasFocus) ReleaseAll();
        if (_hasFocus == hasFocus) return;
        _hasFocus = hasFocus;
        ReplaceState(new SurfaceEvent(HasFocus: hasFocus), static other => other.HasFocus is not null);
    }

    private void AddKey(SurfaceEvent surfaceEvent, KeyEvent key)
    {
        if (!key.IsDown)
        {
            if (_keys.Remove(key.Code)) Append(surfaceEvent);
        }
        else if (key.IsRepeat)
        {
            // The app already counts a key as released that was down before a new display or without the focus.
            if (_keys.ContainsKey(key.Code)) AddInput(surfaceEvent);
        }
        else if (AddInput(surfaceEvent))
        {
            _keys[key.Code] = key;
        }
    }

    private void AddButton(SurfaceEvent surfaceEvent, ButtonEvent button)
    {
        if (!button.IsDown)
        {
            if (_buttons.Remove(button.Button)) Append(surfaceEvent);
        }
        else if (AddInput(surfaceEvent))
        {
            _buttons.Add(button.Button);
        }
    }

    /// <summary>Only the last value of a state counts, so an app that does not read has one of each kind at most.</summary>
    private void ReplaceState(SurfaceEvent surfaceEvent, Predicate<SurfaceEvent> isSameState)
    {
        _events.RemoveAll(isSameState);
        Append(surfaceEvent);
    }

    /// <summary>What goes up is always added: there is not more of it than what went down.</summary>
    private bool AddInput(SurfaceEvent surfaceEvent)
    {
        if (_events.Count >= MaxCount) return false;
        Append(surfaceEvent);
        return true;
    }

    private void Append(SurfaceEvent surfaceEvent)
    {
        _events.Add(surfaceEvent);
        Version++;
    }
}
