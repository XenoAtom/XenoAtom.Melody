// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The free places for virtual machines. A long test gets one before all others: otherwise the run would end with a few long tests, and most places empty.
/// </summary>
/// <param name="count">The number of machines that can run at the same time.</param>
internal sealed class VmSlots(int count)
{
    private readonly Lock _lock = new();
    private readonly Queue<TaskCompletionSource> _longTests = [];
    private readonly Queue<TaskCompletionSource> _otherTests = [];
    private int _free = count;

    /// <summary>
    /// Waits for a place, which <see cref="Release"/> gives back.
    /// </summary>
    public async Task WaitAsync(bool isLongTest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_free > 0)
            {
                _free--;
                return;
            }

            (isLongTest ? _longTests : _otherTests).Enqueue(turn);
        }

        await using var registration = cancellationToken.Register(() => turn.TrySetCanceled(cancellationToken));
        await turn.Task;
    }

    /// <summary>
    /// Gives a place to the next test.
    /// </summary>
    public void Release()
    {
        lock (_lock)
        {
            while (_longTests.TryDequeue(out var turn) || _otherTests.TryDequeue(out turn))
            {
                // Not when its wait was canceled.
                if (turn.TrySetResult()) return;
            }

            _free++;
        }
    }
}
