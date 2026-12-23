// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.InputService;

/// <summary>Gives each event to all readers, in the same order. Everything runs on the loop of the service.</summary>
internal sealed class EventStream
{
    /// <summary>The calls for the PC wait when so many events wait. The rest is for the person at the machine, so a long text never ends a stream.</summary>
    internal const int MaxWaitingForCalls = EventQueue.MaxWaiting / 2;

    /// <summary>One is the display. Each one can hold <see cref="EventQueue.MaxWaiting"/> events in memory.</summary>
    internal const int MaxReaders = 8;

    private readonly List<EventQueue> _readers = [];
    private TaskCompletionSource? _hasRoom;

    internal void Send(InputEvent value)
    {
        // A reader that is too slow leaves the list.
        for (int i = _readers.Count - 1; i >= 0; i--)
        {
            if (!_readers[i].TryAdd(value)) _readers.RemoveAt(i);
        }

        TellRoom();
    }

    /// <summary>Gives the events from now on.</summary>
    /// <exception cref="JsonRpcException">There are too many readers, or this one is too slow.</exception>
    internal async IAsyncEnumerable<InputEvent> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        EventQueue reader = AddReader();
        try
        {
            while (true)
            {
                while (reader.TryTake(out InputEvent? value))
                {
                    TellRoom();
                    yield return value;
                }

                await reader.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            _readers.Remove(reader);
            TellRoom();
        }
    }

    /// <summary>Adds a reader, which gets the events from now on.</summary>
    /// <exception cref="JsonRpcException">There are too many.</exception>
    internal EventQueue AddReader()
    {
        if (_readers.Count == MaxReaders) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, "Too many programs read the events.");
        var reader = new EventQueue();
        _readers.Add(reader);
        return reader;
    }

    /// <summary>Waits until no reader has <see cref="MaxWaitingForCalls"/> events or more in front of it.</summary>
    internal async Task WaitForRoomAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (!HasRoom)
        {
            _hasRoom ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _hasRoom.Task.WaitAsync(cancellationToken);
        }
    }

    private bool HasRoom => !_readers.Exists(static reader => reader.Count >= MaxWaitingForCalls);

    private void TellRoom()
    {
        if (_hasRoom is null || !HasRoom) return;
        _hasRoom.SetResult();
        _hasRoom = null;
    }
}
