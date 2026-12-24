// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Decides which services run, and why: it starts them, waits for their conditions, starts them again after a failure, and stops them in the right order. It has no Linux call.
/// </summary>
/// <remarks>
/// <para>It has no lock, because everything runs on its <see cref="Loop"/>. Only <see cref="Loop"/> and <see cref="DisposeAsync"/> can be used from any thread. All other members, also the
/// events, can only be used on the loop, and throw an <see cref="InvalidOperationException"/> elsewhere. Another thread uses <see cref="ServiceLoop.InvokeAsync"/>.</para>
/// <para>Nobody waits for ever: each failed start, and each decision not to start, ends in <c>RaiseDown</c>, which ends everything that waits for this start.</para>
/// <para>The launcher and the handlers of the events are never called in the middle of a change. So they can call every member. A member never starts a process before it returns.</para>
/// </remarks>
internal sealed partial class ServiceManager : IAsyncDisposable
{
    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly IServiceLauncher _launcher;
    private readonly TimeProvider _time;
    private readonly Random _random;
    private readonly Dictionary<string, Service> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Service> _setters = new(StringComparer.Ordinal);
    private readonly HashSet<string> _conditions = new(StringComparer.Ordinal);
    private readonly List<Service> _trace = [];
    private readonly Queue<Notice> _notices = new();
    private Service[] _services = [];
    private string? _target;
    private int _depth;
    private bool _isNotifying;
    private bool _hasChanged;
    private int _isDisposed;

    /// <summary>Creates the manager and starts its loop. No service starts before <see cref="StartTarget"/> or <see cref="Request(string, string, string)"/>.</summary>
    /// <param name="plan">The services of the image.</param>
    /// <param name="policy">What the image grants to them. Only the launcher uses it.</param>
    /// <param name="launcher">Starts the processes. It is called on the loop, which is <see cref="SynchronizationContext.Current"/> there.</param>
    /// <param name="time">The clock. Its timers can fire on any thread. Its timestamps count from the start of the kernel, as those of <see cref="TimeProvider.System"/> do on Linux.</param>
    /// <param name="random">Spreads the delays before a new start. Only the loop uses it.</param>
    internal ServiceManager(BootPlan plan, ServicePolicy policy, IServiceLauncher launcher, TimeProvider time, Random random)
    {
        _launcher = launcher;
        _random = random;
        Loop = ServiceLoop.Start("services");
        Loop.OnFailure = static exception => Log.Error(exception, "An exception that nobody has caught. The services go on.");

        // The timers of the system fire on the thread pool, which other parts of System can keep busy. Those of the loop only need the loop.
        _time = time == TimeProvider.System ? Loop.Time : time;
        UsePlan(plan, policy);
    }

    /// <summary>A process of a service was started. It is not ready, and can have ended already. On the loop. An exception of a handler is only logged.</summary>
    internal event Action<string, IServiceProcess>? Launched;

    /// <summary>
    /// A service is ready, and its process takes connections. The process is not disposed before the handler returns. On the loop. An exception of a handler is only logged.
    /// </summary>
    internal event Action<string, IServiceProcess>? Ready;

    /// <summary>
    /// A service takes no connections anymore, or a start has failed or will not happen, with the reason. What waits for the service at this moment must end. What comes later waits for the
    /// next start. It can come more than once for one process, and without <see cref="Ready"/> before. The process can still exist: when it was asked to stop, it closes its connections
    /// itself, and <see cref="IServiceProcess.Ended"/> tells when it is gone. On the loop. An exception of a handler is only logged.
    /// </summary>
    internal event Action<string, string>? Down;

    /// <summary>Something in <see cref="List"/> or <see cref="GetTargetStatus"/> has changed. Several changes at once raise it once. On the loop. An exception of a handler is only logged.</summary>
    internal event Action? Changed;

    /// <summary>Gets or sets what decides, at each start of a process, whether it is one for development. Without it, no process is. On the loop.</summary>
    internal Func<ServiceEntry, DevelopmentLaunch?>? Development { get; set; }

