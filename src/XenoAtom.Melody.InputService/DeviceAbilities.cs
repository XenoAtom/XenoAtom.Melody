// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService;

/// <summary>What a device can send and show, as the masks of the kernel, and what the service makes of it.</summary>
/// <param name="Keys">The keys and buttons.</param>
/// <param name="Movements">The relative axes.</param>
/// <param name="Axes">The absolute axes.</param>
/// <param name="Lights">The lights.</param>
/// <param name="Properties">What kind of pointer it is.</param>
internal sealed record DeviceAbilities(byte[] Keys, byte[] Movements, byte[] Axes, byte[] Lights, byte[] Properties)
{
    /// <summary>Gets whether the device is a touchpad. It gives the place of a finger on itself, which is no place on the screen: <see cref="Touchpad"/> makes movements of it.</summary>
    internal bool IsTouchpad => HasAxes && HasKey(Codes.ToolFinger) && !HasKey(Codes.ToolPen) && !Codes.Has(Properties, Codes.PropertyDirect);

    /// <summary>Gets <see cref="Contracts.InputDevice.Kind"/>, or <see langword="null"/> for a device that the service does not read, such as a game controller.</summary>
    internal string? Kind =>
        IsTouchpad ? "touchpad"
        : HasPosition ? "tablet"
        : HasMovement(Codes.RelX) && HasMovement(Codes.RelY) ? "mouse"
        : HasKey(Codes.KeyA) || HasKey(Codes.KeyEnter) ? "keyboard"
        : HasAnyKey ? "buttons"
        : HasMovement(Codes.RelWheel) || HasMovement(Codes.RelHWheel) ? "mouse"
        : null;

    /// <summary>Gets whether the device gives a place on the screen. A game controller and a sensor have the same axes for something else.</summary>
    internal bool HasPosition => HasAxes && !IsTouchpad && !Codes.Has(Properties, Codes.PropertyAccelerometer)
        && (HasKey(Codes.ButtonLeft) || HasKey(Codes.Touch) || HasKey(Codes.ToolPen) || Codes.Has(Properties, Codes.PropertyDirect));

    /// <summary>Gets whether the device tells the place of each finger, in a slot of its own.</summary>
    internal bool HasSlots => Codes.Has(Axes, Codes.Slot) && Codes.Has(Axes, Codes.SlotTouch) && Codes.Has(Axes, Codes.SlotX) && Codes.Has(Axes, Codes.SlotY);

    /// <summary>Gets whether the only button of a touchpad is the pad itself, so that nobody can press a right one.</summary>
    internal bool IsButtonPad => Codes.Has(Properties, Codes.PropertyButtonPad) || !HasKey(Codes.ButtonRight);

    internal bool HasLights => Codes.Has(Lights, Codes.LightCapsLock) || Codes.Has(Lights, Codes.LightNumLock);

    internal bool HasMovement(int code) => Codes.Has(Movements, code);

    private bool HasAxes => Codes.Has(Axes, Codes.AbsX) && Codes.Has(Axes, Codes.AbsY);

    private bool HasAnyKey
    {
        get
        {
            for (int code = 1; code < Codes.KeyCount; code++)
            {
                if (HasKey(code) && !Codes.IsButton(code)) return true;
            }

            return false;
        }
    }

    internal bool HasKey(int code) => Codes.Has(Keys, code);
}
