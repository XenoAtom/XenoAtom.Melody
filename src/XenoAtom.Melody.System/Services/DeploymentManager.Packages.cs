// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// Another set of installed packages: several services at once, with the same rule as one deployed service.
internal sealed partial class DeploymentManager
{
    // The latest set that was applied, also when it is undone: a caller that has lost its connection asks again with the same set, and learns how it has ended.
    private Deployment? _lastSet;

    /// <summary>Gets the installed packages that run: the plan of the image with the set, without the services deployed from the PC.</summary>
    internal PackagePlan Packages { get; private set; }

    /// <summary>
    /// Replaces the installed packages. Only the services that differ stop and start. When one of them is not ready in time, or fails soon after, the set from before runs again. A service deployed from
    /// the PC stays, unless the set changes it or does not fit it: then nothing changes. On the loop.
    /// </summary>
    /// <param name="next">The plan of the new set.</param>
    /// <param name="owner">Who asks for it.</param>
    /// <returns>The state of the change, which goes on without the caller.</returns>
    /// <exception cref="JsonRpcException">Packages do not run in this mode (<see cref="JsonRpcErrorCodes.WrongState"/>), something else changes the services
    /// (<see cref="PackagesErrorCodes.Busy"/>), or the set changes a deployed service or does not fit it (<see cref="PackagesErrorCodes.Refused"/>).</exception>
    internal Watched<DeploymentState> Apply(PackagePlan next, string owner)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        // The same set with other packages left out is another change, such as after the setting strict.
        byte[] json = next.Set.ToJson();
        string[] leftOut = [.. next.LeftOut.Select(static package => package.Id)];
        if (_lastSet is { } last && last.Set!.ToJson().AsSpan().SequenceEqual(json) && last.LeftOut.SequenceEqual(leftOut)) return last.State;
        if (Busy is { } busy) throw new JsonRpcException(PackagesErrorCodes.Busy, busy);
        // Packages still names the old set while another one is watched. A restarted updater must wait before restoring it and deleting the uncommitted folders.
        if (Packages.Set.ToJson().AsSpan().SequenceEqual(json) && Packages.LeftOut.Select(static package => package.Id).SequenceEqual(leftOut))
            return new Watched<DeploymentState>(CreateState(next.Set, string.Empty) with { Result = DeploymentResult.Done });

        // Against the installed services: a deployed one differs from them, and stays unless the set changes it.
        DeploymentPlan before = Current;
        DeploymentPlan installed = Reuse(_installed, next.Installed, out string[] changed);
        DeploymentPlan plan = installed;
        var kept = new List<string>();
        foreach (ServiceEntry service in before.Plan.Services)
        {
            if (!IsDeployed(service.Id)) continue;
            if (changed.Contains(service.Id))
                throw new JsonRpcException(PackagesErrorCodes.Refused, $"A version of {service.Id} is deployed from the PC, and the set {next.Set.Number} changes this service. Bring the installed version back with 'melody undeploy {service.Id}' first.");
            plan = plan.Keep(before, service.Id);
            kept.Add(service.Id);
        }

        // The set was checked without the deployed services: one of them can offer a contract of a package, or use one that the set takes away.
        if (kept.Count > 0 && plan.FindErrors() is { Length: > 0 } errors)
        {
            string[] blamed = [.. errors.SelectMany(static error => error.Services).Where(kept.Contains).Distinct()];
            if (blamed.Length == 0) blamed = [.. kept];
            throw new JsonRpcException(PackagesErrorCodes.Refused, $"The set {next.Set.Number} does not fit the services deployed from the PC: {string.Join(' ', errors.Select(static error => error.ToString()))} " +
                $"Bring the installed versions back with {string.Join(" and ", blamed.Select(static id => $"'melody undeploy {id}'"))} first.");
        }

