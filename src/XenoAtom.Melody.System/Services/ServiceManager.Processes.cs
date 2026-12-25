// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// One process of a service, from its start until the kernel has removed it.
internal sealed partial class ServiceManager
{
    /// <summary>The reason of a service whose process does not die.</summary>
    internal const string HangsInKernelReason = "Hangs in the kernel";

    private const string StoppedReason = "It was stopped.";
    private const string EndedReason = "It has ended by itself.";

    private const int MaxFailures = 5;
    private const int CallbacksOfAnAnswer = 8;

    private static readonly TimeSpan s_failureWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_minDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan s_maxDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_pingInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_pingTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long a process has until it is ready.</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The time for a crash report after <see cref="IServiceProcess.Abort"/>.</summary>
    private static readonly TimeSpan s_abortTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The time for a process to end by itself after its service has failed: it closes its connections and writes the rest of its log, which takes at most 2 seconds.</summary>
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(3);

    /// <summary>After this time the token of a stop is cancelled, and the service can still save something until <see cref="s_stopRest"/> is over too.</summary>
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromMilliseconds(4500);
    private static readonly TimeSpan s_stopRest = TimeSpan.FromMilliseconds(500);

    /// <summary>The time for the kernel to remove a process after <see cref="IServiceProcess.Kill"/>.</summary>
    private static readonly TimeSpan s_killTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How much of a text of a service goes to the log and to everybody who asks for the service.</summary>
    private const int MaxReasonLength = 1000;

    /// <summary>A process, and what has happened to it.</summary>
    private sealed class Instance(Service service, IServiceProcess process)
    {
        internal readonly Service Service = service;
        internal readonly IServiceProcess Process = process;
        internal readonly int ProcessId = process.ProcessId;
        internal readonly CancellationTokenSource StopTimeOver = new();

        /// <summary>The call of <c>StartAsync</c>.</summary>
        internal Task? Started;

        /// <summary>The end of the connection, kept because the process object can be disposed when it is needed.</summary>
        internal Task<string?>? Disconnected;

        /// <summary>Why it has failed, as soon as this is known.</summary>
        internal string? Failure;

        /// <summary>A conversion in progress must fail even when the process ends before its call does.</summary>
        internal Action? ConversionLost;

        /// <summary>The call of the conversion has lost its connection. When the process still answers after that, it does not end because of the conversion.</summary>
        internal bool IsConversionInDoubt;

        /// <summary>Its end is wanted, so it is not a failure.</summary>
        internal bool IsStopWanted;

        /// <summary>Whether <see cref="Down"/> was raised for the end of this process.</summary>
        internal bool IsDownRaised;

        internal bool IsHanging;
        internal bool IsKilled;
        internal long PingSent;

        /// <summary>The settings that this process tries, or <see langword="null"/> for the saved ones.</summary>
        internal ServiceTrial? Trial;

        /// <summary>Whether this is still the process of the service. An answer that comes later changes nothing.</summary>
        internal bool IsCurrent => Service.Instance == this;
    }

    /// <summary>Gets or sets the end of a change of the machine itself, or <see langword="null"/>. A process inherits the name and the time zone at its launch, so none is launched before. It never fails. On the loop.</summary>
    internal Task? BeforeLaunch { get; set; }

    /// <summary>Starts a service whose conditions are true, once the launcher has prepared what its process needs. The service waits meanwhile.</summary>
    private void Prepare(Service service)
    {
        // The end of the one that runs looks again.
        if (service.Preparing is not null) return;
        Task prepared;
        try
        {
            // After the change, the service comes here again.
            prepared = BeforeLaunch ?? _launcher.PrepareAsync(service.Entry);
        }
        catch (Exception exception)
        {
            prepared = Task.FromException(exception);
        }

        if (prepared.IsCompletedSuccessfully)
        {
            Launch(service);
            return;
        }
        service.Preparing = prepared;
        _ = WaitPreparedAsync(service, service.Entry, prepared);
    }

