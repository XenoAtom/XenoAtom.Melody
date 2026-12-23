// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The keyboards and the pointers of the machine. An app never uses it: it gets its events from its <see cref="ISurface"/>, and only while it is in front.</summary>
[MelodyContract("melody.input", 1, Json = typeof(InputJson))]
public interface IInput
{
    /// <summary>Gets the devices that are read now.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The devices, sorted by their number.</returns>
    [Idempotent]
    Task<InputDevice[]> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives all events of all devices from now on. Only the display gets this, because everything that somebody types is in it. The stream ends with <see cref="JsonRpcErrorCodes.Exhausted"/>
    /// when the reader is too slow. Whoever then begins again has to release all keys that are down.
    /// </summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The events.</returns>
    [RequiresPermission("read", PermissionLevel.Restricted)]
    IAsyncEnumerable<InputEvent> ReadEventsAsync(CancellationToken cancellationToken = default);

    /// <summary>Types a text, as if somebody sat at the machine. The call fails with <see cref="JsonRpcErrorCodes.InvalidParams"/> when the keyboard has no key for a character.</summary>
    /// <param name="text">The text, at most 4,096 characters. A line feed is the key <c>Enter</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when all keys are released again.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task TypeTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Presses keys together, and releases them. The call fails with <see cref="JsonRpcErrorCodes.InvalidParams"/> when a key is not known.</summary>
    /// <param name="keys">Names of <see cref="KeyNames"/> with a plus between them, such as <c>Ctrl+Shift+T</c>. <c>Ctrl</c>, <c>Shift</c>, <c>Alt</c> and <c>Meta</c> are the left ones.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when all keys are released again.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task PressKeysAsync(string keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Presses keys and leaves them down, or releases them. They change what the other calls type and click, and nobody releases them for a caller that has gone. The call fails with
    /// <see cref="JsonRpcErrorCodes.InvalidParams"/> when a key is not known.
    /// </summary>
    /// <param name="keys">The keys, as for <see cref="PressKeysAsync"/>.</param>
    /// <param name="isDown">Whether they go down.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the events are sent.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task SetKeysAsync(string keys, bool isDown, CancellationToken cancellationToken = default);

    /// <summary>Moves the pointer.</summary>
    /// <param name="x">The position from the left side of the screen, which is 0, to the right one, which is 1.</param>
    /// <param name="y">The position from the top of the screen, which is 0, to the bottom, which is 1.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the event is sent.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task MovePointerAsync(double x, double y, CancellationToken cancellationToken = default);

    /// <summary>Presses a button of the pointer, and releases it.</summary>
    /// <param name="button">The button.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the events are sent.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task ClickAsync(PointerButton button, CancellationToken cancellationToken = default);

    /// <summary>Presses a button of the pointer and leaves it down, for example to drag something, or releases it. Nobody releases it for a caller that has gone.</summary>
    /// <param name="button">The button.</param>
    /// <param name="isDown">Whether it goes down.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the event is sent.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task SetButtonAsync(PointerButton button, bool isDown, CancellationToken cancellationToken = default);

    /// <summary>Turns the wheels.</summary>
    /// <param name="x">How many steps to the right.</param>
    /// <param name="y">How many steps down.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the event is sent.</returns>
    [RequiresPermission("inject", PermissionLevel.Development)]
    Task ScrollAsync(double x, double y, CancellationToken cancellationToken = default);
}

/// <summary>A device that is read.</summary>
/// <param name="Id">Its number. No other device gets it before the service starts again. The events of <see cref="IInput.TypeTextAsync"/> and of the calls like it have the number 0.</param>
/// <param name="Name">What the device says of itself.</param>
/// <param name="File">Its file in <c>/dev</c>, such as <c>input/event3</c>.</param>
/// <param name="Kind">What it is: <c>keyboard</c>, <c>mouse</c>, <c>touchpad</c>, which gives the same events as a mouse, <c>tablet</c>, which gives a position instead of a movement, or <c>buttons</c>, such as the power button. Later versions can have more.</param>
public sealed record InputDevice(int Id, string Name, string File, string Kind);

