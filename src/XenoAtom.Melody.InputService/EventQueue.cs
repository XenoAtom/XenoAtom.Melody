// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.InputService;

/// <summary>The events that wait for one reader.</summary>
internal sealed class EventQueue
{
    /// <summary>How many events can wait. With one more, the stream of the reader ends.</summary>
    internal const int MaxWaiting = 1000;

    private readonly Queue<InputEvent> _waiting = [];

    /// <summary>The newest event, which is not in the queue: the next movement can still become a part of it.</summary>
    private InputEvent? _last;

    private TaskCompletionSource? _arrived;
    private bool _isTooSlow;

    internal int Count => _waiting.Count + (_last is null ? 0 : 1);

    /// <returns><see langword="false"/> when too many events wait. The reader then gets none of them, but the error.</returns>
    internal bool TryAdd(InputEvent value)
    {
        if (_last is not null && Merge(_last, value) is { } merged)
        {
            _last = merged;
            return true;
        }

        if (Count == MaxWaiting)
        {
            _isTooSlow = true;
            _waiting.Clear();
            _last = null;
        }
        else
        {
            if (_last is not null) _waiting.Enqueue(_last);
            _last = value;
        }

        _arrived?.SetResult();
        _arrived = null;
        return !_isTooSlow;
    }

    /// <summary>Takes the oldest event.</summary>
    /// <exception cref="JsonRpcException">The reader was too slow.</exception>
    internal bool TryTake([NotNullWhen(true)] out InputEvent? value)
    {
        if (_isTooSlow) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The reader is too slow: more than {MaxWaiting} events wait for it. It has missed some, and can begin again.");
        if (_waiting.TryDequeue(out value)) return true;
        (value, _last) = (_last, null);
        return value is not null;
    }

    /// <summary>Waits for the next event, or for the error. Only when there is none.</summary>
    internal Task WaitAsync(CancellationToken cancellationToken) =>
        (_arrived ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(cancellationToken);

    /// <summary>Makes one movement of two that follow each other, or returns <see langword="null"/>. Nothing is merged over a key or a button, because it belongs to a place.</summary>
    private static InputEvent? Merge(InputEvent last, InputEvent next)
    {
        if (last.Device != next.Device) return null;
        if (last.Pointer is not null && next.Pointer is not null) return next;
        return last.Moved is { } first && next.Moved is { } second ? new InputEvent(next.Device, Moved: new PointerMovement(first.X + second.X, first.Y + second.Y)) : null;
    }
}
