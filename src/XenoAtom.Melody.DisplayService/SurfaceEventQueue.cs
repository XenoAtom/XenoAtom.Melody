// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.DisplayService;

/// <summary>The events of a surface that its app has not read yet. An app that is slow only loses positions of the pointer that are old.</summary>
internal sealed class SurfaceEventQueue
{
    /// <summary>With more events, the app does not read them at all.</summary>
    internal const int Limit = 1000;

    private readonly Queue<Item> _items = [];
    private Item? _last;
    private TaskCompletionSource? _added;
    private bool _hasReader;

    /// <summary>Adds an event.</summary>
    /// <returns><see langword="false"/> if too many wait.</returns>
    internal bool TryAdd(SurfaceEvent added)
    {
        if (_last is not null && Merge(_last.Event, added) is { } merged)
        {
            _last.Event = merged;
            return true;
        }

        if (_items.Count >= Limit) return false;
        _items.Enqueue(_last = new Item { Event = added });
        _added?.TrySetResult();
        return true;
    }

    /// <summary>Gives the events, and waits for the next ones.</summary>
    internal async IAsyncEnumerable<SurfaceEvent> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_hasReader) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The events of a surface have one reader.");
        _hasReader = true;
        try
        {
            while (true)
            {
                while (_items.TryDequeue(out Item? item))
                {
                    if (item == _last) _last = null;
                    yield return item.Event;
                }
                _added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _added.Task.WaitAsync(cancellationToken);
                _added = null;
            }
        }
        finally
        {
            _hasReader = false;
        }
    }

    private static SurfaceEvent? Merge(SurfaceEvent last, SurfaceEvent added) => (last, added) switch
    {
        ({ Pointer: not null }, { Pointer: not null }) => added with { IsFromProgram = last.IsFromProgram || added.IsFromProgram },
        ({ Resized: not null }, { Resized: not null }) => added,
        ({ Scroll: { } one }, { Scroll: { } two }) => new SurfaceEvent(Scroll: new ScrollEvent(one.X + two.X, one.Y + two.Y), IsFromProgram: last.IsFromProgram || added.IsFromProgram),
        _ => null,
    };

    private sealed class Item
    {
        internal required SurfaceEvent Event { get; set; }
    }
}
