// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The thread of a service. It reads the connections, runs the methods, and fires the timers, one after the other. So between two <c>await</c> nothing else of the service runs,
/// and most services need no lock.
/// </summary>
/// <remarks>
/// <para>Code that takes long, such as a computation or synchronous access to files, blocks everything else on the loop. Give it to <see cref="Task.Run(Action)"/>: the code after its <c>await</c> is on the loop again.</para>
/// <para><see cref="SynchronizationContext.Current"/> is the loop on its thread. After its end, what is posted is dropped.</para>
/// </remarks>
public sealed partial class ServiceLoop : SynchronizationContext
{
    /// <summary>After so many callbacks, the timers and the descriptors get their turn.</summary>
    private const int MaxCallbacksPerTurn = 256;

    private static readonly long s_blockedLimit = Stopwatch.Frequency / 10;

    [ThreadStatic]
    private static ServiceLoop? t_current;

    // It protects what other threads use too: _posted, the timers, _isWaiting and _hasEnded.
    private readonly Lock _gate = new();
    private readonly LoopPoller _poller;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Queue<Callback> _posted = new();
    private bool _isWaiting;
    private bool _hasEnded;

    // Only the loop uses these.
    private Queue<Callback> _running = new();
    private ExecutionContext? _context;
    private volatile bool _isStopping;
    private int _eventIndex;
    private long _sliceStart;
    private string? _method;
    private byte[]? _buffer;

    // Whose packets the callback that runs has read, and since when. And the shares whose connections wait for a later turn.
    private LoopShare? _share;
    private long _shareStart;
    private readonly Queue<LoopShare> _waitingShares = new();
    private bool _hasOpenGroup;

    private ServiceLoop(string name, LoopPoller poller)
    {
        Name = name;
        Time = new LoopTime(this);
        _poller = poller;
    }

    private readonly record struct Callback(SendOrPostCallback Method, object? State, bool RunsAtEnd);

    /// <summary>Gets the name of the loop and of its thread.</summary>
    public string Name { get; }

    /// <summary>Gets a clock whose timers fire on the loop. Give it to everything that waits for a time, such as <see cref="Task.Delay(TimeSpan, TimeProvider)"/>.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets whether the calling code runs on the loop.</summary>
    public bool IsCurrent => t_current == this;

    /// <summary>Gets a task that ends with the loop.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Gets whether the loop has ended. A callback that <see cref="TryPost"/> also runs at the end uses it, and the code after a <see cref="TryPost"/> that has returned <see langword="false"/>.</summary>
    internal bool HasEnded => _hasEnded;

    /// <summary>Gets the loop of this thread, or <see langword="null"/>.</summary>
    internal static ServiceLoop? OfThread => t_current;

    /// <summary>Gets the number of the turn. In each one, the loop runs what was posted, the timers and what the descriptors report, and then sleeps if nothing waits. On the loop.</summary>
    internal long Turn { get; private set; }

    /// <summary>
    /// Gets whether callbacks still wait that were posted before those of this turn began. Most are the rest of a call, after an <c>await</c>. A client that calls faster than they run would let the calls of all others
    /// wait behind them, so little is read until then. On the loop.
    /// </summary>
    internal bool IsBehind => _running.Count > 0;

    /// <summary>Gets how often another thread had to wake the loop.</summary>
    internal long WakeCount => _poller.WakeCount;

    /// <summary>
    /// Gets or sets what is told about an exception that nobody has caught, for example of an <c>async void</c> method. The loop then goes on. Without it, the exception ends the process,
    /// as on every thread. Set it before the first callback.
    /// </summary>
    internal Action<Exception>? OnFailure { get; set; }

    /// <summary>Gets or sets what is told when something has blocked the loop for 100 ms or more: how long, and the method if <see cref="LoopMethods"/> knows it.</summary>
    internal Action<TimeSpan, string?>? OnBlocked { get; set; }

    /// <summary>Starts a loop on a thread of its own. The thread does not keep the process alive.</summary>
    /// <param name="name">The name of the thread.</param>
    /// <returns>The loop. End it with <see cref="Stop"/>.</returns>
    /// <exception cref="LinuxException">The kernel gives no more descriptors.</exception>
    public static ServiceLoop Start(string name) => Start(name, initialize: null);

