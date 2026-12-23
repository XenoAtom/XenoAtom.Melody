// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>Reads the events of the service as the display does.</summary>
internal sealed class EventReader : IAsyncDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly IAsyncEnumerator<InputEvent> _events;
    private Task<bool> _next;

    private EventReader(IInput input)
    {
        _events = input.ReadEventsAsync().GetAsyncEnumerator();
        _next = _events.MoveNextAsync().AsTask();
    }

    /// <summary>Begins to read. Everything that happens after this is in the stream.</summary>
    internal static async Task<EventReader> OpenAsync(IInput input)
    {
        var reader = new EventReader(input);

        // The service handles the calls of one connection in their order, so it has begun the stream before it answers.
        await input.ListDevicesAsync().WaitAsync(Timeout);
        return reader;
    }

    internal async Task<InputEvent> NextAsync()
    {
        Assert.IsTrue(await _next.WaitAsync(Timeout));
        InputEvent value = _events.Current;
        _next = _events.MoveNextAsync().AsTask();
        return value;
    }

    internal async Task<InputEvent[]> NextAsync(int count)
    {
        var events = new InputEvent[count];
        for (int i = 0; i < count; i++) events[i] = await NextAsync();
        return events;
    }

    /// <summary>Reads until all keys that went down are up again, and returns the text that was typed.</summary>
    internal async Task<string> ReadTextAsync(int length)
    {
        var text = new System.Text.StringBuilder();
        var down = new HashSet<(int, int)>();
        while (text.Length < length || down.Count > 0)
        {
            KeyEvent key = (await NextAsync()) is { Key: { } value } input ? Track(input.Device, value) : throw new AssertFailedException("Only keys are expected.");
            text.Append(key.Text);
        }

        return text.ToString();

        KeyEvent Track(int device, KeyEvent key)
        {
            Assert.IsTrue(key.IsDown ? down.Add((device, key.Code)) : down.Remove((device, key.Code)));
            return key;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // An enumerator cannot be disposed while it waits, except one of a connection that has ended. The end of the client stops the stream.
        if (_next.IsCompleted) await _events.DisposeAsync();
    }
}
