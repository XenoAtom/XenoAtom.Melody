// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The local network of this PC, in which only the test speaks. Without one, a test has no network.</summary>
internal sealed class TestNetwork : IDisposable
{
    private readonly Lock _gate = new();
    private FoundDevice[]? _devices;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _watchCount;

    /// <summary>Connects this PC with the network. Nobody has said something yet.</summary>
    internal TestNetwork() => DeviceFinder.Default = new DeviceFinder(WatchAsync);

    /// <summary>Gets a task that ends when somebody looks for a machine.</summary>
    internal TaskCompletionSource IsAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets how many searches have begun.</summary>
    internal int WatchCount => Volatile.Read(ref _watchCount);

    /// <summary>Gets a task that ends when the first search has released its iterator.</summary>
    internal TaskCompletionSource IsStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Has all machines of the network speak.</summary>
    internal void Say(params FoundDevice[] devices)
    {
        lock (_gate)
        {
            _devices = devices;
            _changed.SetResult();
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Dispose() => Leave();

    /// <summary>This PC has no network any more.</summary>
    internal static void Leave() => DeviceFinder.Default = new DeviceFinder(static _ => AsyncEnumerable.Empty<FoundDevice[]>());

    private async IAsyncEnumerable<FoundDevice[]> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _watchCount);
        try
        {
            IsAsked.TrySetResult();
            while (true)
            {
                FoundDevice[]? devices;
                Task changed;
                lock (_gate) (devices, changed) = (_devices, _changed.Task);
                if (devices is not null) yield return devices;
                await changed.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            IsStopped.TrySetResult();
        }
    }
}