    /// <summary>
    /// Gets or sets what gives a new process the values of its groups of settings, before <see cref="IMelodyProcess.StartAsync"/>. A <see cref="TimeoutException"/> means that the process hangs. On the loop.
    /// </summary>
    internal Func<ServiceEntry, IMelodyProcess, Task<Dictionary<string, string>>>? GetSettings { get; set; }

    /// <summary>Gets the loop of the manager. From any thread.</summary>
    internal ServiceLoop Loop { get; }

    /// <summary>Gets the services that the machine has now. Nobody else keeps the plan, because <see cref="ChangePlan"/> replaces it. On the loop.</summary>
    internal BootPlan Plan { get; private set; }

    /// <summary>Gets what these services can get at most. On the loop.</summary>
    internal ServicePolicy Policy { get; private set; }

    /// <summary>Starts the services of a target that start at the boot, and those that it requires. On the loop.</summary>
    /// <param name="name">The name of the target.</param>
    /// <exception cref="ArgumentException">The plan has no such target.</exception>
    internal void StartTarget(string name)
    {
        using Scope scope = Enter();
        if (!Plan.Targets.TryGetValue(name, out PlannedTarget? target)) throw new ArgumentException($"The target '{name}' does not exist. The image has: {string.Join(", ", Plan.Targets.Keys)}.", nameof(name));
        _target = name;
        _hasChanged = true;
        if (_stopping is not null) return;

        // First all of them, so that the reason of a service that another one waits for is the target too.
        Service[] services = [.. target.Services.Select(id => _byId[id]).Where(service => service.Entry.Manifest.Start == ServiceStart.Boot || target.Required.Contains(service.Id))];
        foreach (Service service in services) Want(service, StartReason.Boot, name);
        foreach (Service service in services) RequestSetters(service, []);
    }

    /// <summary>
    /// Asks for a service. It starts, unless it already does. When <see cref="GetReadyProcess"/> gives nothing, <see cref="Ready"/> or <see cref="Down"/> comes after this member has returned.
    /// Only one thing has no limit: a condition of the machine that stays <see langword="false"/> although the service that sets it runs, such as a network without a cable. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="reason">A value of <see cref="StartReason"/>. The first one of a start is kept for <see cref="Explain"/>.</param>
    /// <param name="by">Who asks: the id of the client, or the name of the target.</param>
    /// <returns><see langword="null"/>, or why the service cannot start now. Then no event comes, and the caller must not wait.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal string? Request(string service, string reason, string by)
    {
        using Scope scope = Enter();
        return Request(Find(service), reason, by);
    }

