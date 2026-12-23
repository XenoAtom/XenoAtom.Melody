// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Tells PID 1 that System works, and when it can confirm the generation.</summary>
/// <remarks>It works on the loop of the manager. So PID 1 also notices when this loop hangs, and starts System again.</remarks>
internal sealed class SystemReporter
{
    /// <summary>How often System says that it works. PID 1 waits several times as long.</summary>
    internal static readonly TimeSpan AliveInterval = TimeSpan.FromSeconds(5);

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly Func<SystemMessage, bool> _send;
    private readonly string _generationId;
    private readonly TimeSpan _confirmAfter;
    private readonly Task _canBeReady;
    private readonly TimeProvider _time;
    private readonly Action<SystemEnd> _end;
    private bool _isHostReady;
    private bool _isEnding;
    // Since when everything works, or null.
    private long? _since;
    private volatile bool _isReadySent;

    /// <summary>Creates the object.</summary>
    /// <param name="manager">Tells how the required services are.</param>
    /// <param name="send">Sends a message to PID 1. It returns <see langword="false"/> when it cannot be sent now.</param>
    /// <param name="generationId">The generation.</param>
    /// <param name="confirmAfter">How long everything has to work.</param>
    /// <param name="canBeReady">Ends when PID 1 may learn that the generation works, for example because the PC that has deployed it reaches it.</param>
    /// <param name="end">Ends System. It must not wait.</param>
    /// <param name="time">The clock.</param>
    internal SystemReporter(ServiceManager manager, Func<SystemMessage, bool> send, string generationId, TimeSpan confirmAfter, Task canBeReady, Action<SystemEnd> end, TimeProvider time)
    {
        _manager = manager;
        _send = send;
        _generationId = generationId;
        _confirmAfter = confirmAfter;
        _canBeReady = canBeReady;
        _end = end;
        _time = time;
    }

    /// <summary>Gets whether PID 1 knows that the generation works. From any thread.</summary>
    internal bool IsReadySent => _isReadySent;

    /// <summary>Begins to tell. On the loop, after the target was started.</summary>
    internal void Start()
    {
        _manager.Changed += Update;
        _ = SayAliveAsync();
        Update();
    }

    /// <summary>What System does besides the services works too. On the loop.</summary>
    internal void SetHostReady()
    {
        _isHostReady = true;
        if (!_isEnding) Update();
    }

    /// <summary>All services stop now, and no end of one is a failure any more. System goes on to say that it works. On the loop.</summary>
    /// <param name="end">Why System ends. When somebody has asked for it and everything works, PID 1 learns this now. Otherwise the next boot would use the older version, only because the user was quick.</param>
    internal void BeginEnd(SystemEnd end)
    {
        if (_since is not null && !_isReadySent && _canBeReady.IsCompleted && end is SystemEnd.Restart or SystemEnd.Reboot or SystemEnd.PowerOff) TrySendReady();
        _isEnding = true;
        _since = null;
        _manager.Changed -= Update;
    }

    private async Task SayAliveAsync()
    {
        while (true)
        {
            _send(new SystemMessage(SystemMessageKind.Alive));
            await Task.Delay(AliveInterval, _time);
        }
    }

    private void Update()
    {
        TargetStatus target = _manager.GetTargetStatus();
        if (target.FailedService is { } service)
        {
            Log.Error($"System ends, because the target needs {service}: {target.Reason}");
            BeginEnd(SystemEnd.Failure);
            _end(SystemEnd.Failure);
            return;
        }
        if (!_isHostReady || !target.IsReady)
        {
            _since = null;
            return;
        }
        if (_since is not null || _isReadySent) return;
        _since = _time.GetTimestamp();
        _ = ConfirmAsync(_since.Value);
    }

    private async Task ConfirmAsync(long since)
    {
        await Task.Delay(_confirmAfter, _time);
        if (!_canBeReady.IsCompleted && _since == since)
            Log.Info("Everything works. PID 1 learns it after the confirmation of the PC that has installed this generation or copy of the system, and goes back by itself without it.");
        await _canBeReady;
        // Another failure or the end came in between, or PID 1 does not read for a moment.
        while (_since == since && !_isReadySent && !TrySendReady()) await Task.Delay(AliveInterval, _time);
    }

    private bool TrySendReady()
    {
        if (!_send(new SystemMessage(SystemMessageKind.Ready, _generationId))) return false;
        _isReadySent = true;
        Log.Info($"The generation '{_generationId}' works.");
        return true;
    }
}
