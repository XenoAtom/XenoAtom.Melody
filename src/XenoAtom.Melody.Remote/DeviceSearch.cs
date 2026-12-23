// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;

namespace XenoAtom.Melody.Remote;

/// <summary>
/// Looks for one machine in the local network while nobody reaches it at its last address, because a router can give it another one. All connections of a <see cref="DeviceLink"/> share it, and each
/// one tries what it has found.
/// </summary>
/// <param name="finder">Finds the machines.</param>
/// <param name="machineKey">The key of the one that is looked for. Everybody can say to have it, so each address is only a proposal.</param>
internal sealed class DeviceSearch(DeviceFinder finder, string machineKey) : IDisposable
{
    /// <summary>
    /// How many of the addresses in one answer of the network are tried at most. A <see cref="DeviceLink"/> has time for them before the usual deadline of a call. Somebody who invents more could keep
    /// the PC from finding the machine, but not make it believe another one.
    /// </summary>
    internal const int MaxEndPoints = 64;

    /// <summary>A machine that is there has answered after this time, also when a packet was lost.</summary>
    private static readonly TimeSpan s_timeForAnswer = TimeSpan.FromSeconds(3);

    /// <summary>It ends when no connection has asked for it in this time.</summary>
    private static readonly TimeSpan s_maxPause = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private Result _result = new([], canFindMore: true);
    private CancellationTokenSource? _running;
    private bool _isDisposed;

    /// <summary>What was found until now.</summary>
    internal sealed class Result(IPEndPoint[] endPoints, bool canFindMore)
    {
        private readonly TaskCompletionSource _replaced = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets where the machine can be.</summary>
        internal IPEndPoint[] EndPoints => endPoints;

        /// <summary>Gets whether the first answer of the machine can still come. If not, what somebody else has said at its last address is final.</summary>
        internal bool CanFindMore => canFindMore;

        /// <summary>Gets a task that ends when there is another result.</summary>
        internal Task Replaced => _replaced.Task;

        internal void SetReplaced() => _replaced.TrySetResult();
    }

    /// <summary>Gets what was found until now.</summary>
    internal Result Current
    {
        get
        {
            lock (_gate) return _result;
        }
    }

    /// <summary>Begins to look, or goes on with it. A connection calls it each time it needs another address.</summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_isDisposed) return;
            if (_running is null)
            {
                var running = _running = new CancellationTokenSource();
                Replace([], canFindMore: true);
                _ = Task.Run(() => RunAsync(running));
            }
            _running.CancelAfter(s_maxPause);
        }
    }

    /// <summary>Forgets everything, because the machine was reached. The connections that still look for it learn that the search has ended.</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            Stop();
            Result before = _result;
            _result = new Result([], canFindMore: true);
            before.SetReplaced();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
            Stop();
        }
    }

    private async Task RunAsync(CancellationTokenSource running)
    {
        CancellationToken cancellationToken = running.Token;
        await using var timer = new Timer(_ => Change(running, canFindMore: false), null, s_timeForAnswer, Timeout.InfiniteTimeSpan);
        try
        {
            while (true)
            {
                await foreach (FoundDevice[] devices in finder.WatchAsync(cancellationToken).ConfigureAwait(false)) Change(running, GetEndPoints(devices));

                // This PC has no network now.
                Change(running, canFindMore: false);
                await Task.Delay(s_retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Nobody needs it any more, or the machine was reached.
        }
        finally
        {
            lock (_gate)
            {
                if (_running == running) _running = null;
            }
            running.Dispose();
        }
    }

    /// <summary>Takes the first address of each one that says to have the key, then the second one of each. So a liar with many addresses does not come before the machine with all of them.</summary>
    private IPEndPoint[] GetEndPoints(FoundDevice[] devices)
    {
        FoundDevice[] possible = [.. devices.Where(device => device.Key == machineKey)];
        int count = possible.Length == 0 ? 0 : possible.Max(static device => device.EndPoints.Count);
        return [.. Enumerable.Range(0, count).SelectMany(index => possible.Where(device => device.EndPoints.Count > index).Select(device => device.EndPoints[index])).Distinct().Take(MaxEndPoints)];
    }

    /// <summary>Changes the result, unless the search was ended meanwhile.</summary>
    private void Change(CancellationTokenSource running, IPEndPoint[]? endPoints = null, bool? canFindMore = null)
    {
        lock (_gate)
        {
            if (_running == running) Replace(endPoints ?? _result.EndPoints, canFindMore ?? _result.CanFindMore);
        }
    }

    private void Replace(IPEndPoint[] endPoints, bool canFindMore)
    {
        Result before = _result;
        if (before.CanFindMore == canFindMore && before.EndPoints.AsSpan().SequenceEqual(endPoints)) return;
        _result = new Result(endPoints, canFindMore);
        before.SetReplaced();
    }

    private void Stop()
    {
        _running?.Cancel();
        _running = null;
    }
}
