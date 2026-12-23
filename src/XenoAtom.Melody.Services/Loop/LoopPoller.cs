// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Services;

/// <summary>How a <see cref="ServiceLoop"/> sleeps. Only the loop uses it, except <see cref="Wake"/>.</summary>
internal abstract class LoopPoller : IDisposable
{
    private long _wakeCount;

    internal long WakeCount => Interlocked.Read(ref _wakeCount);

    /// <summary>Sleeps until something happens, <see cref="Wake"/> is called, or the time is over.</summary>
    /// <returns>The number of events for <see cref="Dispatch"/>.</returns>
    internal abstract int Wait(TimeSpan timeout);

    /// <summary>Tells one event to the code that waits for it.</summary>
    internal virtual void Dispatch(int index)
    {
    }

    internal void Wake()
    {
        Interlocked.Increment(ref _wakeCount);
        WakeCore();
    }

    protected abstract void WakeCore();

    public abstract void Dispose();
}

/// <summary>Sleeps without descriptors. For tests on other systems than Linux.</summary>
internal sealed class SemaphorePoller : LoopPoller
{
    private readonly SemaphoreSlim _semaphore = new(0);

    internal override int Wait(TimeSpan timeout)
    {
        // It counts in milliseconds. A timer must not fire too early, so the time is rounded up.
        int milliseconds = timeout == Timeout.InfiniteTimeSpan ? Timeout.Infinite : (int)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue);
        _semaphore.Wait(milliseconds);
        return 0;
    }

    protected override void WakeCore() => _semaphore.Release();

    // It has no wait handle, so there is nothing to dispose. Another thread can still wake the loop that ends.
    public override void Dispose()
    {
    }
}

/// <summary>Sleeps with <c>epoll</c>. Another thread wakes it through an <c>eventfd</c>.</summary>
internal sealed class EpollPoller : LoopPoller
{
    private const ulong WakeId = 0;

    // The kernel writes into it while the loop sleeps, so the garbage collector must not have to work around it.
    private EpollEvent[] _events = GC.AllocateArray<EpollEvent>(64, pinned: true);
    private bool _isFull;
    private readonly Dictionary<ulong, LoopWatch> _watches = [];
    private readonly OwnedFd _epoll;
    private readonly OwnedFd _wake;
    private ulong _lastId = WakeId;

    internal EpollPoller()
    {
        _epoll = Epoll.Create().ThrowIfError("epoll_create1");
        try
        {
            _wake = EventFd.Create(0, EventFdFlags.CloExec | EventFdFlags.NonBlocking).ThrowIfError("eventfd2");
            using FdLease epoll = _epoll.Borrow();
            using FdLease wake = _wake.Borrow();
            Epoll.Add(epoll.Fd, wake.Fd, EpollEvents.In, WakeId).ThrowIfError("epoll_ctl");
        }
        catch
        {
            _wake?.Dispose();
            _epoll.Dispose();
            throw;
        }
    }

    internal override int Wait(TimeSpan timeout)
    {
        // What does not fit comes in a later turn. A client with very many connections could make all others wait for that again and again.
        if (_isFull) _events = GC.AllocateArray<EpollEvent>(_events.Length * 2, pinned: true);

        // Only the loop closes the descriptor, so it needs no lease here.
        LinuxResult<int> result = Epoll.Wait(new BorrowedFd(_epoll.DangerousGetRawFd()), _events, timeout == Timeout.InfiniteTimeSpan ? null : KernelTimespec.FromTimeSpan(timeout));
        int count = result.IsError && result.Error == LinuxError.Interrupted ? 0 : result.ThrowIfError("epoll_pwait2");
        _isFull = count == _events.Length;
        return count;
    }

    internal override void Dispatch(int index)
    {
        EpollEvent happened = _events[index];
        if (happened.Data == WakeId)
        {
            _ = EventFd.Read(new BorrowedFd(_wake.DangerousGetRawFd()));
        }
        else if (_watches.TryGetValue(happened.Data, out LoopWatch? watch))
        {
            // Without this check, a watch that an earlier event of the same wait has disposed would get it.
            watch.OnEvents(happened.Events);
        }
    }

    internal ulong Add(LoopWatch watch)
    {
        _watches.Add(++_lastId, watch);
        return _lastId;
    }

    internal void Remove(ulong id) => _watches.Remove(id);

    /// <summary>Changes what the kernel reports for a descriptor. Without events, it reports nothing, not even its end.</summary>
    internal void Change(ulong id, BorrowedFd descriptor, EpollEvents before, EpollEvents after)
    {
        EpollControlOp operation = before == EpollEvents.None ? EpollControlOp.Add : after == EpollEvents.None ? EpollControlOp.Delete : EpollControlOp.Modify;
        Epoll.Control(new BorrowedFd(_epoll.DangerousGetRawFd()), operation, descriptor, new EpollEvent(after, id)).ThrowIfError("epoll_ctl");
    }

    protected override void WakeCore()
    {
        // The loop can end at this moment. The lease keeps the number of the descriptor from being used for another one.
        if (!_wake.TryBorrow(out FdLease wake)) return;
        using (wake) EventFd.Write(wake.Fd);
    }

    public override void Dispose()
    {
        foreach (LoopWatch watch in _watches.Values.ToArray()) watch.Dispose();
        _wake.Dispose();
        _epoll.Dispose();
    }
}