    private async Task WaitPreparedAsync(Service service, ServiceEntry entry, Task prepared)
    {
        Exception? failure = null;
        try
        {
            await prepared;
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        using Scope scope = Enter();
        service.Preparing = null;
        if (service.State != ServiceState.Waiting) return;

        // What was prepared for another version says nothing about this one, which is prepared again.
        if (failure is null || !ReferenceEquals(service.Entry, entry))
        {
            PostLaunch(service);
            return;
        }
        CountAttempt(service);
        OnNotLaunched(service, failure.Message);
    }

    private void Launch(Service service)
    {
        CountAttempt(service);
        long started = GetMicroseconds();
        Instance instance;
        try
        {
            instance = new Instance(service, _launcher.Launch(service.Entry, service.Attempts, Development?.Invoke(service.Entry))) { Trial = service.Trial };
        }
        catch (Exception exception)
        {
            OnNotLaunched(service, exception.Message);
            return;
        }

        service.Instance = instance;
        service.Trial = null;
        service.Trace = service.Trace! with { Started = service.Trace.Started ?? started };
        SetState(service, ServiceState.Starting);
        service.Timer = new LoopTimer(this, StartTimeout, () => OnHang(instance, $"It was not ready after {StartTimeout.TotalSeconds:0} seconds."));

        _notices.Enqueue(new Notice(service, instance.Process, null));

        // Each of them can already be over, so nothing may follow here.
        _ = StartProcessAsync(instance);
        _ = WatchConnectionAsync(instance);
        _ = WatchEndAsync(instance);
    }

    private static void CountAttempt(Service service)
    {
        service.Attempts++;
        if (service.HasFailed)
        {
            service.HasFailed = false;
            service.Restarts++;
        }
    }

    /// <summary>A start that has failed before there was a process.</summary>
    private void OnNotLaunched(Service service, string reason)
    {
        if (service.Trial is { } trial)
        {
            service.Trial = null;
            FailTrial(service, trial, reason);
            WaitForChange(service);
            RaiseDown(service, reason);
            return;
        }
        AddFailure(service, reason);
        if (ComesBack(service)) Retry(service);
        else SetState(service, ServiceState.Stopped);
        RaiseDown(service, service.Refusal ?? reason);
    }

    private async Task StartProcessAsync(Instance instance)
    {
        Exception? failure = null;
        try
        {
            Func<ServiceEntry, IMelodyProcess, Task<Dictionary<string, string>>>? getSettings = instance.Trial?.GetSettings ?? GetSettings;
            await (instance.Started = getSettings is not null && instance.Service.Entry.Manifest.Settings.Count > 0 ? StartWithSettingsAsync(instance, getSettings)
                : instance.Process.Control.StartAsync(instance.Process.StartInfo, CancellationToken.None));
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        using Scope scope = Enter();
        if (!instance.IsCurrent || instance.IsStopWanted || instance.Failure is not null) return;
        if (IsUnavailable(failure))
        {
            OnConnectionEnded(instance, null);
        }
        else if (IsDeadline(failure))
        {
            OnHang(instance, "It did not answer to its start in time.");
        }
        else if (failure is TimeoutException)
        {
            OnHang(instance, failure.Message);
        }
        else if (failure is not null)
        {
            OnFailed(instance, Clean(failure.Message));
        }
        else if (instance.Service.State == ServiceState.Starting)
        {
            OnReady(instance);
        }
    }

    /// <summary>Starts the service in a process after the process has checked its settings.</summary>
    private static async Task StartWithSettingsAsync(Instance instance, Func<ServiceEntry, IMelodyProcess, Task<Dictionary<string, string>>> getSettings)
    {
        IServiceProcess process = instance.Process;
        Dictionary<string, string> settings = await getSettings(instance.Service.Entry, process.Control);

        // It can have been asked to stop meanwhile, and nobody waits for this start then.
        if (!instance.IsCurrent || instance.IsStopWanted || instance.Failure is not null) return;
        await process.Control.StartAsync(process.StartInfo with { Settings = settings, IsTrial = instance.Trial is not null }, CancellationToken.None);
    }

    /// <summary>Gets whether a check of the settings still belongs to this start. On the loop.</summary>
    internal bool IsStarting(ServiceEntry service, IMelodyProcess process) =>
        !IsStopping && _byId.GetValueOrDefault(service.Id) is { State: ServiceState.Starting, Instance: { } instance } found
        && ReferenceEquals(found.Entry, service) && instance.Process.Control == process;

    /// <summary>Gets whether the process of a service has the diagnostics of .NET, so that others can read its memory. On the loop.</summary>
    internal bool HasDiagnostics(string service) => _byId.GetValueOrDefault(service)?.Instance?.Process.Development is not null;

    /// <summary>Registers a conversion until its call ends. The process can end first, before System hears about the lost connection.</summary>
    internal void WatchConversion(string service, IMelodyProcess process, Action? lost)
    {
        if (_byId.GetValueOrDefault(service)?.Instance is not { } instance || instance.Process.Control != process) return;
        instance.ConversionLost = lost;
        instance.IsConversionInDoubt = false;
    }

    /// <summary>The call of the registered conversion has lost its connection. The end of the process follows, or its next answer shows that it still works.</summary>
    internal void DoubtConversion(string service, IMelodyProcess process)
    {
        if (_byId.GetValueOrDefault(service)?.Instance is { } instance && instance.Process.Control == process) instance.IsConversionInDoubt = true;
    }

    /// <summary>The process has answered another question after that, so a conversion in doubt does not end it.</summary>
    internal void TrustConversion(string service, IMelodyProcess process)
    {
        if (_byId.GetValueOrDefault(service)?.Instance is { IsConversionInDoubt: true } instance && instance.Process.Control == process) instance.ConversionLost = null;
    }

    /// <summary>Gets whether a process is the current one of its service, and nobody has asked it to stop. On the loop.</summary>
    internal bool IsWanted(ServiceEntry service, IMelodyProcess process) =>
        !IsStopping && _byId.GetValueOrDefault(service.Id) is { Instance: { IsStopWanted: false } instance } found && ReferenceEquals(found.Entry, service) && instance.Process.Control == process;

    private void OnReady(Instance instance)
    {
        Service service = instance.Service;
        SetState(service, ServiceState.Ready);
        instance.Trial?.ReadyAt = _time.GetTimestamp();
        service.Trace = service.Trace! with { Ready = service.Trace.Ready ?? GetMicroseconds() };
        service.WhenReady?.SetResult();
        service.WhenReady = null;
        _notices.Enqueue(new Notice(service, instance.Process, null, IsReady: true));
        service.Timer = new LoopTimer(this, s_pingInterval, () => SendPing(instance));
        Log.Info($"{service.Id} is ready (pid {instance.ProcessId}).");
    }

    private void SendPing(Instance instance)
    {
        instance.PingSent = _time.GetTimestamp();
        instance.Service.Timer = new LoopTimer(this, s_pingTimeout, () => OnHang(instance, $"It has not answered for {s_pingTimeout.TotalSeconds:0} seconds."));
        _ = PingAsync(instance);
    }

    private async Task PingAsync(Instance instance)
    {
        Exception? failure = null;
        try
        {
            await instance.Process.Control.PingAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        using Scope scope = Enter();
        Service service = instance.Service;
        if (!instance.IsCurrent || service.State != ServiceState.Ready) return;
        if (IsDeadline(failure))
        {
            // The connection has the same limit as the timer, and can be faster.
            OnHang(instance, $"It has not answered for {s_pingTimeout.TotalSeconds:0} seconds.");
        }
        else if (failure is null)
        {
            TrustConversion(service.Id, instance.Process.Control);
            service.FailuresInARow = 0;
            TimeSpan rest = s_pingInterval - _time.GetElapsedTime(instance.PingSent);
            service.Timer?.Cancel();
            service.Timer = new LoopTimer(this, rest > TimeSpan.Zero ? rest : TimeSpan.Zero, () => SendPing(instance));
        }

        // Another error is not an answer: the timer goes on, unless the end of the connection comes before.
    }

    private async Task WatchConnectionAsync(Instance instance)
    {
        string? reason;
        try
        {
            await (instance.Disconnected = instance.Process.Disconnected);
            reason = GetDisconnectReason(instance);
        }
        catch (Exception exception)
        {
            reason = exception.Message;
        }

        using Scope scope = Enter();
        if (instance.IsCurrent) OnConnectionEnded(instance, reason);
    }

    private async Task WatchEndAsync(Instance instance)
    {
        ServiceExit exit = default;
        try
        {
            exit = await instance.Process.Ended;
        }
        catch (Exception exception)
        {
            // It never fails. If it does, the process cannot be seen anymore, and OnEnded kills what is left of it.
            Log.Error(exception, $"The end of {instance.Service.Id} (pid {instance.ProcessId}) cannot be seen.");
        }

        // The service may have told why it cannot start. After the loop was busy, this answer can need some more callbacks than the end.
        for (int i = 0; i < CallbacksOfAnAnswer && instance.Started is { IsCompleted: false }; i++) await Task.Yield();

        using Scope scope = Enter();
        OnEnded(instance, exit);
    }

    /// <summary>The process can no longer be asked for anything. Often it just ends, and its exit status will tell more than the connection.</summary>
    private void OnConnectionEnded(Instance instance, string? reason)
    {
        // When the process has ended too, OnEnded comes next and knows more.
        if (instance.IsStopWanted || instance.Failure is not null || instance.Process.Ended.IsCompleted) return;
        reason ??= GetStartFailure(instance);
        if (reason is not null)
        {
            OnFailed(instance, reason);
            return;
        }

        Service service = instance.Service;
        if (service.State == ServiceState.Stopping) return;
        bool wasReady = service.State == ServiceState.Ready;
        WaitForEnd(instance);

        // Whoever calls a service that was ready from now on waits for the next process. Whoever waits for this start gets a better reason soon.
        if (wasReady) RaiseDown(instance, "It has closed its connection to System.");
    }

    /// <summary>The service has failed, and its process ends by itself.</summary>
    private void OnFailed(Instance instance, string reason)
    {
        SetFailure(instance, reason);
        if (instance.Service.State != ServiceState.Stopping) WaitForEnd(instance);
        if (!instance.IsDownRaised) RaiseDown(instance, reason);
    }

    private void WaitForEnd(Instance instance)
    {
        SetState(instance.Service, ServiceState.Stopping);
        instance.Service.Timer = new LoopTimer(this, s_endTimeout, () =>
        {
            if (instance.Failure is null && !instance.IsStopWanted) OnFailed(instance, "It has closed its connection to System, and its process did not end.");
            Kill(instance);
        });
    }

    private void OnHang(Instance instance, string reason)
    {
        SetFailure(instance, reason);
        instance.IsHanging = true;
        SetState(instance.Service, ServiceState.Stopping);
        instance.Service.Timer = new LoopTimer(this, s_abortTimeout, () => Kill(instance));
        RaiseDown(instance, reason);
        Try(instance, static process => process.Abort());
    }

    /// <summary>Asks a process that starts or is ready to end.</summary>
    private void BeginStop(Service service, string reason, bool isRestart = false)
    {
        Instance instance = service.Instance!;
        bool wasReady = service.State == ServiceState.Ready;
        instance.IsStopWanted = true;
        SetState(service, ServiceState.Stopping);
        service.Timer = new LoopTimer(this, s_stopTimeout, () =>
        {
            service.Timer = new LoopTimer(this, s_stopRest, () => Kill(instance));
            Try(instance, _ => instance.StopTimeOver.Cancel());
        });

        if (!isRestart)
        {
            RaiseDown(instance, reason);
        }
        else if (wasReady)
        {
            // Who waits for a condition of this service can go on waiting, because it comes back at once.
            instance.IsDownRaised = true;
            _notices.Enqueue(new Notice(service, null, reason));
        }
        _ = StopProcessAsync(instance);
    }

    private async Task StopProcessAsync(Instance instance)
    {
        try
        {
            await instance.Process.Control.StopAsync(instance.StopTimeOver.Token);
        }
        catch (Exception exception)
        {
            // Only the end of the process counts, and its time is limited.
            if (!IsUnavailable(exception)) Log.Warn($"{instance.Service.Id} failed while it stopped: {Clean(exception.Message)}");
        }
    }

    private void Kill(Instance instance)
    {
        if (instance.IsKilled) return;
        instance.IsKilled = true;
        Log.Warn($"{instance.Service.Id} (pid {instance.ProcessId}) did not end by itself, and is killed.");
        instance.Service.Timer?.Cancel();
        instance.Service.Timer = new LoopTimer(this, s_killTimeout, () => OnNeverEnds(instance));
        Try(instance, static process => process.Kill());
        ContinueStopAll();
    }

    /// <summary>The process ignores SIGKILL, so it hangs in a driver. A second one would get the same device.</summary>
    private void OnNeverEnds(Instance instance)
    {
        Service service = instance.Service;
        Log.Error($"{service.Id} (pid {instance.ProcessId}) does not die: it hangs in the kernel.");
        SetState(service, ServiceState.Failed);
        instance.Trial?.Fail(HangsInKernelReason);
        service.LastFailure = service.Refusal = HangsInKernelReason;
        service.HasFailed = true;
        service.Pending = null;
        if (service.WhenStopped is { } whenStopped)
        {
            service.WhenStopped = null;
            Fail(whenStopped, CreateNotStopped(HangsInKernelReason));
        }

        // Again: somebody can have asked for the service since the failure.
        RaiseDown(instance, HangsInKernelReason);
        ContinueStopAll();
    }

    private void OnEnded(Instance instance, ServiceExit exit)
    {
        Service service = instance.Service;

        instance.ConversionLost?.Invoke();

        // What the main process has started must not outlive it, and must not meet the next one.
        Try(instance, static process => process.Kill());
        Try(instance, static process => process.Dispose());
        service.Instance = null;
        _hasChanged = true;
        foreach (string condition in service.Entry.Manifest.Sets)
        {
            if (_setters[condition] == service) _conditions.Remove(condition);
        }
        service.WhenStopped?.SetResult();
        service.WhenStopped = null;

        // It has only ended now, long after the manager gave up. The reason stays, and only a person starts the service again.
        if (service.State == ServiceState.Failed)
        {
            ContinueStopAll();
            return;
        }

        bool isDone = false;
        if (!instance.IsStopWanted && instance.Failure is null)
        {
            // The connection can have told more a moment before, and nobody has read it yet.
            string? told = GetStartFailure(instance) ?? GetDisconnectReason(instance);

            // An app may end when it has nothing more to do. A service that ends leaves its clients alone.
            isDone = told is null && exit is { ExitCode: 0 } && service.Entry.Manifest.Kind == ServiceKind.App;
            if (!isDone) SetFailure(instance, told ?? $"The process {exit}{(exit is { ExitCode: 0 } ? ", and nobody has asked it to" : string.Empty)}.");
        }

        string? reason = isDone ? EndedReason : instance.Failure;
        instance.Trial?.Fail(reason ?? StoppedReason);
        if (_stopping is not null)
        {
            SetState(service, ServiceState.Stopped);
            if (!instance.IsDownRaised && reason is not null) RaiseDown(instance, reason);
            ContinueStopAll();
        }
        else if (instance.Trial is not null)
        {
            WaitForChange(service);
            if (!instance.IsDownRaised) RaiseDown(instance, reason ?? StoppedReason);
        }
        else if (service.Pending is { } pending && !service.IsChanging)
        {
            // Those who waited for this process get its failure, and not the success of the next one.
            if (!instance.IsDownRaised && reason is not null) RaiseDown(instance, reason);
            service.Pending = null;
            BeginStart(service, pending.Reason, pending.By);
            GoOnWaiting(service);
        }
        else if (instance.IsStopWanted)
        {
            SetState(service, ServiceState.Stopped);
        }
        else if (isDone || !ComesBack(service))
        {
            // Again: somebody can have asked for it since its connection has ended.
            SetState(service, ServiceState.Stopped);
            RaiseDown(instance, reason!);
        }
        else
        {
            Retry(service);
            if (service.State == ServiceState.Failed || !instance.IsDownRaised) RaiseDown(instance, service.Refusal ?? reason!);
        }
    }

    /// <summary>Gets whether a program starts again after a failure. An app that a person has started does so only when the person wants it.</summary>
    private bool ComesBack(Service service) => service.Entry.Manifest.Kind == ServiceKind.Service || IsInTarget(service.Id);

    /// <summary>Gets whether a service belongs to the target that was started.</summary>
    internal bool IsInTarget(string service) => _target is not null && Plan.Targets[_target].Services.Contains(service);

    /// <summary>After a failure: starts the service again after a delay, or gives up. A service that works between its failures is not given up, unless they come fast.</summary>
    private void Retry(Service service)
    {
        bool isFast = service.Failures.Count >= MaxFailures;
        if (isFast || service.FailuresInARow >= MaxFailures)
        {
            SetState(service, ServiceState.Failed);
            service.Refusal = $"It has failed {MaxFailures} times in {(isFast ? $"{s_failureWindow.TotalSeconds:0} seconds" : "a row")}, the last time with: {service.LastFailure}";
            Log.Error($"{service.Id} is not started again. {service.Refusal}");
            return;
        }

        // At random, so that services that failed together do not come back together.
        SetState(service, ServiceState.Backoff);
        service.CurrentDelay = service.NextDelay * (0.8 + 0.4 * _random.NextDouble());
        service.NextDelay = service.NextDelay * 2 < s_maxDelay ? service.NextDelay * 2 : s_maxDelay;
        service.Timer = new LoopTimer(this, service.CurrentDelay, () =>
        {
            EnterWaiting(service);
            GoOnWaiting(service);
        });
    }

    /// <summary>Checks the conditions of a service that has just begun to wait again. Those who already wait for it must not do so when it cannot start.</summary>
    private void GoOnWaiting(Service service)
    {
        RequestSetters(service, []);
        if (FindObstacle(service, []) is { } obstacle) RaiseDown(service, obstacle);
    }

    private void SetFailure(Instance instance, string reason)
    {
        instance.Failure = reason;
        if (instance.Trial is { } trial) FailTrial(instance.Service, trial, reason);
        else AddFailure(instance.Service, reason);
    }

    private void AddFailure(Service service, string reason)
    {
        Log.Warn($"{service.Id} has failed: {reason}");
        service.LastFailure = reason;
        service.HasFailed = true;
        service.Failures.RemoveAll(failure => _time.GetElapsedTime(failure) >= s_failureWindow);
        if (service.Failures.Count == 0) service.NextDelay = s_minDelay;
        service.Failures.Add(_time.GetTimestamp());
        service.FailuresInARow++;
    }

    private void RaiseDown(Instance instance, string reason)
    {
        instance.IsDownRaised = true;
        RaiseDown(instance.Service, reason);
    }

    /// <summary>Gets what the service itself has said about its failed start, also when nobody has read the answer yet.</summary>
    private static string? GetStartFailure(Instance instance) =>
        instance.Started is { IsFaulted: true } started && started.Exception.InnerException is { } exception && !IsUnavailable(exception) && !IsDeadline(exception) ? Clean(exception.Message) : null;

    /// <summary>Gets why the connection has ended, when this is known.</summary>
    private static string? GetDisconnectReason(Instance instance) => instance.Disconnected is { IsCompletedSuccessfully: true, Result: { } reason } ? Clean(reason) : null;

    /// <summary>The text is from the service: it can be long, and control a terminal.</summary>
    private static string Clean(string text)
    {
        ReadOnlySpan<char> bounded = text.AsSpan(0, Math.Min(text.Length, MaxReasonLength));
        string cleaned = string.Create(bounded.Length, bounded, static (span, value) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = SystemLog.CleanChar(value[i]);
        });
        return text.Length > MaxReasonLength ? $"{cleaned}…" : cleaned;
    }

    /// <summary>The connection has ended, which <see cref="IServiceProcess.Disconnected"/> or <see cref="IServiceProcess.Ended"/> explains better.</summary>
    private static bool IsUnavailable(Exception? exception) => exception is JsonRpcException { Code: JsonRpcErrorCodes.Unavailable };

    private static bool IsDeadline(Exception? exception) => exception is JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded };

    /// <summary>Calls the process object. Its failure must not stop what the manager does with the service.</summary>
    private static void Try(Instance instance, Action<IServiceProcess> action)
    {
        try
        {
            action(instance.Process);
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"The process of {instance.Service.Id} (pid {instance.ProcessId}) cannot be controlled.");
        }
    }
}
