// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.Services;

/// <summary>
/// A state that others watch, for a method of a contract such as <c>WatchStateAsync</c>. Each of them gets the state now, then the new state after a change.
/// </summary>
/// <typeparam name="T">The type of the state. It should not change itself: a record, for example.</typeparam>
/// <param name="value">The first state.</param>
/// <remarks>All members can be used from any thread.</remarks>
public sealed class Watched<T>(T value)
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _changed;
    private T _value = value;
    private long _version;

    /// <summary>Gets or sets the state. Setting a state that is equal to the current one does nothing.</summary>
    public T Value
    {
        get
        {
            lock (_gate) return _value;
        }
        set
        {
            TaskCompletionSource? changed;
            lock (_gate)
            {
                if (EqualityComparer<T>.Default.Equals(_value, value)) return;
                _value = value;
                _version++;
                changed = _changed;
                _changed = null;
            }
            changed?.SetResult();
        }
    }

    /// <summary>
    /// Gives the state now, then the new one after each change. When a change comes before the reader asks again, the reader gets only the latest state. So a slow reader
    /// never holds anything up, and never sees an old state.
    /// </summary>
    /// <param name="cancellationToken">Ends the stream with an <see cref="OperationCanceledException"/>. Without it, the stream has no end.</param>
    /// <returns>The states.</returns>
    public async IAsyncEnumerable<T> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        long seen = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            T value;
            Task? changed = null;
            lock (_gate)
            {
                value = _value;
                if (seen == _version) changed = (_changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                seen = _version;
            }

            // Without ConfigureAwait(false): in a service, the reader goes on where it waits, on the loop.
            if (changed is null) yield return value;
            else await changed.WaitAsync(cancellationToken);
        }
    }
}
