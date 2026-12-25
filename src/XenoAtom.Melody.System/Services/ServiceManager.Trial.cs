// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// One process of a service with settings that are not saved. When it fails, the service does not start again by itself, and this is no failure for which System ends: whoever tries the settings starts the
/// service with the saved ones.
/// </summary>
/// <remarks>It is only used on the loop of the <see cref="ServiceManager"/>. It belongs to one process at most, so no other one ever gets its settings.</remarks>
/// <param name="getSettings">Gives the settings to the process at its start, as <see cref="ServiceManager.GetSettings"/>, or <see langword="null"/> for <see cref="ServiceManager.BeginTrial"/>.</param>
internal sealed class ServiceTrial(Func<ServiceEntry, IMelodyProcess, Task<Dictionary<string, string>>>? getSettings = null)
{
    private readonly TaskCompletionSource<string> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets what gives the settings to the process.</summary>
    internal Func<ServiceEntry, IMelodyProcess, Task<Dictionary<string, string>>>? GetSettings => getSettings;

    /// <summary>Gets the timestamp of the moment when the process was ready with the settings, or <see langword="null"/> before it.</summary>
    internal long? ReadyAt { get; set; }

    /// <summary>Gets why the trial has failed. The task ends with the first failure or with the end of the process, also when somebody has asked for it.</summary>
    internal Task<string> Failed => _failed.Task;

    /// <summary>Notes a failure. Only the first one counts.</summary>
    internal void Fail(string reason) => _failed.TrySetResult(reason);
}

// A process with settings that are not saved.
internal sealed partial class ServiceManager
{
    /// <summary>
    /// Starts a service after <see cref="StopToChangeAsync"/> when only its settings are others, and waits until it is ready. Whoever has asked for the service meanwhile gets this process. It has to
    /// follow each <see cref="StopToChangeAsync"/> that <see cref="ChangePlan"/> does not follow, also when that one has failed: until then the service does not start. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="trial">The settings of this start, or <see langword="null"/> for the saved ones.</param>
    /// <returns>A task that ends when the service is ready. It fails as the one of <see cref="StartAsync(string, string, CancellationToken)"/>, also at once when the process from before still exists.</returns>
    internal Task StartChangedAsync(string service, string by, ServiceTrial? trial = null)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        bool hasWaiters = found.Pending is not null;
        found.IsChanging = false;
        found.Pending = null;
        found.Trial = trial;
        return StartAsync(found, by, CancellationToken.None, hasWaiters);
    }

    /// <summary>Begins a trial in the process that runs: from now on, it uses settings that are not saved. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="process">The process.</param>
    /// <param name="trial">The trial.</param>
    /// <returns><see langword="false"/> when this is not the process of the service any more, or it does not work.</returns>
    internal bool BeginTrial(string service, IMelodyProcess process, ServiceTrial trial)
    {
        using Scope scope = Enter();
        if (FindReady(service, null) is not { } instance || instance.Process.Control != process) return false;
        instance.Trial = trial;
        return true;
    }

    /// <summary>Ends pending requests when recovery takes too long. The start itself can still finish, for example after a slow disk answers.</summary>
    internal void EndWaitForRecovery(string service, Task start, string reason)
    {
        using Scope scope = Enter();
        Service found = Find(service);
        if (found.WhenReady?.Task == start) RaiseDown(found, reason);
    }

    /// <summary>Gets whether the process of a trial is ready, and nothing has asked for its end. On the loop.</summary>
    internal bool IsReady(string service, ServiceTrial trial)
    {
        using Scope scope = Enter();
        return FindReady(service, trial) is not null;
    }

    /// <summary>Ends a trial whose settings are saved: from now on, its process is like each other one, and starts again after a failure. On the loop.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="trial">The trial.</param>
    /// <returns>The process, or <see langword="null"/> when it does not work any more. Then <see cref="StopToChangeAsync"/> and <see cref="StartChangedAsync"/> have to follow.</returns>
    internal IServiceProcess? EndTrial(string service, ServiceTrial trial)
    {
        using Scope scope = Enter();
        if (FindReady(service, trial) is not { } instance) return null;
        instance.Trial = null;
        return instance.Process;
    }

    private Instance? FindReady(string service, ServiceTrial? trial) =>
        _stopping is null && Find(service) is { State: ServiceState.Ready, Instance: { IsStopWanted: false, Failure: null } instance } && instance.Trial == trial ? instance : null;

    /// <summary>The trial has failed. Nothing starts the service before <see cref="StartChangedAsync"/>.</summary>
    private static void FailTrial(Service service, ServiceTrial trial, string reason)
    {
        Log.Warn($"{service.Id} has failed with settings on trial: {reason}");
        service.IsChanging = true;
        trial.Fail(reason);
    }

    /// <summary>The service is down after a trial.</summary>
    private void WaitForChange(Service service)
    {
        SetState(service, ServiceState.Stopped);
        service.IsChanging = true;

        // It ran before the trial, so it comes back also when nobody asks for it. Those that wait for one of its conditions go on waiting.
        service.Pending ??= (service.Reason!, service.RequestedBy!);
    }
}
