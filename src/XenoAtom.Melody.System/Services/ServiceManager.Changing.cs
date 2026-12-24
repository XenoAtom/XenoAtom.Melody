// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// Other versions of the services, while the machine runs.
internal sealed partial class ServiceManager
{
    /// <summary>
    /// Stops a service, so that <see cref="ChangePlan"/> can replace it, or <see cref="StartChangedAsync"/> can start it with other settings. It does not start before that. Whoever asks for it meanwhile
    /// waits for the process that comes then. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>A task that ends when the process is gone. It fails as the one of <see cref="StopAsync"/>. <see cref="ChangePlan"/> has to follow then too, with the plan from before, or <see cref="StartChangedAsync"/>.</returns>
    /// <exception cref="JsonRpcException">The image has no such service (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal Task StopToChangeAsync(string service)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        found.IsChanging = true;
        Task stopped = StopAsync(service);

        // Its failures are those of a version that will be gone. While it is here, a start by hand would not wait.
        if (found is { State: ServiceState.Failed, Instance: null }) SetState(found, ServiceState.Stopped);
        return stopped;
    }

    /// <summary>
    /// Replaces the plan and the policy. A service whose <see cref="ServiceEntry"/> is not the same object anymore, or that is gone, must not run. A changed one has no failures yet. It only starts
    /// when somebody has asked for it since <see cref="StopToChangeAsync"/>, or when another service waits for a condition that it sets. On the loop.
    /// </summary>
    /// <param name="plan">The plan. Its targets have the same names as before.</param>
    /// <param name="policy">The policy.</param>
    /// <exception cref="InvalidOperationException">A service that changes still runs. Then nothing has changed.</exception>
    internal void ChangePlan(BootPlan plan, ServicePolicy policy)
    {
        using Scope scope = Enter();
        Service[] changed = Array.FindAll(_services, service => !ReferenceEquals(plan.Find(service.Id), service.Entry));
        if (Array.Find(changed, static service => service.State is not (ServiceState.Stopped or ServiceState.Failed) || service.Instance is not null) is { } running)
            throw new InvalidOperationException($"{running.Id} cannot be replaced while it runs.");

        // Before the change, because those that wait for a condition of the service learn it too.
        foreach (Service removed in changed.Where(service => plan.Find(service.Id) is null))
        {
            removed.Pending = null;
            RaiseDown(removed, "It was removed.");
        }
        UsePlan(plan, policy);
        _hasChanged = true;

        // They have asked for the service before the change. Without another request, a required one would count as failed, and System would end.
        foreach (Service waiting in Array.FindAll(_services, static service => service.State == ServiceState.Waiting))
        {
            foreach (string condition in waiting.Entry.Manifest.WaitFor)
            {
                if (_setters.TryGetValue(condition, out Service? setter) && setter.IsChanging) Want(setter, StartReason.Demand, waiting.Id);
            }
        }

        // First all states, as in StartTarget.
        Service[] wanted = Array.FindAll(_services, static service => service is { IsChanging: true, State: ServiceState.Stopped, Pending: not null });
        foreach (Service service in _services) service.IsChanging = false;
        if (_stopping is not null) return;
        foreach (Service service in wanted)
        {
            (string reason, string by) = service.Pending!.Value;
            service.Pending = null;
            BeginStart(service, reason, by);
        }
        foreach (Service service in wanted) GoOnWaiting(service);
    }

    [MemberNotNull(nameof(Plan), nameof(Policy))]
    private void UsePlan(BootPlan plan, ServicePolicy policy)
    {
        Plan = plan;
        Policy = policy;
        _services = [.. plan.Services.OrderBy(static entry => entry.Id, StringComparer.Ordinal).Select(entry => Use(entry, _byId.GetValueOrDefault(entry.Id)))];
        _byId.Clear();
        _setters.Clear();
        foreach (Service service in _services)
        {
            _byId.Add(service.Id, service);
            foreach (string condition in service.Entry.Manifest.Sets) _setters.TryAdd(condition, service);
        }
    }

    private Service Use(ServiceEntry entry, Service? service)
    {
        if (service is null) return new Service(entry, _time.GetTimestamp());
        if (ReferenceEquals(service.Entry, entry)) return service;

        // The same object, so that the trace of the boot still has it once.
        service.Entry = entry;
        service.ForgetFailures();
        service.HasFailed = false;
        service.Restarts = 0;
        service.LastFailure = null;
        SetState(service, ServiceState.Stopped);
        return service;
    }
}
