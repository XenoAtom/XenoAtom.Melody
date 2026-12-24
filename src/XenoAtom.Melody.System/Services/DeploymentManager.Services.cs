// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// Another version of a service.
internal sealed partial class DeploymentManager
{
    // A door can fail while another change has the gate. It waits here without ending System.
    private readonly Dictionary<string, ServiceEntry> _doorsToRestore = [];

    private async Task<string?> DeployServiceAsync(Deployment deployment, DeploymentRequest request)
    {
        // Before the copy, because the memory was counted without what is left of earlier ones.
        await _storage.CleanServicesAsync(GetUsedFolders());
        string folder = await _storage.WriteServiceAsync(deployment.Target, deployment.Number, request.Files, _machine.OpenFileAsync);
        ServiceManifest manifest = ServiceManifest.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, ServiceManifest.FileName)));
        if (DeploymentCheck.FindManifestProblem(request, manifest) is { } mistake) return mistake;
        if (_installed.Plan.Find(manifest.Id)?.FindRiskProblem(manifest) is { } risk) return new PlanError(PlanError.WrongSetting, risk).ToString();
        if (DeploymentPlan.Create(_installed, Current, new ServiceEntry { Path = folder, Manifest = manifest }) is not { } plan)
            return $"No user is free for a service that the image does not have. There are those from {DeploymentPlan.FirstUid} to {DeploymentPlan.LastUid}. Remove a deployed service, or add this one to the image.";
        deployment.State.Value = deployment.State.Value with { MissingGrant = plan.MissingGrant };
        return plan.FindProblem() ?? await ReplaceAsync(deployment, plan);
    }

    private async Task<string?> RemoveServiceAsync(Deployment deployment)
    {
        DeploymentPlan plan = DeploymentPlan.Restore(_installed, Current, deployment.Target);
        return plan.FindProblem() ?? await ReplaceAsync(deployment, plan);
    }

    /// <summary>Changes the service of a deployment to the one of another plan. When that one does not work, everything is as before.</summary>
    private async Task<string?> ReplaceAsync(Deployment deployment, DeploymentPlan plan)
    {
        DeploymentPlan before = Current;
        ServiceState state = GetState(deployment.Target);
        SetStep(deployment, StoppingStep);
        if (await StopAsync(deployment.Target) is { } problem)
        {
            Use(before);
            return $"The version that runs now does not end, so no other one can start: {problem}";
        }

        SetStep(deployment, StartingStep);
        deployment.Since = Uptime;
        _development.Prepare(deployment.Target, deployment.Launch);
        Use(plan);
        if (await StartAsync(deployment) is not { } error) return null;

        deployment.IsGoingBack = true;
        SetStep(deployment, UndoingStep);
        if (await StopAsync(deployment.Target) is { } hangs)
        {
            Use(Current);
            return $"{error}\nThe version from before is not back, because the new one does not end: {hangs} Start the machine again.";
        }
        deployment.Until = Uptime;
        _development.Prepare(deployment.Target, null);
        Use(before);
        if (state is ServiceState.Stopped or ServiceState.Failed) return error;

        // One that was not ready can still have waited for something, so it does not have to be ready now either.
        Task<string?> isBack = StartOnceAsync(deployment, deployment.Target);
        return state == ServiceState.Ready && await isBack is { } again ? $"{error}\nThe version from before does not start either: {again}" : error;
    }

    /// <summary>Starts the new version, and waits until it is sure that it works.</summary>
    /// <returns>Why it does not, or <see langword="null"/>.</returns>
    private async Task<string?> StartAsync(Deployment deployment)
    {
        if (_manager.Plan.Find(deployment.Target) is not { } service || (IsApp(service.Id) && !IsDeployed(service.Id) && !_manager.IsInTarget(service.Id)))
        {
            // It was removed, and the machine is ready without it. An installed app starts for somebody who wants to use it, and not because another version of it was tried.
            deployment.ReadyAt = Uptime;
        }
        else
        {
            if (await StartOnceAsync(deployment, deployment.Target) is { } reason) return reason;
            SetStep(deployment, WatchingStep);
            await WaitAsync(Task.WhenAny(deployment.Down.Task, deployment.Replaced.Task), deployment.ReadyAt!.Value + WatchTime - Uptime);
            if (deployment.Down.Task.IsCompleted && await deployment.Down.Task is { } failure) return $"It was ready, and then failed: {failure}";
        }
        if (!s_doors.Contains(deployment.Target)) return null;

        SetStep(deployment, ConfirmingStep);
        await WaitAsync(Task.WhenAny(deployment.Confirmed.Task, deployment.Ended.Task), GetConfirmTime(deployment));
        if (deployment.Confirmed.Task.IsCompleted) return null;
        return deployment.Ended.Task.IsCompleted ? $"It was ready, and then failed: {await deployment.Ended.Task}" : NotConfirmed;
    }

    private static string NotConfirmed => $"The PC has not confirmed within {ConfirmTimeout.TotalSeconds:0} seconds that it still reaches the machine.";

    private TimeSpan GetConfirmTime(Deployment deployment) => deployment.ReadyAt!.Value + ConfirmTimeout - Uptime;

    /// <summary>Starts a service of the plan that runs now, and waits until it is ready.</summary>
    /// <returns>Why it is not ready in time, or <see langword="null"/>.</returns>
    private async Task<string?> StartOnceAsync(Deployment deployment, string service)
    {
        try
        {
            await _manager.StartAsync(service, deployment.Set is null ? $"deployment {deployment.Number}" : $"the set {deployment.Number}").WaitAsync(StartTimeout, _time);
            return null;
        }
        catch (TimeoutException)
        {
            string[] waitsFor = _manager.Explain(service, 0).WaitsFor;
            return $"It was not ready after {StartTimeout.TotalSeconds:0} seconds{(waitsFor.Length > 0 ? $", because it waits for {string.Join(" and ", waitsFor)}" : string.Empty)}.";
        }
        catch (JsonRpcException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>Stops a service before <see cref="Use"/>, which has to follow in any case.</summary>
    /// <returns>Why it still runs, or <see langword="null"/>.</returns>
    private async Task<string?> StopAsync(string service)
    {
        if (_manager.Plan.Find(service) is null) return null;
        try
        {
            await _manager.StopToChangeAsync(service);
            return null;
        }
        catch (JsonRpcException exception)
        {
            return exception.Message;
        }
    }

    private void Use(DeploymentPlan plan) => _manager.ChangePlan(plan.Plan, plan.Policy);

    /// <summary>Finds out to whom the settings of a service belong. What the PC has deployed does not get those of a service that is not installed, whatever its name is.</summary>
    /// <param name="service">The id of the service.</param>
    internal SettingsOwner FindSettingsOwner(string service)
    {
        // A replacement keeps the settings of the image. Its own signer still determines its rights.
        string? owner = Packages.Image.Find(service) is not null ? ServiceRule.ImageSigner : _installed.Plan.Find(service) is null ? null : _installed.Policy.Find(service)?.Signer;
        return new SettingsOwner(owner, IsDeployed(service));
    }

    private bool IsDeployed(string service) => _manager.Plan.Find(service) is { } entry && IsDeployed(entry);

    private bool IsDeployed(ServiceEntry entry) => !ReferenceEquals(entry, _installed.Plan.Find(entry.Id));

    private bool IsApp(string service) => _manager.Plan.Find(service)?.Manifest.Kind == ServiceKind.App;

    private string[] GetUsedFolders() => Array.ConvertAll(_manager.Plan.Services, static service => service.Path);

    private ServiceState GetState(string service) => _manager.Plan.Find(service) is null ? ServiceState.Stopped : _manager.Explain(service, 0).Status.State;

    private void OnReady(string service, IServiceProcess process)
    {
        // Here, because the next message can already be the confirmation. A set is ready with the last of its services.
        if (GetRunning(service) is { IsReady: false } deployment && (deployment.Set is null || (deployment.Starting.Remove(service) && deployment.Starting.Count == 0))) deployment.ReadyAt = Uptime;
    }

    private void OnDown(string service, string reason)
    {
        // An app may end when it has nothing more to do: only the end of its process tells whether it has failed.
        if (IsApp(service) || GetRunning(service) is not { } deployment || (deployment.Set is null ? !deployment.IsReady : deployment.Starting.Contains(service))) return;
        if (deployment.Set is not null) deployment.Component ??= service;
        deployment.Down.TrySetResult(reason);
    }

    private void OnChanged()
    {
        if (_running is { IsReady: true } deployment)
        {
            foreach (string service in deployment.Services)
            {
                if (GetRunning(service) is null) continue;
                ServiceExplanation now = _manager.Explain(service, 0);

                // An app may end when it has nothing more to do. It closes its connection first, and only the end of its process tells whether it has failed. In a set, an app that has
                // ended by itself must not end the watch of the other services.
                if (IsApp(service) && now.Status.State is not (ServiceState.Ready or ServiceState.Stopping) && (deployment.Set is null || now.LastFailure is not null))
                {
                    if (deployment.Set is not null) deployment.Component ??= service;
                    deployment.Down.TrySetResult(now.LastFailure);
                }
                if (now.Status.State != ServiceState.Failed) continue;
                deployment.Ended.TrySetResult(now.LastFailure ?? "It is not started again.");

                // It is undone now. At once, before anybody ends System because of the failed service.
                _ = StopAsync(service);
            }
        }
        CheckTrial();
        CheckDoors();
    }

    /// <summary>Gets whether a deployment or a set changes a service, or has to wait before it does. It can be stopped for a moment then.</summary>
    internal bool IsReplacing(string service) => (_running is { Kind: DeploymentKind.Service } deployment && deployment.Services.Contains(service)) || _doorsToRestore.ContainsKey(service);

    /// <summary>Gets the deployment whose new version is the service now.</summary>
    private Deployment? GetRunning(string service) => _running is { Kind: DeploymentKind.Service, Since: not null, IsGoingBack: false, IsFinishing: false } deployment && deployment.Services.Contains(service) ? deployment : null;

    /// <summary>
    /// When a deployed service without which no PC reaches the machine has failed for good, nobody could deploy anything else. So the installed one returns. Another service stays as it is, because
    /// the developer wants to see it.
    /// </summary>
    private void CheckDoors()
    {
        foreach (string service in s_doors)
        {
            ServiceEntry? entry = _manager.Plan.Find(service);

            // A new deployment can take the gate before this callback runs. Only restore the version that failed.
            if (_gate.Busy is null && !ReferenceEquals(_doorsToRestore.GetValueOrDefault(service), entry)) _doorsToRestore.Remove(service);
            if (entry is null || !IsDeployed(entry)) continue;
            ServiceExplanation now = _manager.Explain(service, 0);

            // A process that hangs in the kernel still has its port.
            if (!_doorsToRestore.ContainsKey(service) && now.Status is not { State: ServiceState.Failed, ProcessId: null }) continue;
            if (_gate.Busy is not null)
            {
                if (GetRunning(service) is null && now.Status is { State: ServiceState.Failed, ProcessId: null })
                {
                    // Clear the fatal state before SystemReporter sees it. The other change must end before this one changes the plan. The gate then calls this again.
                    _doorsToRestore[service] = entry;
                    _ = StopAsync(service);
                }
                continue;
            }
            _doorsToRestore.Remove(service);
            Deployment? deployment = _deployments.FindLast(deployment => deployment.Target == service && deployment.State.Value.Result == DeploymentResult.Done);
            if (deployment is null) deployment = Begin(DeploymentKind.Service, service, SystemContracts.Provider);
            else Enter(deployment, DeployErrorCodes.Busy);
            _ = RunAsync(deployment, () => OpenDoorAsync(deployment, now.LastFailure));
            return;
        }
    }

    private async Task<string?> OpenDoorAsync(Deployment deployment, string? reason)
    {
        deployment.IsGoingBack = true;
        deployment.Until = Uptime;
        SetStep(deployment, UndoingStep);
        string error = $"It worked at first, and has failed later: {reason}";

        // At once, before anybody ends System because of the failed service. The plan is not checked: another deployed service can miss something now, but the machine can be reached.
        Task<string?> stopped = StopAsync(deployment.Target);
        if (await stopped is { } problem)
        {
            Use(Current);
            return $"{error}\nThe installed version is not back: {problem}";
        }
        Use(DeploymentPlan.Restore(_installed, Current, deployment.Target));
        if (_manager.Plan.Find(deployment.Target) is null) return $"{error}\nThe image does not have this service, so it is gone.";
        return await StartOnceAsync(deployment, deployment.Target) is { } again ? $"{error}\nThe installed version does not start either: {again}" : $"{error}\nThe installed version runs again, so that the machine can be reached.";
    }
}