    /// <summary>Starts a loop as <see cref="Start(string)"/> does.</summary>
    /// <param name="name">The name of the thread.</param>
    /// <param name="initialize">Runs first on the thread. The value that it gives to an <see cref="AsyncLocal{T}"/> is there in all callbacks, and in the work that they start on other threads.</param>
    /// <returns>The loop. End it with <see cref="Stop"/>.</returns>
    /// <exception cref="LinuxException">The kernel gives no more descriptors.</exception>
    internal static ServiceLoop Start(string name, Action? initialize)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var loop = new ServiceLoop(name, LinuxRuntimeInfo.IsSupportedLinuxTarget ? new EpollPoller() : new SemaphorePoller());

        // Never the main thread: with NativeAOT on musl, runtime async does not know there how much stack is left. And without the context of the caller.
        new Thread(() =>
        {
            initialize?.Invoke();
            loop.Run();
        }) { IsBackground = true, Name = name }.UnsafeStart();
        return loop;
    }

    /// <summary>Ends the loop after everything that was posted before. Any thread can call it, also more than once.</summary>
    public void Stop() => Post(static state => ((ServiceLoop)state!)._isStopping = true, this);

    /// <summary>Ends the loop after the callback that runs now, and drops the others.</summary>
    internal void Abort()
    {
        _isStopping = true;
        TryPost(static _ => { }, null);
    }

    /// <summary>Runs a callback on the loop, after those that were posted before.</summary>
    /// <param name="d">The callback.</param>
    /// <param name="state">Its argument.</param>
    public override void Post(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        TryPost(d, state);
    }

    /// <summary>Runs a callback as <see cref="Post"/> does.</summary>
    /// <param name="callback">The callback.</param>
    /// <param name="state">Its argument.</param>
    /// <param name="runsAtEnd">
    /// Whether it also runs when the loop ends before it comes to the callback. Somebody waits for it, or it closes something. Then <see cref="HasEnded"/> is <see langword="true"/>, and nothing can be watched anymore.
    /// </param>
    /// <returns><see langword="false"/> if the loop has ended. The callback never runs then.</returns>
    internal bool TryPost(SendOrPostCallback callback, object? state, bool runsAtEnd = false)
    {
        bool isWaiting;
        lock (_gate)
        {
            if (_hasEnded) return false;
            _posted.Enqueue(new Callback(callback, state, runsAtEnd));
            isWaiting = _isWaiting;
            _isWaiting = false;
        }
        if (isWaiting) _poller.Wake();
        return true;
    }

    /// <summary>Runs a callback on the loop and waits until it has ended. On the loop itself, it runs at once.</summary>
    /// <param name="d">The callback. Its exception comes to the caller.</param>
    /// <param name="state">Its argument.</param>
    /// <exception cref="InvalidOperationException">The loop has ended.</exception>
    public override void Send(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (IsCurrent)
        {
            d(state);
            return;
        }

        InvokeAsync(() =>
        {
            d(state);
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
    }

    /// <summary>Returns this loop: a copy would not be the same thread.</summary>
    /// <returns>This loop.</returns>
    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Starts an async method on the loop. What it does after an <c>await</c> is on the loop too.</summary>
    /// <param name="work">The method.</param>
    /// <returns>
    /// A task that ends as the one of the method. It fails with an <see cref="InvalidOperationException"/> when the loop ends before the method starts, and it never ends when the loop ends in the middle of the method.
    /// </returns>
    public Task InvokeAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isPosted = TryPost(_ =>
        {
            try
            {
                started.SetResult(HasEnded ? Task.FromException(CreateEnded()) : work());
            }
            catch (Exception exception)
            {
                started.SetException(exception);
            }
        }, null, runsAtEnd: true);
        return isPosted ? started.Task.Unwrap() : Task.FromException(CreateEnded());
    }

    /// <summary>
    /// Watches a descriptor, for example a socket or a device. Only on Linux.
    /// </summary>
    /// <param name="descriptor">The descriptor. It stays open until the watch is disposed.</param>
    /// <returns>The watch. It can only be used on the loop.</returns>
    /// <exception cref="PlatformNotSupportedException">This is not Linux.</exception>
    /// <exception cref="ObjectDisposedException">The descriptor is closed.</exception>
    public LoopWatch Watch(OwnedFd descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return _poller is EpollPoller poller ? new LoopWatch(this, poller, descriptor) : throw new PlatformNotSupportedException("A loop can only watch descriptors on Linux.");
    }

    /// <summary>Gets an awaitable whose code goes on on the loop. When the loop has ended, the <c>await</c> throws an <see cref="InvalidOperationException"/>.</summary>
    internal LoopSwitch SwitchAsync() => new(this);

    /// <summary>Gets a buffer for a packet. All connections of the loop share one, because each one only needs it while it reads. On the loop.</summary>
    internal byte[] RentBuffer(int size)
    {
        byte[]? buffer = _buffer;
        _buffer = null;
        return buffer is not null && buffer.Length >= size ? buffer : GC.AllocateUninitializedArray<byte>(size);
    }

    /// <summary>Gives a buffer back that nobody reads anymore. On the loop.</summary>
    internal void ReturnBuffer(byte[] buffer) => _buffer = buffer;

    /// <summary>Counts the callback that runs for a share, unless it already counts for another one, whose packet has caused all that it does.</summary>
    /// <returns>What the callback has used until now.</returns>
    internal long UseShare(LoopShare share)
    {
        if (_share is null)
        {
            _share = share;
            _shareStart = _sliceStart;
        }
        return Stopwatch.GetTimestamp() - _shareStart;
    }

    /// <summary>Goes on with the connections of a share in a later turn. Until then, the loop does not sleep.</summary>
    internal void AddWaiting(LoopShare share)
    {
        share.IsListed = true;
        _waitingShares.Enqueue(share);
    }

    /// <summary>Tells that code of another method runs from now on. See <see cref="LoopMethods"/>.</summary>
    internal static void OnMethodChanged(string? method)
    {
        if (t_current is not { } loop) return;
        loop.EndSlice();
        loop._method = method;
    }

    private void Run()
    {
        t_current = this;
        SetSynchronizationContext(this);
        _context = ExecutionContext.Capture();
        try
        {
            while (!_isStopping)
            {
                Turn++;
                _sliceStart = Stopwatch.GetTimestamp();
                RunPosted();
                RunTimers();
                if (_isStopping) break;

                int count = _poller.Wait(BeginWait());
                lock (_gate) _isWaiting = false;
                _sliceStart = Stopwatch.GetTimestamp();
                for (_eventIndex = 0; _eventIndex < count && !_isStopping; _eventIndex++)
                {
                    Run(static state => ((ServiceLoop)state!).DispatchEvent(), this);
                }
                RunWaiting();
            }
        }
        finally
        {
            lock (_gate)
            {
                // From here on, nobody can post anymore.
                _hasEnded = true;
                while (_timers.Count > 0) Remove(_timers[^1]);
            }
            _poller.Dispose();
            foreach (Callback callback in _running.Concat(_posted))
            {
                if (callback.RunsAtEnd) Run(callback.Method, callback.State);
            }
            _running.Clear();
            _posted.Clear();
            while (_waitingShares.TryDequeue(out LoopShare? share))
            {
                while (share.HasWaiting) ReadNext(share);
            }
            _ended.SetResult();
        }
    }

    private void RunPosted()
    {
        bool areFromEarlierTurns = true;
        for (int i = 0; i < MaxCallbacksPerTurn && !_isStopping; i++)
        {
            if (_running.Count == 0)
            {
                if (!TakePosted()) return;
                areFromEarlierTurns = false;
            }
            Callback callback = _running.Dequeue();
            Run(callback.Method, callback.State);
        }

        // All that ran were left over, so what was posted in the meantime can wait since an earlier turn too. See IsBehind.
        if (areFromEarlierTurns && _running.Count == 0) TakePosted();
    }

    /// <summary>Takes what was posted, when nothing is left to run.</summary>
    /// <returns><see langword="false"/> if nothing was posted.</returns>
    private bool TakePosted()
    {
        lock (_gate)
        {
            if (_posted.Count == 0) return false;
            (_posted, _running) = (_running, _posted);
            return true;
        }
    }

    private void DispatchEvent() => _poller.Dispatch(_eventIndex);

    /// <summary>
    /// Goes on with the callers that have used up their share, one after the other. When they have used the time of one share together, the next one is the first of the next turn. So a turn does not get longer
    /// with the number of callers that send too much.
    /// </summary>
    private void RunWaiting()
    {
        long start = _sliceStart;
        for (int count = _waitingShares.Count; count > 0 && !_isStopping; count--)
        {
            LoopShare share = _waitingShares.Peek();
            while (share.HasWaiting && share.HasRest() && !_isStopping) ReadNext(share);

            _waitingShares.Dequeue();
            if (share.HasWaiting) _waitingShares.Enqueue(share);
            else share.IsListed = false;
            if ((IsBehind && share.HasRead) || _sliceStart - start >= LoopShare.MaxTime) return;
        }
    }

    private void ReadNext(LoopShare share) => Run(static state => ((LoopShare)state!).ReadNext(), share);

    private void Run(SendOrPostCallback callback, object? state)
    {
        try
        {
            callback(state);
        }
        catch (Exception exception) when (OnFailure is not null)
        {
            OnFailure(exception);
        }
        if (JsonRpcGroup.IsOpen != _hasOpenGroup) OnGroupChanged();

        // As the thread pool: what the callback has changed on this thread must not reach the next one.
        EndSlice();
        _method = null;
        if (_share is not null)
        {
            _share.CountTime(_sliceStart - _shareStart);
            _share = null;
        }
        if (Current != this) SetSynchronizationContext(this);
        if (ExecutionContext.Capture() != _context) ExecutionContext.Restore(_context!);
    }

    /// <summary>Tells once about a group that a callback has left open. The library finds only those of a method that it has called itself.</summary>
    private void OnGroupChanged()
    {
        _hasOpenGroup = !_hasOpenGroup;
        if (!_hasOpenGroup) return;
        var exception = new InvalidOperationException("A group of calls was left open, so its calls never leave. Begin a group in a 'using' without an 'await' inside.");
        if (OnFailure is null) throw exception;
        OnFailure(exception);
    }

    /// <summary>Gets how long the loop can sleep. From here on, another thread has to wake it.</summary>
    private TimeSpan BeginWait()
    {
        if (_running.Count > 0 || _waitingShares.Count > 0) return TimeSpan.Zero;
        lock (_gate)
        {
            if (_posted.Count > 0) return TimeSpan.Zero;
            TimeSpan delay = GetDelay();
            _isWaiting = delay != TimeSpan.Zero;
            return delay;
        }
    }

    /// <summary>Checks how long the code since the last check has blocked the loop.</summary>
    private void EndSlice()
    {
        long now = Stopwatch.GetTimestamp();
        long elapsed = now - _sliceStart;
        _sliceStart = now;
        if (elapsed < s_blockedLimit || OnBlocked is null) return;
        OnBlocked(Stopwatch.GetElapsedTime(0, elapsed), _method);
        _sliceStart = Stopwatch.GetTimestamp();
    }

    /// <summary>See <see cref="SwitchAsync"/>.</summary>
    internal readonly struct LoopSwitch(ServiceLoop loop) : ICriticalNotifyCompletion
    {
        public LoopSwitch GetAwaiter() => this;

        public bool IsCompleted => loop.IsCurrent;

        public void GetResult()
        {
            if (loop.HasEnded) throw loop.CreateEnded();
        }

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            if (!loop.TryPost(static state => ((Action)state!)(), continuation, runsAtEnd: true)) ThreadPool.UnsafeQueueUserWorkItem(static continuation => continuation(), continuation, preferLocal: false);
        }
    }

    private InvalidOperationException CreateEnded() => new($"The loop '{Name}' has ended.");
}
