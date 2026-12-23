// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The services of the machine with one other version, and what each of them can get at most.</summary>
/// <param name="Plan">The plan.</param>
/// <param name="Policy">The policy.</param>
/// <param name="MissingGrant">The line that the image needs to have the changed service, or <see langword="null"/> when it has it.</param>
internal sealed record DeploymentPlan(BootPlan Plan, ServicePolicy Policy, string? MissingGrant)
{
    /// <summary>The users of services that the image does not know. An image can also use them.</summary>
    internal const int FirstUid = 990, LastUid = ServiceRule.LastUid;

    /// <summary>Puts a service into the place of the one with the same id. <see cref="FindProblem"/> has to follow.</summary>
    /// <param name="installed">The plan and the policy of the image.</param>
    /// <param name="current">Those that run now.</param>
    /// <param name="service">The new version.</param>
    /// <returns>The new plan, or <see langword="null"/> when there is no free user for the service.</returns>
    internal static DeploymentPlan? Create(DeploymentPlan installed, DeploymentPlan current, ServiceEntry service)
    {
        // The rule of the image is the limit for each version of its service, and its values for the settings stay. Another service can ask for something else each time.
        if (installed.Plan.Find(service.Id) is { } known) service = service with { Settings = known.Settings };
        ServiceRule? rule = installed.Policy.Find(service.Id);
        string? missing = null;
        if (rule is null)
        {
            int uid = current.Policy.Find(service.Id)?.Uid ?? Enumerable.Range(FirstUid, LastUid - FirstUid + 1).FirstOrDefault(uid => !Array.Exists(current.Policy.Rules, rule => rule.Uid == uid));
            if (uid == 0) return null;
            rule = CreateRule(current.Plan, service.Manifest, uid);
            missing = Describe(rule);
        }
        return current.Replace(service.Id, service, rule) with { MissingGrant = missing };
    }

    /// <summary>Puts the installed version of a service back into its place, or removes the service when there is none.</summary>
    /// <param name="installed">The plan and the policy of the image.</param>
    /// <param name="current">Those that run now.</param>
    /// <param name="service">The id of the service.</param>
    internal static DeploymentPlan Restore(DeploymentPlan installed, DeploymentPlan current, string service) => current.Replace(service, installed.Plan.Find(service), installed.Policy.Find(service));

    /// <summary>Takes the version of a service from another plan: one that was deployed stays when the installed services change.</summary>
    /// <param name="other">The plan with the version.</param>
    /// <param name="service">The id of the service.</param>
    /// <returns>The new plan. <see cref="FindProblem"/> has to follow.</returns>
    internal DeploymentPlan Keep(DeploymentPlan other, string service) => Replace(service, other.Plan.Find(service), other.Policy.Find(service));

    /// <summary>Checks the plan in the same way as the builder checks an image.</summary>
    /// <returns>All mistakes, or <see langword="null"/>.</returns>
    internal string? FindProblem() => FindErrors() is { Length: > 0 } errors ? string.Join('\n', errors.Select(static error => error.ToString())) : null;

    /// <summary>Checks the plan in the same way as the builder checks an image.</summary>
    /// <returns>All mistakes, each with the services to which it belongs.</returns>
    internal PlanError[] FindErrors()
    {
        // The targets have the services of those that they include already.
        var image = new ImageDeclaration
        {
            Targets = [.. Plan.Targets.Select(target => new ImageTarget(target.Key, target.Value.Services) { Required = target.Value.Required, IsDefault = target.Key == Plan.DefaultTarget })],
            Grants = Policy.Rules,
            Settings = [.. Plan.Services.SelectMany(static service => service.Settings.Select(setting => new ImageSetting(service.Id, setting.Key, setting.Value)))],
            IsDevelopment = Plan.IsDevelopment,
        };
        return BootPlanBuilder.Build(image, Plan.Services).Errors;
    }

    private DeploymentPlan Replace(string id, ServiceEntry? service, ServiceRule? rule) => new(
        Plan with { Services = [.. Plan.Services.Where(entry => entry.Id != id).Concat(service is null ? [] : [service]).OrderBy(static entry => entry.Id, StringComparer.Ordinal)] },
        Policy with { Rules = [.. Policy.Rules.Where(other => other.Id != id).Concat(rule is null ? [] : [rule]).OrderBy(static other => other.Id, StringComparer.Ordinal)] },
        null);

