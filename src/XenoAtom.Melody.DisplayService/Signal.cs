// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DisplayService;

/// <summary>Wakes one waiter. Several signals before it waits count as one.</summary>
internal sealed class Signal
{
    private TaskCompletionSource? _waiter;
    private bool _isSet;

    internal void Set()
    {
        _isSet = true;
        _waiter?.TrySetResult();
    }

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (!_isSet)
        {
            _waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _waiter.Task.WaitAsync(cancellationToken);
            _waiter = null;
        }
        _isSet = false;
    }
}
