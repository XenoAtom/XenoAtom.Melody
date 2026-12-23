// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What a service really gets: what it asks for, as far as the image grants it. This is the only place that decides it.</summary>
public sealed record ServiceRights
{
    private ServiceRights()
    {
    }

    /// <summary>Gets the id of the user and of the group.</summary>
    public required uint UserId { get; init; }

    /// <summary>Gets the contracts that the service can open. An optional one that nobody offers is not among them.</summary>
    public required ContractRight[] Contracts { get; init; }

    /// <summary>Gets whether the service can open each contract of the machine with all its permissions, also one that comes later with another plan. <see cref="Contracts"/> has those of this plan.</summary>
    public required bool AllContracts { get; init; }

    /// <summary>Gets the devices.</summary>
    public required DeviceRequest[] Devices { get; init; }

    /// <summary>Gets the privileges of the kernel.</summary>
    public required KernelRight[] Kernel { get; init; }

    /// <summary>Gets the programs of the image that the service can start.</summary>
    public required string[] Programs { get; init; }

    /// <summary>Gets the access to the network, or <see langword="null"/> for none.</summary>
    public required NetworkRequest? Network { get; init; }

    /// <summary>Gets whether the service has a directory that stays.</summary>
    public required bool State { get; init; }

    /// <summary>Gets the limits. All of them have a value.</summary>
    public required ResourceLimits Limits { get; init; }

    /// <summary>Computes the rights of a service.</summary>
    /// <param name="plan">The plan with the service and with those that it calls.</param>
    /// <param name="service">The service.</param>
    /// <param name="rule">What the image grants to the service.</param>
    /// <returns>The rights.</returns>
    /// <exception cref="ArgumentException">The rule is for another service.</exception>
    public static ServiceRights Compute(BootPlan plan, ServiceManifest service, ServiceRule rule)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Id != service.Id) throw new ArgumentException($"The rule for {rule.Id} cannot be used for {service.Id}.", nameof(rule));

        var contracts = new List<ContractRight>();
        bool isAllGranted = plan.IsDevelopment && rule.Contracts.Contains(ServiceRule.AllContracts), hasAll = isAllGranted && service.Use.AllContracts;
        if (hasAll)
        {
            contracts.AddRange(plan.GetContracts().Select(static offer => new ContractRight(offer.Contract.Contract, offer.Contract.Version.Major, [.. offer.Contract.Permissions.Keys])));
        }
        else foreach (ContractRequest request in service.Use.Contracts)
        {
            string?[] granted = [.. rule.Contracts.Select(static grant => ServiceRule.Split(grant, ServiceRule.PermissionSeparator)).Where(grant => grant.Name == request.Contract).Select(static grant => grant.Right)];
            if ((granted.Length == 0 && !isAllGranted) || plan.FindProvider(request.Contract, request.Version.Major, out ProvidedContract? provided) is null) continue;
            contracts.Add(new ContractRight(request.Contract, request.Version.Major, [.. request.Permissions.Where(IsGiven)]));

            bool IsGiven(string permission)
            {
                bool isKnown = provided!.Permissions.TryGetValue(permission, out PermissionLevel level);
                if (isKnown && level == PermissionLevel.Development && !plan.IsDevelopment) return false;
                return isAllGranted || granted.Contains(permission) || (isKnown && level == PermissionLevel.Normal);
            }
        }

        var devices = new List<DeviceRequest>();
        foreach (DeviceRequest request in service.Use.Devices)
        {
            string?[] granted = [.. rule.Devices.Select(static grant => ServiceRule.Split(grant, ServiceRule.AccessSeparator)).Where(grant => grant.Name == request.Class).Select(static grant => grant.Right)];
            if (granted.Length > 0) devices.Add(request with { ReadWrite = request.ReadWrite && granted.Contains(ServiceRule.WriteAccess) });
        }

        return new ServiceRights
        {
            UserId = (uint)rule.Uid,
            Contracts = [.. contracts],
            AllContracts = hasAll,
            Devices = [.. devices],
            Kernel = [.. service.Use.Kernel.Intersect(rule.KernelRights)],
            Programs = [.. service.Use.Programs.Intersect(rule.Programs)],
            Network = service.Use.Network is { } network && (rule.Network || rule.ListenPorts.Length > 0) ? new NetworkRequest { Listen = [.. network.Listen.Intersect(rule.ListenPorts)] } : null,
            State = service.Use.State,
            Limits = new ResourceLimits
            {
                MemoryMiB = Limit(static limits => limits.MemoryMiB),
                Processes = Limit(static limits => limits.Processes),
                CpuPercent = Limit(static limits => limits.CpuPercent),
                OpenFiles = Limit(static limits => limits.OpenFiles),
            },
        };

        int Limit(Func<ResourceLimits, int?> get)
        {
            int most = get(rule.Limits) ?? get(ServiceRule.DefaultLimits)!.Value;
            return Math.Min(get(service.Limits) ?? most, most);
        }
    }
}

/// <summary>A contract that a service can open.</summary>
/// <param name="Contract">The name of the contract.</param>
/// <param name="Major">Its major version.</param>
/// <param name="Permissions">The permissions that the service has there, without the name of the contract.</param>
public sealed record ContractRight(string Contract, int Major, string[] Permissions);
