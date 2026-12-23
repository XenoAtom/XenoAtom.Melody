// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.InputService;

/// <summary>
/// Reads all keyboards and pointers of the machine, and gives their events to the display. The power button switches the machine off, and Ctrl+Alt+Del restarts it.
/// </summary>
/// <remarks>
/// <para><b>What is typed is a secret.</b> No key, no text and no name of a key is in the log or in the message of an exception. The only exception to this is the answer to a caller of
/// <see cref="IInput.TypeTextAsync"/>, which contains the character of its own text that has no key.</para>
/// <para><b>A new reader is not told which keys are down.</b> Its events begin with the next one, so a key that somebody holds does not act a second time after a new start of the display. The
/// reader releases all keys when a stream ends, and ignores it when a key goes up that is not down for it. <see cref="KeyEvent.Modifiers"/> is always right: it also contains the keys that were
/// down before.</para>
/// <para>The keys that are down on all keyboards change each other. The calls for the PC are a keyboard of their own, so they type the same text whatever somebody holds. The locks are common to all.</para>
/// </remarks>
[MelodyService("melody.input", Start = ServiceStart.Boot)]
[UseDevice("input", ReadWrite = true)]
[WaitFor("devices.ready")]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class InputService : IInput, IServiceStart
{
    /// <summary>The longest text of <see cref="TypeTextAsync"/>, and the longest list of keys of <see cref="PressKeysAsync"/>.</summary>
    internal const int MaxTextLength = 4096, MaxKeysLength = 128;

    /// <summary>The largest turn of a wheel in one call.</summary>
    internal const double MaxScroll = 1000;

    private readonly ServiceContext _context;
    private readonly IDevices _deviceList;
    private readonly IServices _services;
    private readonly EventStream _events = new();
    private readonly Keyboard _keyboard;
    private readonly InputDevices _devices;

    /// <summary>One call for the PC at a time, so that two texts are not mixed.</summary>
    private readonly SemaphoreSlim _calls = new(1);

    private bool _isMachineEnding;

    public InputService(ServiceContext context, IDevices devices, IServices services)
    {
        _context = context;
        _deviceList = devices;
        _services = services;
        _keyboard = new Keyboard(_events) { OnLocksChanged = () => _devices!.ShowLocks(), OnPowerButton = () => EndMachine("switch off", _services!.PowerOffAsync), OnRestartKeys = () => EndMachine("restart", _services!.RebootAsync) };
        _devices = new InputDevices(context, _keyboard, _events);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _context.RunInBackground(stopping => _devices.WatchAsync(_deviceList, stopping));
        return Task.CompletedTask;
    }

    public Task<InputDevice[]> ListDevicesAsync(CancellationToken cancellationToken) => Task.FromResult(_devices.List());

    public IAsyncEnumerable<InputEvent> ReadEventsAsync(CancellationToken cancellationToken) => _events.ReadAsync(cancellationToken);

    public Task TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        if (text.Length > MaxTextLength) throw Refuse($"The text has {text.Length} characters. At most {MaxTextLength} are possible.");
        foreach (Rune character in text.EnumerateRunes())
        {
            if (!character.IsAscii || !KeyMap.TryFindStroke((char)character.Value, KeyModifiers.None, out _, out _))
                throw Refuse($"The keyboard has no key for {(Rune.IsControl(character) ? "" : $"'{character}' ")}U+{character.Value:X4}. Nothing was typed.");
        }

        return RunCallAsync(async () =>
        {
            foreach (char character in text)
            {
                await _events.WaitForRoomAsync(cancellationToken);

                // Somebody can have changed the lock meanwhile.
                KeyMap.TryFindStroke(character, _keyboard.Locks, out int code, out bool isShifted);
                Press(isShifted ? [Codes.KeyLeftShift, code] : [code]);
            }
        }, cancellationToken);
    }

    public Task PressKeysAsync(string keys, CancellationToken cancellationToken)
    {
        int[] codes = ParseKeys(keys);
        return SendAsync(() => Press(codes), cancellationToken);
    }

    public Task SetKeysAsync(string keys, bool isDown, CancellationToken cancellationToken)
    {
        int[] codes = ParseKeys(keys);
        return SendAsync(() =>
        {
            foreach (int code in codes) _keyboard.Change(Keyboard.CallsDevice, code, isDown ? 1 : 0);
        }, cancellationToken);
    }

    public Task MovePointerAsync(double x, double y, CancellationToken cancellationToken)
    {
        if (x is not (>= 0 and <= 1) || y is not (>= 0 and <= 1)) throw Refuse("The position goes from 0 to 1.");
        return SendAsync(() => _events.Send(new InputEvent(Keyboard.CallsDevice, Pointer: new PointerEvent(x, y))), cancellationToken);
    }

    public Task ClickAsync(PointerButton button, CancellationToken cancellationToken) =>
        SendAsync(() =>
        {
            _events.Send(new InputEvent(Keyboard.CallsDevice, Button: new ButtonEvent(button, IsDown: true)));
            _events.Send(new InputEvent(Keyboard.CallsDevice, Button: new ButtonEvent(button, IsDown: false)));
        }, cancellationToken);

    public Task SetButtonAsync(PointerButton button, bool isDown, CancellationToken cancellationToken) =>
        SendAsync(() => _events.Send(new InputEvent(Keyboard.CallsDevice, Button: new ButtonEvent(button, isDown))), cancellationToken);

    public Task ScrollAsync(double x, double y, CancellationToken cancellationToken)
    {
        if (x is not (>= -MaxScroll and <= MaxScroll) || y is not (>= -MaxScroll and <= MaxScroll)) throw Refuse($"A wheel turns by at most {MaxScroll} steps.");
        return SendAsync(() => _events.Send(new InputEvent(Keyboard.CallsDevice, Scroll: new ScrollEvent(x, y))), cancellationToken);
    }

    private static int[] ParseKeys(string keys)
    {
        if (keys.Length > MaxKeysLength) throw Refuse($"The keys have {keys.Length} characters. At most {MaxKeysLength} are possible.");
        string[] names = keys.Split('+', StringSplitOptions.TrimEntries);
        int[] codes = new int[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            if (!KeyMap.TryFindKey(names[i], out codes[i])) throw Refuse($"Key {i + 1} of {names.Length} is not known. The names are those of {nameof(KeyNames)}, with a plus between them.");
        }

        return codes;
    }

    /// <summary>
    /// Presses keys and releases them, the last one first. There is no <c>await</c> in it, so nothing can end a call while one of its keys is down. A key that <see cref="SetKeysAsync"/> holds
    /// stays down.
    /// </summary>
    private void Press(ReadOnlySpan<int> codes)
    {
        Span<int> pressed = stackalloc int[codes.Length];
        int count = 0;
        foreach (int code in codes)
        {
            if (_keyboard.IsDown(Keyboard.CallsDevice, code)) continue;
            _keyboard.Change(Keyboard.CallsDevice, code, 1);
            pressed[count++] = code;
        }
        while (count > 0) _keyboard.Change(Keyboard.CallsDevice, pressed[--count], 0);
    }

    private Task SendAsync(Action send, CancellationToken cancellationToken) =>
        RunCallAsync(async () =>
        {
            await _events.WaitForRoomAsync(cancellationToken);
            send();
        }, cancellationToken);

    private async Task RunCallAsync(Func<Task> call, CancellationToken cancellationToken)
    {
        await _calls.WaitAsync(cancellationToken);
        try
        {
            await call();
        }
        finally
        {
            _calls.Release();
        }
    }

    private void EndMachine(string how, Func<CancellationToken, Task> ask)
    {
        if (_isMachineEnding) return;
        _isMachineEnding = true;
        _context.RunInBackground(async stopping =>
        {
            try
            {
                _context.Log.Info($"Somebody asks the machine to {how}.");
                await ask(stopping);
            }
            catch (JsonRpcException exception)
            {
                // The next press tries it again.
                _isMachineEnding = false;
                if (!stopping.IsCancellationRequested) _context.Log.Error($"The machine does not {how}: {exception.Message}");
            }
        });
    }

    private static JsonRpcException Refuse(string message) => new(JsonRpcErrorCodes.InvalidParams, message);
}
