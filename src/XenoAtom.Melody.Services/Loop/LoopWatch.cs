// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Threading.Tasks.Sources;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Waits on a <see cref="ServiceLoop"/> until a descriptor can be read or written. See <see cref="ServiceLoop.Watch"/>.
/// </summary>
/// <remarks>All members can only be used on the loop, except <see cref="Dispose"/>.</remarks>
public sealed class LoopWatch : IDisposable
{
    private readonly ServiceLoop _loop;
    private readonly EpollPoller _poller;
    private readonly FdPin _descriptor;
    private readonly ulong _id;
    private readonly Waiter _reader;
    private readonly Waiter _writer;
    private bool _isDisposed;

    /// <summary>What the kernel reports at the moment.</summary>
    private EpollEvents _events;

    internal LoopWatch(ServiceLoop loop, EpollPoller poller, OwnedFd descriptor)
    {
        _loop = loop;
        _poller = poller;
        VerifyLoop();
        _descriptor = descriptor.Pin();
        _reader = new Waiter(this);
        _writer = new Waiter(this);
        _id = poller.Add(this);
    }

    /// <summary>
    /// Waits until one of the events happens. When it is already there, for example because not everything was read, the task ends with the next turn of the loop.
    /// </summary>
    /// <param name="events">The events, for example <see cref="EpollEvents.In"/>. An error and the end of the other side also end the wait.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The events that happened. Await it once.</returns>
    /// <remarks>One wait with <see cref="EpollEvents.Out"/> and one without can be open at the same time.</remarks>
    /// <exception cref="ArgumentException"><paramref name="events"/> is <see cref="EpollEvents.None"/>.</exception>
    /// <exception cref="InvalidOperationException">The code does not run on the loop, or the same kind of wait is already open.</exception>
    /// <exception cref="ObjectDisposedException">The watch is disposed, before or during the wait.</exception>
    public ValueTask<EpollEvents> WaitAsync(EpollEvents events, CancellationToken cancellationToken = default)
    {
        if (events == EpollEvents.None) throw new ArgumentException("A wait needs an event.", nameof(events));
        VerifyLoop();
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<EpollEvents>(cancellationToken);

        Waiter waiter = (events & EpollEvents.Out) != 0 ? _writer : _reader;
        if (waiter.IsWaiting) throw new InvalidOperationException("The previous wait has not ended.");

        // What was reported before stays, so that a socket that is read again and again needs no system call for it.
        SetEvents(_events | events);
        return waiter.Begin(events, cancellationToken);
    }

    /// <summary>Stops to watch. A wait that is open fails with <see cref="ObjectDisposedException"/>. Any thread can call it.</summary>
    public void Dispose()
    {
        if (!_loop.IsCurrent)
        {
            // When the loop has ended, it has disposed all watches.
            _loop.TryPost(static state => ((LoopWatch)state!).Dispose(), this);
            return;
        }

        if (_isDisposed) return;
        _isDisposed = true;
        SetEvents(EpollEvents.None);
        _poller.Remove(_id);
        _descriptor.Dispose();
        _reader.Fail(new ObjectDisposedException(nameof(LoopWatch)));
        _writer.Fail(new ObjectDisposedException(nameof(LoopWatch)));
    }

    internal void OnEvents(EpollEvents events)
    {
        bool isClaimed = _reader.TryEnd(events);
        if (!_isDisposed) isClaimed |= _writer.TryEnd(events);

        // The kernel reports it again and again until somebody reads or writes. When nobody waits for it, it stops.
        if (!isClaimed && !_isDisposed) SetEvents(_reader.Events | _writer.Events);
    }

    private void SetEvents(EpollEvents events)
    {
        if (events == _events) return;
        _poller.Change(_id, _descriptor.Fd, _events, events);
        _events = events;
    }

    private void VerifyLoop()
    {
        if (!_loop.IsCurrent) throw new InvalidOperationException($"A watch can only be used on its loop '{_loop.Name}'.");
    }

    /// <summary>One wait at a time. Its task needs no memory.</summary>
    private sealed class Waiter(LoopWatch watch) : IValueTaskSource<EpollEvents>
    {
        // The loop goes on with the code that waits inside of OnEvents, when that code uses ConfigureAwait(false).
        private ManualResetValueTaskSourceCore<EpollEvents> _source;
        private CancellationToken _cancellationToken;
        private CancellationTokenRegistration _registration;

        /// <summary>The events of the open wait.</summary>
        internal EpollEvents Events { get; private set; }

        internal bool IsWaiting => Events != EpollEvents.None;

        internal ValueTask<EpollEvents> Begin(EpollEvents events, CancellationToken cancellationToken)
        {
            _source.Reset();
            Events = events;
            _cancellationToken = cancellationToken;
            short version = _source.Version;
            if (cancellationToken.CanBeCanceled)
            {
                _registration = cancellationToken.UnsafeRegister(static state =>
                {
                    var (waiter, version) = ((Waiter, short))state!;
                    waiter.OnCanceled(version);
                }, (this, version));
            }
            return new ValueTask<EpollEvents>(this, version);
        }

        internal bool TryEnd(EpollEvents events)
        {
            if (!IsWaiting || (events & (Events | EpollEvents.Err | EpollEvents.Hup)) == 0) return false;
            End();
            _source.SetResult(events);
            return true;
        }

        internal void Fail(Exception exception)
        {
            if (!IsWaiting) return;
            End();
            _source.SetException(exception);
        }

        /// <summary>From any thread, and possibly for a wait that has ended meanwhile.</summary>
        private void OnCanceled(short version)
        {
            watch._loop.TryPost(static state =>
            {
                var (waiter, version) = ((Waiter, short))state!;
                if (waiter._source.Version == version) waiter.Fail(new OperationCanceledException(waiter._cancellationToken));
            }, (this, version));
        }

        private void End()
        {
            Events = EpollEvents.None;
            _registration.Unregister();
            _registration = default;
        }

        EpollEvents IValueTaskSource<EpollEvents>.GetResult(short token) => _source.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<EpollEvents>.GetStatus(short token) => _source.GetStatus(token);

        void IValueTaskSource<EpollEvents>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);
    }
}