/// <summary>What happened at a device: one member is set besides its number, and the others are not sent. Without one, it is an event of a newer version, which the reader ignores.</summary>
/// <param name="Device">The <see cref="InputDevice.Id"/>, or 0.</param>
/// <param name="Key">A key went down or up, or repeats.</param>
/// <param name="Pointer">The pointer is at this position, which goes from 0 to 1.</param>
/// <param name="Moved">A mouse has moved, or a finger on a touchpad. Only the display knows where the pointer is then.</param>
/// <param name="Button">A button of the pointer went down or up.</param>
/// <param name="Scroll">A wheel has turned, or two fingers have moved on a touchpad.</param>
public sealed record InputEvent(
    int Device,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KeyEvent? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PointerEvent? Pointer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PointerMovement? Moved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ButtonEvent? Button = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScrollEvent? Scroll = null);

/// <summary>A key.</summary>
/// <param name="Key">Its name, one of <see cref="KeyNames"/>. It is an empty text for a key without a name.</param>
/// <param name="Code">The number that the kernel gives to the key, which is its place on the keyboard.</param>
/// <param name="IsDown">Whether the key is down.</param>
/// <param name="IsRepeat">Whether the key was already down.</param>
/// <param name="Modifiers">The other keys that are down.</param>
/// <param name="Text">What the key types, or <see langword="null"/>.</param>
public sealed record KeyEvent(string Key, int Code, bool IsDown, bool IsRepeat, KeyModifiers Modifiers, string? Text);

/// <summary>A position of the pointer.</summary>
/// <param name="X">From the left.</param>
/// <param name="Y">From the top.</param>
public sealed record PointerEvent(double X, double Y);

/// <summary>A movement of a mouse or a touchpad.</summary>
/// <param name="X">To the right, in pixels. One is a step of a mouse. A touchpad also gives parts of one.</param>
/// <param name="Y">Down, in pixels.</param>
public sealed record PointerMovement(double X, double Y);

/// <summary>A button of the pointer.</summary>
/// <param name="Button">The button.</param>
/// <param name="IsDown">Whether it is down.</param>
public sealed record ButtonEvent(PointerButton Button, bool IsDown);

/// <summary>A turn of the wheels. Many mice and all touchpads also give parts of a step.</summary>
/// <param name="X">How many steps to the right.</param>
/// <param name="Y">How many steps down.</param>
public sealed record ScrollEvent(double X, double Y);

/// <summary>The keys that change what other keys mean.</summary>
[Flags]
public enum KeyModifiers
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>One of the shift keys is down.</summary>
    Shift = 1,

    /// <summary>One of the control keys is down.</summary>
    Ctrl = 2,

    /// <summary>One of the alt keys is down.</summary>
    Alt = 4,

    /// <summary>One of the keys with a logo is down.</summary>
    Meta = 8,

    /// <summary>The keyboard writes capital letters.</summary>
    CapsLock = 16,

    /// <summary>The keypad writes digits.</summary>
    NumLock = 32,
}

/// <summary>The buttons of a pointer.</summary>
public enum PointerButton
{
    /// <summary>The left button.</summary>
    Left = 0,

    /// <summary>The right button.</summary>
    Right = 1,

    /// <summary>The middle button, which is often the wheel.</summary>
    Middle = 2,

    /// <summary>The button at the side that goes back.</summary>
    Back = 3,

    /// <summary>The button at the side that goes forward.</summary>
    Forward = 4,
}

/// <summary>The types of <see cref="IInput"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(InputDevice[]))]
[JsonSerializable(typeof(InputEvent))]
[JsonSerializable(typeof(PointerButton))]
public sealed partial class InputJson : JsonSerializerContext;
