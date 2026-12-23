// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService;

/// <summary>Decides which server to ask next, and when. It knows nothing of the clock and of packets.</summary>
/// <param name="time">Its monotonic clock measures the delays.</param>
internal sealed class TimeSchedule(TimeProvider time)
{
    internal static readonly TimeSpan FirstInterval = TimeSpan.FromSeconds(64);
    internal static readonly TimeSpan LastInterval = TimeSpan.FromSeconds(2048);
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan LastRetry = TimeSpan.FromSeconds(60);

    /// <summary>How long a server is left alone that does not want to be asked.</summary>
    internal static readonly TimeSpan RefusalTime = TimeSpan.FromHours(1);

    /// <summary>After how many changes of the network the next question has to wait, until <see cref="FirstInterval"/> after the first one. A start of the machine needs two or three.</summary>
    private const int MaxChangeCount = 5;

    private readonly Dictionary<TimeServer, long> _refusals = [];
    private TimeServer[] _servers = [];
    private bool _isOnline;
    private int _index;
    private int _failureCount;
    private TimeSpan _interval;
    private TimeSpan _retry = FirstRetry;
    private TimeSpan _delay;
    private long _delayStart;
    private long? _lastAnswer;
    private long? _firstChange;
    private int _changeCount;

    /// <summary>Gets how often all servers have failed. A server with several addresses is asked at another one each time.</summary>
    internal int PassCount { get; private set; }

    /// <summary>Gets how many servers there are.</summary>
    internal int ServerCount => _servers.Length;

    /// <summary>Tells what the network is like now.</summary>
    /// <returns><see langword="true"/> if something has changed. The next question can then leave at once, except shortly after an answer or many other changes.</returns>
    internal bool SetNetwork(bool isOnline, TimeServer[] servers)
    {
        bool isSame = _servers.AsSpan().SequenceEqual(servers);
        if (isOnline == _isOnline && isSame) return false;
        _isOnline = isOnline;
        if (!isSame)
        {
            _servers = servers;
            _index = 0;
        }
        ForgetDelays();

        // A network that comes and goes all the time must not become a flood of questions. After an answer, the clock was right a moment ago.
        if (_firstChange is not { } first || time.GetElapsedTime(first) >= FirstInterval) (_firstChange, _changeCount) = (time.GetTimestamp(), 0);
        _changeCount++;
        if (_lastAnswer is { } last && time.GetElapsedTime(last) < FirstInterval) Wait(FirstInterval - time.GetElapsedTime(last));
        else if (_changeCount > MaxChangeCount) Wait(FirstInterval - time.GetElapsedTime(_firstChange.Value));
        return true;
    }

    /// <summary>Forgets all delays, except for a server that does not want to be asked.</summary>
    internal void AskNow()
    {
        _lastAnswer = null;
        _firstChange = null;
        ForgetDelays();
    }

    private void ForgetDelays()
    {
        _failureCount = 0;
        _interval = TimeSpan.Zero;
        _retry = FirstRetry;
        _delay = TimeSpan.Zero;
    }

    /// <summary>Gets the server to ask now.</summary>
    /// <param name="delay">Without a server, the time until there is one, or <see cref="Timeout.InfiniteTimeSpan"/> when something has to change first.</param>
    /// <returns>The server, or <see langword="null"/>.</returns>
    internal TimeServer? GetNext(out TimeSpan delay)
    {
        delay = Timeout.InfiniteTimeSpan;
        if (!_isOnline || _servers.Length == 0) return null;

        TimeSpan rest = _delay - time.GetElapsedTime(_delayStart);
        if (rest > TimeSpan.Zero)
        {
            delay = rest;
            return null;
        }

        TimeSpan first = TimeSpan.MaxValue;
        for (int i = 0; i < _servers.Length; i++)
        {
            int index = (_index + i) % _servers.Length;
            TimeSpan refusal = GetRefusal(_servers[index]);
            if (refusal <= TimeSpan.Zero)
            {
                _index = index;
                return _servers[index];
            }
            if (refusal < first) first = refusal;
        }
        delay = first;
        return null;
    }

    /// <summary>Gets whether a server has not been asked since a moment, because it did not want to be asked before.</summary>
    /// <param name="moment">The moment, a time stamp of the clock.</param>
    internal bool IsAnyLeftAloneSince(long moment) => _servers.Any(server => _refusals.TryGetValue(server, out long start) && start <= moment && GetRefusal(server) > TimeSpan.Zero);

    /// <summary>The server has answered. It is asked again after a time that grows with each answer.</summary>
    /// <param name="hasJumped">Whether the clock was so wrong that it had to jump. Then it is checked again soon.</param>
    internal void OnAnswer(bool hasJumped)
    {
        _lastAnswer = time.GetTimestamp();
        _failureCount = 0;
        _retry = FirstRetry;
        _interval = hasJumped || _interval == TimeSpan.Zero ? FirstInterval : Min(_interval * 2, LastInterval);
        Wait(_interval);
    }

    /// <summary>The server did not answer, or its answer cannot be used.</summary>
    internal void OnFailure()
    {
        _failureCount++;
        GoToNextServer();
    }

    /// <summary>The server does not want to be asked.</summary>
    internal void OnRefusal()
    {
        // Servers of an earlier network would stay for ever.
        foreach (TimeServer server in _refusals.Keys.Where(server => GetRefusal(server) <= TimeSpan.Zero).ToArray()) _refusals.Remove(server);
        _refusals[_servers[_index]] = time.GetTimestamp();
        GoToNextServer();
    }

    private void GoToNextServer()
    {
        _interval = TimeSpan.Zero;
        _index = (_index + 1) % _servers.Length;
        if (_failureCount < _servers.Count(server => GetRefusal(server) <= TimeSpan.Zero))
        {
            Wait(TimeSpan.Zero);
            return;
        }

        _failureCount = 0;
        PassCount++;
        Wait(_retry);
        _retry = Min(_retry * 2, LastRetry);
    }

    private void Wait(TimeSpan delay)
    {
        _delay = delay;
        _delayStart = time.GetTimestamp();
    }

    /// <summary>Gets how long the server is still left alone.</summary>
    private TimeSpan GetRefusal(TimeServer server) => _refusals.TryGetValue(server, out long start) ? RefusalTime - time.GetElapsedTime(start) : TimeSpan.Zero;

    private static TimeSpan Min(TimeSpan first, TimeSpan second) => first < second ? first : second;
}