        // An app of no target starts for somebody who wants to use it, and not because a set has another version of it. The targets of the image do not change with a set.
        string[] started = [.. changed.Where(id => plan.Plan.Find(id) is { } service && (service.Manifest.Kind != ServiceKind.App || _manager.IsInTarget(id)))];
        var deployment = new Deployment(next.Set.Number, DeploymentKind.Service, changed.Length > 0 ? string.Join(", ", changed) : "packages", owner) { Set = next.Set, LeftOut = leftOut, Services = started };
        deployment.State.Value = CreateState(next.Set, deployment.Target);
        Log.Info($"{deployment.Title} by {owner} begins: {(changed.Length > 0 ? $"{deployment.Target} change" : "no service changes")}.");
        _running = _lastSet = deployment;
        _ = RunAsync(deployment, () => ApplySetAsync(deployment, before, plan, changed, next with { Installed = installed }));
        return deployment.State;
    }

    private static DeploymentState CreateState(PackageSet set, string target) => new(set.Number, DeploymentKind.Service, target, DeploymentResult.Running, CheckingStep, NeedsConfirmation: false, null, null, [], null, null);

    private async Task<string?> ApplySetAsync(Deployment deployment, DeploymentPlan before, DeploymentPlan plan, string[] changed, PackagePlan next)
    {
        // The services that were ready come back after an undo. One that waited can wait again by itself.
        Dictionary<string, ServiceState> states = changed.ToDictionary(id => id, GetState);
        SetStep(deployment, StoppingStep);
        if (await StopAllAsync(changed) is { } problem)
        {
            Use(before);
            return $"A version that runs now does not end, so the set {deployment.Number} cannot start: {problem}";
        }

        SetStep(deployment, StartingStep);
        deployment.Since = Uptime;
        foreach (string id in deployment.Services) deployment.Starting.Add(id);
        if (deployment.Starting.Count == 0) deployment.ReadyAt = Uptime;

        // The packages of the set are installed versions while they are tried, and not versions from the PC: they start without Hot Reload and diagnostics.
        DeploymentPlan installedBefore = _installed;
        _installed = next.Installed;
        Use(plan);
        string? error = await StartSetAsync(deployment);
        if (error is null)
        {
            Packages = next;
            return null;
        }

        deployment.IsGoingBack = true;
        SetStep(deployment, UndoingStep);
        if (await StopAllAsync(deployment.Services) is { } hangs)
        {
            Use(Current);
            return $"{error}\nThe set from before is not back, because a new version does not end: {hangs} Start the machine again.";
        }
        deployment.Until = Uptime;
        _installed = installedBefore;
        Use(before);
        string[] again = await Task.WhenAll(changed.Where(id => states[id] == ServiceState.Ready && _manager.Plan.Find(id) is not null).Select(async id => await StartOnceAsync(deployment, id) is { } reason ? $"{id}: {reason}" : null!));
        again = Array.FindAll(again, static reason => reason is not null);
        return again.Length > 0 ? $"{error}\nThe set from before does not start either: {string.Join(' ', again)}" : error;
    }

    /// <summary>Starts the changed services of a set, and waits until it is sure that they work.</summary>
    /// <returns>Why they do not, or <see langword="null"/>.</returns>
    private async Task<string?> StartSetAsync(Deployment deployment)
    {
        string?[] reasons = await Task.WhenAll(deployment.Services.Select(id => StartOnceAsync(deployment, id)));
        for (int i = 0; i < reasons.Length; i++)
        {
            if (reasons[i] is not { } reason) continue;
            deployment.Component = deployment.Services[i];
            return $"{deployment.Services[i]}: {reason}";
        }
        if (deployment.Services.Length == 0) return null;

        SetStep(deployment, WatchingStep);
        if (!await WaitAsync(deployment.Down.Task, (deployment.ReadyAt ?? Uptime) + WatchTime - Uptime)) return null;
        return await deployment.Down.Task is { } failure ? $"{deployment.Component}: It was ready, and then failed: {failure}" : null;
    }

    private async Task<string?> StopAllAsync(string[] services)
    {
        string?[] problems = await Task.WhenAll(services.Select(StopAsync));
        return Array.Find(problems, static problem => problem is not null);
    }

    /// <summary>
    /// Takes the services of the plan that runs where the new plan has them unchanged: the same files, settings and rights. The manager keeps those as they are, and the others stop.
    /// </summary>
    /// <param name="before">The plan that runs.</param>
    /// <param name="next">The new plan.</param>
    /// <param name="changed">The services that differ, are new or are gone.</param>
    /// <returns>The new plan, with the entries and rules of the one before where they are unchanged.</returns>
    internal static DeploymentPlan Reuse(DeploymentPlan before, DeploymentPlan next, out string[] changed)
    {
        var differ = new List<string>();
        var services = new List<ServiceEntry>();
        var rules = new List<ServiceRule>();
        foreach (ServiceEntry service in next.Plan.Services)
        {
            ServiceRule rule = next.Policy.Find(service.Id)!;
            if (before.Plan.Find(service.Id) is { } old && before.Policy.Find(service.Id) is { } oldRule && IsSame(old, service) && IsSameRule(oldRule, rule))
            {
                services.Add(old);
                rules.Add(oldRule);
                continue;
            }
            differ.Add(service.Id);
            services.Add(service);
            rules.Add(rule);
        }
        differ.AddRange(before.Plan.Services.Where(service => next.Plan.Find(service.Id) is null).Select(static service => service.Id));
        changed = [.. differ.Order(StringComparer.Ordinal)];
        rules.AddRange(next.Policy.Rules.Where(rule => next.Plan.Find(rule.Id) is null));
        return new DeploymentPlan(next.Plan with { Services = [.. services] }, next.Policy with { Rules = [.. rules.OrderBy(static rule => rule.Id, StringComparer.Ordinal)] }, null);

        // The folder of a package has the hash of its content in its name. melody.update owns it, so what System has read of it counts too.
        static bool IsSame(ServiceEntry old, ServiceEntry service) => ReferenceEquals(old, service) || (old.Path == service.Path && old.Settings.Count == service.Settings.Count && !old.Settings.Except(service.Settings).Any()
            && old.Manifest.ToJson() == service.Manifest.ToJson());

        static bool IsSameRule(ServiceRule old, ServiceRule rule) => ReferenceEquals(old, rule) || new ServicePolicy { Rules = [old] }.ToJson() == new ServicePolicy { Rules = [rule] }.ToJson();
    }
}