    /// <summary>Grants exactly what a service asks for.</summary>
    /// <param name="plan">The plan, whose providers say which permissions come with a contract.</param>
    /// <param name="service">What the service asks for.</param>
    /// <param name="uid">Its user.</param>
    internal static ServiceRule CreateRule(BootPlan plan, ServiceManifest service, int uid) => new()
    {
        Id = service.Id,
        Uid = uid,
        Devices = [.. service.Use.Devices.Select(static device => device.ReadWrite ? $"{device.Class}{ServiceRule.AccessSeparator}{ServiceRule.WriteAccess}" : device.Class).Distinct()],
        KernelRights = [.. service.Use.Kernel.Distinct()],
        Programs = [.. service.Use.Programs.Distinct()],
        Contracts = service.Use.AllContracts ? [ServiceRule.AllContracts] : [.. service.Use.Contracts.SelectMany(request => GetGrants(plan, request)).Distinct()],
        Network = service.Use.Network is { Listen.Length: 0 },
        ListenPorts = [.. (service.Use.Network?.Listen ?? []).Distinct()],
        Limits = new ResourceLimits
        {
            MemoryMiB = service.Limits.MemoryMiB ?? ServiceRule.DefaultLimits.MemoryMiB,
            Processes = service.Limits.Processes ?? ServiceRule.DefaultLimits.Processes,
            CpuPercent = service.Limits.CpuPercent ?? ServiceRule.DefaultLimits.CpuPercent,
            OpenFiles = service.Limits.OpenFiles ?? ServiceRule.DefaultLimits.OpenFiles,
        },
    };

    /// <summary>A permission of the level <see cref="PermissionLevel.Normal"/> comes with the contract.</summary>
    private static string[] GetGrants(BootPlan plan, ContractRequest request)
    {
        plan.FindProvider(request.Contract, request.Version.Major, out ProvidedContract? provided);
        string[] permissions = Array.FindAll(request.Permissions, permission => provided is null || !provided.Permissions.TryGetValue(permission, out PermissionLevel level) || level != PermissionLevel.Normal);
        return permissions.Length == 0 ? [request.Contract] : Array.ConvertAll(permissions, permission => $"{request.Contract}{ServiceRule.PermissionSeparator}{permission}");
    }

    /// <summary>Writes a rule as the image declares it. No text in it needs an escape, because all of them are names.</summary>
    private static string Describe(ServiceRule rule)
    {
        var parts = new List<string> { $"\"{rule.Id}\"", $"Uid = {rule.Uid}" };
        AddList(nameof(GrantAttribute.Contracts), rule.Contracts.Select(static contract => $"\"{contract}\""));
        AddList(nameof(GrantAttribute.Devices), rule.Devices.Select(static device => $"\"{device}\""));
        AddList(nameof(GrantAttribute.KernelRights), rule.KernelRights.Select(static right => $"{nameof(KernelRight)}.{right}"));
        AddList(nameof(GrantAttribute.Programs), rule.Programs.Select(static program => $"\"{program}\""));
        if (rule.Network) parts.Add($"{nameof(GrantAttribute.Network)} = true");
        AddList(nameof(GrantAttribute.ListenPorts), rule.ListenPorts.Select(static port => port.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        AddLimit(nameof(GrantAttribute.MemoryMiB), static limits => limits.MemoryMiB);
        AddLimit(nameof(GrantAttribute.Processes), static limits => limits.Processes);
        AddLimit(nameof(GrantAttribute.CpuPercent), static limits => limits.CpuPercent);
        AddLimit(nameof(GrantAttribute.OpenFiles), static limits => limits.OpenFiles);
        return $"[assembly: Grant({string.Join(", ", parts)})]";

        void AddList(string name, IEnumerable<string> values)
        {
            if (values.Any()) parts.Add($"{name} = [{string.Join(", ", values)}]");
        }

        void AddLimit(string name, Func<ResourceLimits, int?> get)
        {
            if (get(rule.Limits) is { } limit && limit != get(ServiceRule.DefaultLimits)) parts.Add($"{name} = {limit}");
        }
    }
}
