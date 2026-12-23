// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.InputService;

/// <summary>
/// The keys that are down on all devices, and the locks. All keyboards of the machine work together: shift on one of them changes what another one types. The calls for the PC are a keyboard of
/// their own, so a key that somebody holds changes nothing in their text. The locks are the same for all.
/// </summary>
/// <remarks>What is typed is a secret: no message of an exception here may contain a key.</remarks>
internal sealed class Keyboard(EventStream events)
{
    /// <summary>The number of the device whose keys the calls for the PC press.</summary>
    internal const int CallsDevice = 0;

    private const KeyModifiers RestartModifiers = KeyModifiers.Ctrl | KeyModifiers.Alt;

    /// <summary>In the order in which they went down.</summary>
    private readonly List<(int Device, int Code)> _down = [];

    /// <summary>Gets or sets the locks that are on: <see cref="KeyModifiers.CapsLock"/> and <see cref="KeyModifiers.NumLock"/>.</summary>
    internal KeyModifiers Locks { get; set; }

    /// <summary>Gets what is told when a key has changed <see cref="Locks"/>.</summary>
    internal required Action OnLocksChanged { get; init; }

    /// <summary>Gets what is told when a power button goes down.</summary>
    internal required Action OnPowerButton { get; init; }

    /// <summary>Gets what is told when Ctrl+Alt+Del is pressed. The kernel does not see it, because the service takes the keyboards for itself.</summary>
    internal required Action OnRestartKeys { get; init; }

    internal bool IsDown(int device, int code) => _down.Contains((device, code));

    /// <summary>Remembers a key that was already down when the device was opened. Its readers are not told.</summary>
    internal void Adopt(int device, int code) => _down.Add((device, code));

    /// <summary>Handles what the kernel says of a key.</summary>
    /// <param name="device">The number of the device.</param>
    /// <param name="code">The key.</param>
    /// <param name="value">0: it went up. 1: it went down. 2: it repeats.</param>
    internal void Change(int device, int code, int value)
    {
        bool wasDown = IsDown(device, code);
        switch (value)
        {
            case 0 when wasDown:
                _down.Remove((device, code));
                break;
            case 1 when !wasDown:
                _down.Add((device, code));
                ChangeLock(code);
                if (code == Codes.KeyPower) OnPowerButton();
                if (code is Codes.KeyDelete or Codes.KeyKeypadDecimal && (GetModifiers(device, code) & RestartModifiers) == RestartModifiers) OnRestartKeys();
                break;
            case 2 when wasDown:
                break;
            default:
                return;
        }

        KeyModifiers modifiers = GetModifiers(device, code);
        events.Send(new InputEvent(device, Key: new KeyEvent(KeyMap.GetName(code), code, IsDown: value != 0, IsRepeat: value == 2, modifiers, value == 0 ? null : KeyMap.GetText(code, modifiers))));
    }

    /// <summary>Releases all keys of a device, the last one first.</summary>
    internal void ReleaseAll(int device)
    {
        for (int i = _down.Count - 1; i >= 0; i--)
        {
            if (_down[i].Device == device) Change(device, _down[i].Code, 0);
        }
    }

    private void ChangeLock(int code)
    {
        KeyModifiers changed = code switch
        {
            Codes.KeyCapsLock => KeyModifiers.CapsLock,
            Codes.KeyNumLock => KeyModifiers.NumLock,
            _ => KeyModifiers.None,
        };
        if (changed == KeyModifiers.None) return;
        Locks ^= changed;
        OnLocksChanged();
    }

    /// <summary>Gets the locks, and what the other keys that are down change.</summary>
    private KeyModifiers GetModifiers(int device, int code)
    {
        KeyModifiers modifiers = Locks;
        foreach ((int otherDevice, int other) in _down)
        {
            if ((otherDevice, other) == (device, code) || (otherDevice == CallsDevice) != (device == CallsDevice)) continue;
            modifiers |= other switch
            {
                Codes.KeyLeftShift or Codes.KeyRightShift => KeyModifiers.Shift,
                Codes.KeyLeftCtrl or Codes.KeyRightCtrl => KeyModifiers.Ctrl,
                Codes.KeyLeftAlt or Codes.KeyRightAlt => KeyModifiers.Alt,
                Codes.KeyLeftMeta or Codes.KeyRightMeta => KeyModifiers.Meta,
                _ => KeyModifiers.None,
            };
        }

        return modifiers;
    }
}
