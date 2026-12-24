// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.SystemHost;

// The end of all services, before the machine is switched off.
internal sealed partial class ServiceManager
{
    private const string MachineStopsReason = "The machine stops.";

    private static readonly TimeSpan s_stopAllTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The log service gets the end of the time for itself. Otherwise two services that hang would also cost the messages that tell about it.</summary>
    private static readonly TimeSpan s_logServiceTime = TimeSpan.FromSeconds(2);

    private StopAll? _stopping;

    /// <summary>Gets whether System has begun to stop the services. On the loop.</summary>
    internal bool IsStopping => _stopping is not null;

    /// <summary>
    /// Gets or sets what tells whether a service still gets something that would be lost. It then stops later than its turn, but not later than after the time that all have together. When this
    /// changes, call <see cref="ReviewStop"/>. On the loop.
    /// </summary>
    internal Predicate<string> IsReceiving { get; set; } = static _ => false;

    /// <summary>Stops what <see cref="IsReceiving"/> has held back, if all services stop. On the loop.</summary>
    internal void ReviewStop()
    {
        using Scope scope = Enter();
        ContinueStopAll();
    }

    /// <summary>
    /// Stops all services, and starts none anymore. A service stops after those that use it, and services that do not use each other stop at the same time. The log service is the last one, and the
    /// crash service the one before. All
    /// calls that wait for a start end at once. Each service has 5 seconds, and all together have 10. On the loop.
    /// </summary>
    /// <param name="connections">The connections that are open now: the ids of the client and of the provider. Others than services of the plan are ignored.</param>
    /// <param name="keepsLog">
    /// Leaves the log service alone, because the boot goes on without this process. It would write into the log that the boot has ended. When it sees that this process is gone, it stores the last
    /// messages and ends by itself.
    /// </param>
    /// <param name="cancellationToken">Ends the time at once: what still runs is killed.</param>
    /// <returns>
    /// A task that ends when no process is left, or after 10 seconds. It never fails. Then all processes are at least killed, and the manager still sees their end. A second call gets the same task.
    /// </returns>
    internal Task StopAllAsync(IEnumerable<(string Client, string Provider)> connections, bool keepsLog, CancellationToken cancellationToken)
    {
        using Scope scope = Enter();
        StopAll stopping = BeginStopAll(connections, keepsLog);
        if (!stopping.IsOver && cancellationToken.CanBeCanceled)
        {
            // Not disposed: it costs nothing until the machine is off.
            cancellationToken.UnsafeRegister(static state => ((ServiceManager)state!).Loop.Post(static state =>
            {
                var manager = (ServiceManager)state!;
                using Scope scope = manager.Enter();
                manager.FinishStopAll();
            }, state), this);
        }
        return stopping.Completion.Task;
    }

    private sealed class StopAll(Dictionary<string, string[]> users, bool keepsLog)
    {
        /// <summary>For each service that runs, those that have to end before.</summary>
        internal readonly Dictionary<string, string[]> Users = users;
        internal readonly TaskCompletionSource Completion = CreateCompletion();
        internal readonly List<LoopTimer> Timers = [];
        internal bool IsOver;

        internal bool Includes(Service service) => !keepsLog || service.Id != ServiceStopOrder.LogService;
    }

    private StopAll BeginStopAll(IEnumerable<(string Client, string Provider)> connections, bool keepsLog)
    {
        if (_stopping is not null) return _stopping;
        Log.Info("All services stop.");
        string[] running = [.. _services.Where(static service => service.Instance is not null).Select(static service => service.Id)];
        _stopping = new StopAll(ServiceStopOrder.Create(Plan, running, connections), keepsLog);

        // What waits for a start ends now. First all states, because the end of one service is told to those that still wait for it.
        Service[] waiting = Array.FindAll(_services, static service => service.State is ServiceState.Waiting or ServiceState.Backoff or ServiceState.Stopping || service.Pending is not null);
        foreach (Service service in waiting)
        {
            service.Pending = null;
            if (service.Instance is { } instance) instance.IsStopWanted = true;
            else SetState(service, ServiceState.Stopped);
        }
        foreach (Service service in waiting) RaiseDown(service, MachineStopsReason);

        // Nobody uses a service that is not ready, so there is no order for it. Only the log service still gets the messages of all others.
        foreach (Service service in _services)
        {
            if (service.State != ServiceState.Starting) continue;
            if (service.Id == ServiceStopOrder.LogService) RaiseDown(service, MachineStopsReason);
            else BeginStop(service, MachineStopsReason);
        }

        _stopping.Timers.Add(new LoopTimer(this, s_stopAllTimeout - s_logServiceTime, () => KillAll(static service => service.Id != ServiceStopOrder.LogService)));
        _stopping.Timers.Add(new LoopTimer(this, s_stopAllTimeout, FinishStopAll));
        ContinueStopAll();
        return _stopping;
    }

    /// <summary>Stops the services whose users are gone. It is called each time when a process has ended or was killed.</summary>
    private void ContinueStopAll()
    {
        if (_stopping is not { IsOver: false } stopping) return;
        bool isLeft = false;
        foreach (Service service in _services)
        {
            if (service.Instance is null || service.State == ServiceState.Failed || !stopping.Includes(service)) continue;
            isLeft = true;
            if (service.State is ServiceState.Starting or ServiceState.Ready && Array.TrueForAll(stopping.Users[service.Id], id => IsGone(_byId[id])) && !IsReceiving(service.Id))
                BeginStop(service, MachineStopsReason);
        }
        if (!isLeft) FinishStopAll();

        // Not only when it has ended: a process that does not die must not take the time of the others.
        static bool IsGone(Service service) => service.Instance is not { IsKilled: false };
    }

    private void KillAll(Predicate<Service> filter)
    {
        // Until all are killed, none of them may count as one whose users are gone.
        Service[] services = Array.FindAll(_services, service => service.Instance is not null && filter(service));
        foreach (Service service in services)
        {
            Instance instance = service.Instance!;
            instance.IsStopWanted = true;
            if (service.State is not (ServiceState.Starting or ServiceState.Ready)) continue;
            SetState(service, ServiceState.Stopping);
            RaiseDown(instance, MachineStopsReason);
        }
        foreach (Service service in services) Kill(service.Instance!);
    }

    /// <summary>Kills what is left, and ends all calls that wait.</summary>
    private void FinishStopAll()
    {
        if (_stopping is not { IsOver: false } stopping) return;
        stopping.IsOver = true;
        foreach (LoopTimer timer in stopping.Timers) timer.Cancel();
        KillAll(stopping.Includes);
        foreach (Service service in _services)
        {
            if (service.WhenStopped is not { } whenStopped) continue;
            service.WhenStopped = null;
            Fail(whenStopped, CreateNotStopped("It was killed because the machine stops, and its process has not ended yet."));
        }
        stopping.Completion.SetResult();
    }
}