    /// <summary>
    /// Sets a condition of the machine. A service that waits for it starts when it is <see langword="true"/>, and services that run go on when it is <see langword="false"/>. It becomes
    /// <see langword="false"/> by itself when the process of the service that sets it ends, and what a service sets that does not run has no effect. On the loop.
    /// </summary>
    /// <param name="name">The condition.</param>
    /// <param name="value">Its value.</param>
    /// <param name="setBy">The id of the service whose process sets it.</param>
    /// <exception cref="JsonRpcException">The service does not declare the condition (<see cref="JsonRpcErrorCodes.Denied"/>), or does not exist (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal void SetCondition(string name, bool value, string setBy)
    {
        using Scope scope = Enter();
        Service setter = Find(setBy);
        if (_setters.GetValueOrDefault(name) != setter) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"The service '{setBy}' does not declare that it sets the condition '{name}'.");
        if (setter.State is not (ServiceState.Starting or ServiceState.Ready)) return;
        if (value ? !_conditions.Add(name) : !_conditions.Remove(name)) return;
        if (!value) return;
        foreach (Service waiting in _services)
        {
            if (waiting.State == ServiceState.Waiting && waiting.Entry.Manifest.WaitFor.Contains(name)) PostLaunch(waiting);
        }
    }

    /// <summary>
    /// Starts a service by hand, and waits until it is ready. A service that has failed too often or waits for its next start starts at once, and its earlier failures are forgotten. Nothing
    /// happens when the service runs. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts.</param>
    /// <returns>A task that ends when the service is ready. It fails with the first failure, with <see cref="ServicesErrorCodes.StartFailed"/> and the reason, also when the service tries it again.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task StartAsync(string service, string by, CancellationToken cancellationToken = default)
    {
        using Scope scope = Enter();
        return StartAsync(Find(service), by, cancellationToken);
    }

    /// <summary>
    /// Stops a service by hand, whatever it does now. It starts again when somebody asks for it, also while it still stops. A service that has failed too often stays as it is. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait. The service still stops.</param>
    /// <returns>A task that ends when the process is gone. It fails with <see cref="JsonRpcErrorCodes.WrongState"/> and the reason when the process does not die.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task StopAsync(string service, CancellationToken cancellationToken = default)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        switch (found.State)
        {
            case ServiceState.Waiting or ServiceState.Backoff:
                SetState(found, ServiceState.Stopped);
                RaiseDown(found, StoppedReason);
                return Task.CompletedTask;
            case ServiceState.Failed when found.Instance is not null:
                return Task.FromException(CreateNotStopped(found.Refusal!));
            case ServiceState.Stopped or ServiceState.Failed:
                return Task.CompletedTask;
            case ServiceState.Starting or ServiceState.Ready:
                BeginStop(found, StoppedReason);
                break;
            case ServiceState.Stopping:
                // Somebody can wait for the start after this end, which does not happen now.
                if (found.Pending is not null || !found.Instance!.IsStopWanted) RaiseDown(found, StoppedReason);
                found.Instance!.IsStopWanted = true;
                found.Pending = null;
                break;
        }
        return (found.WhenStopped ??= CreateCompletion()).Task.WaitAsync(cancellationToken);
    }

    /// <summary>Stops a service by hand, starts it, and waits until it is ready. A service that does not run starts as with <see cref="StartAsync(string, string, CancellationToken)"/>. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>A task that ends when the new process is ready. It fails as the one of <see cref="StartAsync(string, string, CancellationToken)"/>.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task RestartAsync(string service, string by, CancellationToken cancellationToken = default)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        if (_stopping is null)
        {
            if (found.State is ServiceState.Starting or ServiceState.Ready) BeginStop(found, "It is started again by hand.", isRestart: true);
            if (found.State == ServiceState.Stopping)
            {
                found.Instance!.IsStopWanted = true;
                found.Pending = (StartReason.Hand, by);
            }
        }
        return StartAsync(found, by, cancellationToken);
    }

    /// <summary>
    /// Starts a service again after something has changed that a process only gets at its start, and waits until it is ready. A service that has failed starts too, because this can have been the
    /// reason. One that nobody needs does not start, and one that waits for a condition gets the change anyway. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who has changed it.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>A task that ends as the one of <see cref="RestartAsync"/>, or at once. It times out if the service cannot restart within a minute.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task RenewAsync(string service, string by, CancellationToken cancellationToken = default)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        bool isStopped = found.State is ServiceState.Stopped or ServiceState.Waiting || (found.State == ServiceState.Stopping && found.Instance!.IsStopWanted && found.Pending is null);
        // A start may wait indefinitely for a condition. A change that holds the gate cannot.
        return isStopped ? Task.CompletedTask : RestartAsync(service, by, cancellationToken).WaitAsync(TimeSpan.FromMinutes(1), _time);
    }

    /// <summary>
    /// Gets the process of a service that is ready, to give it a connection. A client whose service has none calls <see cref="Request(string, string, string)"/> and waits for
    /// <see cref="Ready"/> or <see cref="Down"/>, unless this gives a reason. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>The process, or <see langword="null"/>. Use it before the next <c>await</c>.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal IServiceProcess? GetReadyProcess(string service)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        return found.State == ServiceState.Ready ? found.Instance!.Process : null;
    }

    /// <summary>Gets whether the process of a service has not answered in time. It will be killed, and nobody should wait for anything that it still has to do. On the loop.</summary>
    /// <param name="service">The id of the service. One that <see cref="ChangePlan"/> has removed does not hang.</param>
    internal bool IsHanging(string service) => _byId.GetValueOrDefault(service)?.Instance is { IsHanging: true };

    /// <summary>Gets the state of all services, sorted by their id. On the loop.</summary>
    /// <returns>A new array.</returns>
    internal ServiceStatus[] List()
    {
        using Scope scope = Enter();
        return Array.ConvertAll(_services, GetStatus);
    }

    /// <summary>Tells why a service runs or does not run. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="waitingConnections">How many connections wait for the service. The manager does not know them.</param>
    /// <returns>What the manager knows about the service.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal ServiceExplanation Explain(string service, int waitingConnections)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        string[] waitsFor = found.State == ServiceState.Waiting ? Array.FindAll(found.Entry.Manifest.WaitFor, condition => !IsTrue(condition)) : [];
        DateTimeOffset? nextAttempt = found.State == ServiceState.Backoff ? GetTime(found.StateSince) + found.CurrentDelay : null;
        return new ServiceExplanation(GetStatus(found), found.Reason, found.RequestedBy, waitsFor, waitingConnections, found.LastFailure, nextAttempt);
    }

    /// <summary>Gets how the services started. On the loop.</summary>
    /// <returns>For each service that was asked for: the first request, its first process, and when it was ready for the first time.</returns>
    internal BootTrace GetBootTrace()
    {
        using Scope scope = Enter();
        return new BootTrace(_target ?? string.Empty, [.. _trace.Select(service => service.Trace!)]);
    }

    /// <summary>Tells whether the services that the target requires are ready, for the decision of PID 1 about this generation. On the loop.</summary>
    /// <returns>The state now. <see cref="Changed"/> tells when to ask again.</returns>
    internal TargetStatus GetTargetStatus()
    {
        using Scope scope = Enter();
        if (_target is null) return default;
        bool isReady = true;
        foreach (string id in Plan.Targets[_target].Required)
        {
            Service service = _byId[id];
            isReady &= service.State == ServiceState.Ready;
            if (FindObstacle(service, []) is { } obstacle) return new TargetStatus(false, id, obstacle);
        }
        return new TargetStatus(isReady, null, null);
    }

    /// <summary>
    /// Kills all processes that still exist, ends all calls that wait, and ends the loop. After <see cref="StopAllAsync"/>, only processes that do not die are left. From any other thread than the
    /// loop, also more than once.
    /// </summary>
    /// <returns>A task that ends with the loop. A process that ends later is not disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Loop.IsCurrent) throw new InvalidOperationException("The loop cannot wait for its own end.");
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            await Loop.InvokeAsync(() =>
            {
                using Scope scope = Enter();
                BeginStopAll([], keepsLog: false);
                FinishStopAll();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            Loop.Stop();
        }
        await Loop.Ended.ConfigureAwait(false);
    }

    private Task StartAsync(Service service, string by, CancellationToken cancellationToken, bool hasWaiters = false)
    {
        if (service.State == ServiceState.Ready) return Task.CompletedTask;
        if (Request(service, StartReason.Hand, by) is { } refusal)
        {
            // A replacement may already have clients waiting for it. No launch will tell them about this refusal.
            if (hasWaiters) RaiseDown(service, refusal);
            return Task.FromException(CreateNotStarted(refusal));
        }
        return (service.WhenReady ??= CreateCompletion()).Task.WaitAsync(cancellationToken);
    }

    private string? Request(Service service, string reason, string by)
    {
        if (_stopping is not null) return MachineStopsReason;
        Want(service, reason, by);
        RequestSetters(service, []);
        return FindObstacle(service, []);
    }

    /// <summary>Notes that a service has to run, if nothing starts it already.</summary>
    private void Want(Service service, string reason, string by)
    {
        bool isByHand = reason == StartReason.Hand;
        switch (service.State)
        {
            case ServiceState.Stopped when service.IsChanging:
                service.Pending ??= (reason, by);
                break;
            case ServiceState.Stopped:
            case ServiceState.Backoff when isByHand:
            // A process that does not die keeps its device, so there is no second one.
            case ServiceState.Failed when isByHand && service.Instance is null:
                BeginStart(service, reason, by);
                break;
            // After a failure, the service starts again by itself. Only a person does not want to wait for the delay.
            case ServiceState.Stopping when isByHand || service.Instance!.IsStopWanted:
                service.Pending ??= (reason, by);
                break;
        }
    }

    private void BeginStart(Service service, string reason, string by)
    {
        if (reason == StartReason.Hand) service.ForgetFailures();
        service.Reason = reason;
        service.RequestedBy = by;
        if (service.Trace is null)
        {
            service.Trace = new ServiceTrace(service.Id, reason, by, GetMicroseconds(), null, null);
            _trace.Add(service);
        }
        EnterWaiting(service);
    }

    /// <summary>Lets the service start as soon as its conditions are true. The caller then calls <see cref="RequestSetters"/>.</summary>
    private void EnterWaiting(Service service)
    {
        SetState(service, ServiceState.Waiting);
        PostLaunch(service);
    }

    /// <summary>Starts a service whose conditions are true, but later: so a caller of a member has its result before anything happens, and the loop does other things between two starts.</summary>
    private void PostLaunch(Service service)
    {
        // A service can change its condition as often as it likes, so the callbacks must not add up.
        if (service.IsLaunchPosted) return;
        service.IsLaunchPosted = true;
        Loop.Post(OnLaunchPosted, service);
    }

    private void OnLaunchPosted(object? state)
    {
        using Scope scope = Enter();
        var service = (Service)state!;
        service.IsLaunchPosted = false;
        if (service.State == ServiceState.Waiting && Array.TrueForAll(service.Entry.Manifest.WaitFor, IsTrue)) Prepare(service);
    }

    /// <summary>Asks for the services that set what a service waits for, and for those that these wait for.</summary>
    private void RequestSetters(Service service, HashSet<Service> visited)
    {
        if (service.State != ServiceState.Waiting || !visited.Add(service)) return;
        foreach (string condition in service.Entry.Manifest.WaitFor)
        {
            if (IsTrue(condition) || !_setters.TryGetValue(condition, out Service? setter)) continue;
            Want(setter, StartReason.Demand, service.Id);
            RequestSetters(setter, visited);
        }
    }

    /// <summary>Finds why a service will not start, although it should. <see langword="null"/> means that it runs, or that something that still happens can make it start.</summary>
    private string? FindObstacle(Service service, HashSet<Service> path)
    {
        if (service.State == ServiceState.Failed) return service.Refusal;
        if (service.State != ServiceState.Waiting) return null;

        // The builder refuses such an image. A plan that comes from elsewhere must not let anybody wait for ever.
        if (!path.Add(service)) return "Services wait for each other.";
        foreach (string condition in service.Entry.Manifest.WaitFor)
        {
            if (FindObstacle(condition, path) is { } reason) return reason;
        }
        path.Remove(service);
        return null;
    }

    /// <summary>Finds why a condition will not become true. <see langword="null"/> means that it is true, or can still become true.</summary>
    private string? FindObstacle(string condition, HashSet<Service> path)
    {
        if (IsTrue(condition)) return null;
        if (!_setters.TryGetValue(condition, out Service? setter)) return $"It waits for the condition '{condition}', which no service sets.";
        string? reason = setter is { State: ServiceState.Stopped, Pending: null, IsChanging: false } ? StoppedReason : FindObstacle(setter, path);
        return reason is null ? null : DescribeWait(condition, setter, reason);
    }

    /// <summary>Gets whether a condition is true, and stays so as far as the manager knows: the service that has set it does not end at the moment.</summary>
    private bool IsTrue(string condition) => _conditions.Contains(condition) && _setters[condition].State is ServiceState.Starting or ServiceState.Ready;

    /// <summary>
    /// Ends everything that waits for the start of a service: the calls by hand, the connections (with <see cref="Down"/>), and the same for each service that waits for a condition of this one.
    /// The caller has changed the state before.
    /// </summary>
    private void RaiseDown(Service service, string reason) => RaiseDown(service, reason, []);

    private void RaiseDown(Service service, string reason, HashSet<Service> visited)
    {
        if (!visited.Add(service)) return;
        if (service.WhenReady is { } whenReady)
        {
            service.WhenReady = null;
            Fail(whenReady, CreateNotStarted(reason));
        }
        _notices.Enqueue(new Notice(service, null, reason));

        // Also for a condition that is still true: it ends with the process.
        foreach (Service waiting in _services)
        {
            if (waiting.State != ServiceState.Waiting) continue;
            if (Array.Find(waiting.Entry.Manifest.WaitFor, condition => _setters.GetValueOrDefault(condition) == service) is { } condition)
                RaiseDown(waiting, DescribeWait(condition, service, reason), visited);
        }
    }

    private static string DescribeWait(string condition, Service setter, string reason) => $"It waits for the condition '{condition}' of the service '{setter.Id}': {reason}";

    /// <summary>Changes the state. The timer of the previous state has no meaning anymore.</summary>
    private void SetState(Service service, ServiceState state)
    {
        service.Timer?.Cancel();
        service.Timer = null;
        service.State = state;
        service.StateSince = _time.GetTimestamp();
        if (state != ServiceState.Failed) service.Refusal = null;
        _hasChanged = true;
    }

    private Service Find(string id) => _byId.GetValueOrDefault(id) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The image has no service '{id}'.");

    private ServiceStatus GetStatus(Service service) => new(service.Id, service.Entry.Manifest.Version, service.State, GetTime(service.StateSince), service.Instance?.ProcessId, service.Restarts);

    /// <summary>Converts a timestamp when somebody asks, and not before: the clock of the machine can be wrong until the network has corrected it.</summary>
    private DateTimeOffset GetTime(long timestamp) => _time.GetUtcNow() - _time.GetElapsedTime(timestamp);

    private long GetMicroseconds() => _time.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMicrosecond;

    private static JsonRpcException CreateNotStarted(string reason) => new(ServicesErrorCodes.StartFailed, reason);

    private static JsonRpcException CreateNotStopped(string reason) => new(JsonRpcErrorCodes.WrongState, reason);

    private static TaskCompletionSource CreateCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Fail(TaskCompletionSource completion, Exception exception)
    {
        completion.SetException(exception);

        // Those who waited can all have given up.
        _ = completion.Task.Exception;
    }

    /// <summary>Begins a member or a callback. At the end of the outermost one, when everything is consistent, the events are raised.</summary>
    private Scope Enter()
    {
        if (!Loop.IsCurrent) throw new InvalidOperationException($"The {nameof(ServiceManager)} can only be used on its loop.");
        _depth++;
        return new Scope(this);
    }

    private void Exit()
    {
        // What a handler changes is told after all handlers know what was before.
        if (--_depth > 0 || _isNotifying) return;
        _isNotifying = true;
        while (true)
        {
            if (_notices.TryDequeue(out Notice notice))
            {
                if (notice.Process is { } process) Notify(notice.IsReady ? Ready : Launched, handler => handler(notice.Service.Id, process));
                else Notify(Down, handler => handler(notice.Service.Id, notice.Reason!));
            }
            else if (_hasChanged)
            {
                _hasChanged = false;
                Notify(Changed, static handler => handler());
            }
            else
            {
                break;
            }
        }
        _isNotifying = false;
    }

    private static void Notify<T>(T? handlers, Action<T> call) where T : Delegate
    {
        foreach (T handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                call(handler);
            }
            catch (Exception exception)
            {
                Log.Error(exception, "A handler of an event of the services failed.");
            }
        }
    }

    private readonly ref struct Scope(ServiceManager manager)
    {
        public void Dispose() => manager.Exit();
    }

    /// <summary>An event that is raised at the end of the change: a process that was started or is ready, or down with a reason.</summary>
    private readonly record struct Notice(Service Service, IServiceProcess? Process, string? Reason, bool IsReady = false);

    /// <summary>What the manager knows about a service of the plan.</summary>
    private sealed class Service(ServiceEntry entry, long since)
    {
        internal ServiceEntry Entry = entry;
        internal ServiceState State;
        internal long StateSince = since;

        /// <summary>The timer of the state: whatever the service waits for, there is one limit at a time.</summary>
        internal LoopTimer? Timer;

        /// <summary>The process, until the kernel has removed it.</summary>
        internal Instance? Instance;

        /// <summary>Whether the loop still comes to the callback that starts the service.</summary>
        internal bool IsLaunchPosted;

        /// <summary>What the launcher prepares for the next process, until it has ended. There is one at a time, also for another version of the service.</summary>
        internal Task? Preparing;

        /// <summary>The start that follows the end of the process, or <see cref="ChangePlan"/>.</summary>
        internal (string Reason, string By)? Pending;

        /// <summary>It does not start before <see cref="ChangePlan"/> or <see cref="StartChangedAsync"/>.</summary>
        internal bool IsChanging;

        /// <summary>The settings that the next process tries, or <see langword="null"/> for the saved ones.</summary>
        internal ServiceTrial? Trial;

        internal string? Reason;
        internal string? RequestedBy;
        internal string? LastFailure;

        /// <summary>Why nobody can start it, in the state <see cref="ServiceState.Failed"/>.</summary>
        internal string? Refusal;

        /// <summary>When it has failed, for as long as this counts.</summary>
        internal readonly List<long> Failures = [];

        /// <summary>How often it has failed since a process has last answered. A service that hangs at each start fails too slowly for <see cref="Failures"/>.</summary>
        internal int FailuresInARow;
        internal TimeSpan NextDelay;
        internal TimeSpan CurrentDelay;
        internal bool HasFailed;
        internal int Attempts;
        internal int Restarts;
        internal ServiceTrace? Trace;

        // All callers of StartAsync or StopAsync share one, so that nothing is left of those who give up.
        internal TaskCompletionSource? WhenReady;
        internal TaskCompletionSource? WhenStopped;

        internal string Id => Entry.Id;

        /// <summary>Lets it fail as often as at its first start.</summary>
        internal void ForgetFailures()
        {
            Failures.Clear();
            FailuresInARow = 0;
        }
    }

    /// <summary>A timer whose callback runs on the loop, whatever thread the clock uses. It is only used on the loop.</summary>
    private sealed class LoopTimer
    {
        private readonly ServiceManager _manager;
        private readonly Action _callback;
        private readonly ITimer _timer;
        private bool _isCancelled;

        internal LoopTimer(ServiceManager manager, TimeSpan delay, Action callback)
        {
            _manager = manager;
            _callback = callback;
            _timer = manager._time.CreateTimer(static state =>
            {
                var timer = (LoopTimer)state!;
                timer._manager.Loop.Post(static state => ((LoopTimer)state!).Fire(), timer);
            }, this, delay, Timeout.InfiniteTimeSpan);
        }

        /// <summary>Ends the timer. The callback does not run afterwards, also when the time is already over.</summary>
        internal void Cancel()
        {
            _isCancelled = true;
            _timer.Dispose();
        }

        private void Fire()
        {
            if (_isCancelled) return;
            Cancel();
            using Scope scope = _manager.Enter();
            _callback();
        }
    }
}

/// <summary>Whether the services that a target requires are ready.</summary>
/// <param name="IsReady">Whether all of them are ready now.</param>
/// <param name="FailedService">The first one that will not start without help, or <see langword="null"/>.</param>
/// <param name="Reason">Why it does not start.</param>
internal readonly record struct TargetStatus(bool IsReady, string? FailedService, string? Reason);
