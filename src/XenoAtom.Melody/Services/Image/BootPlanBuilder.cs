// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Services;

/// <summary>A mistake in an image.</summary>
/// <param name="Code">The code, such as <c>PLAN001</c>.</param>
/// <param name="Message">What is wrong, and where.</param>
public sealed record PlanError(string Code, string Message)
{
    /// <summary>A service uses a contract that nobody offers.</summary>
    public const string NoProvider = "PLAN001";

    /// <summary>Two services offer the same contract, set the same condition or have the same settings.</summary>
    public const string TwoProviders = "PLAN002";

    /// <summary>Services wait for each other.</summary>
    public const string Cycle = "PLAN003";

    /// <summary>A service asks for something that the image does not grant.</summary>
    public const string NotGranted = "PLAN004";

    /// <summary>A client needs a newer version of a contract than the one that is offered.</summary>
    public const string WrongVersion = "PLAN005";

    /// <summary>A service waits for a condition that nobody sets.</summary>
    public const string NoSetter = "PLAN006";

    /// <summary>A target or a grant is wrong, for example with a service that does not exist, or with a user id that is not free.</summary>
    public const string WrongDeclaration = "PLAN007";

    /// <summary>The image sets something that the service does not have, or to a value that is not possible. Or another version of the service would weaken the risk of its settings.</summary>
    public const string WrongSetting = "PLAN008";

    /// <summary>Something that only a <see cref="DevelopmentImageAttribute">development image</see> can have.</summary>
    public const string DevelopmentOnly = "PLAN009";

    /// <summary>An installed package asks for a right that no person has accepted.</summary>
    public const string NotAccepted = "PLAN010";

    /// <summary>An installed package asks for more than the image trusts its source with, or comes from a source that the image does not trust at all.</summary>
    public const string NotTrusted = "PLAN011";

    /// <summary>An installed package cannot take the place that it wants, for example that of a service that a target requires, or of a newer version in the image.</summary>
    public const string WrongPackage = "PLAN012";

    /// <summary>Gets the services to which the mistake belongs, or nothing when it belongs to the whole image. Without them, it would not be there.</summary>
    public string[] Services { get; init => field = value ?? []; } = [];

    /// <summary>Gets the code and the message.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{Code}: {Message}";
}

/// <summary>The result of <see cref="BootPlanBuilder"/>: the two files, or the errors.</summary>
/// <param name="Plan">The plan, or <see langword="null"/> after an error.</param>
/// <param name="Policy">The policy, or <see langword="null"/> after an error.</param>
/// <param name="Errors">All mistakes that were found.</param>
public sealed record BootPlanResult(BootPlan? Plan, ServicePolicy? Policy, PlanError[] Errors)
{
    /// <summary>Gets what the image should do in another way although it works, such as an old setting that a newer one replaces. No text has a value.</summary>
    public string[] Warnings { get; init => field = value ?? []; } = [];
}

/// <summary>Makes the plan and the policy of an image from what it declares and from what its services say, and finds the mistakes in them.</summary>
public static class BootPlanBuilder
{
    /// <summary>Those who write to the log or call services beside the services, and the group of settings of System. A service with one of these names could pass for them.</summary>
    private static readonly string[] s_reservedIds = [SystemContracts.Provider, KernelMessage.InitComponent, MachineSettings];

    /// <summary>The group with the settings of the machine itself, which belongs to System. The name of a group begins with the id of its service, so no other service can have it.</summary>
    private const string MachineSettings = "melody.machine";

    internal static bool IsReserved(string id) => s_reservedIds.Contains(id);

    /// <summary>Makes the plan.</summary>
    /// <param name="image">What the image declares.</param>
    /// <param name="services">The services of the image, in any order. The values that they have in <see cref="ServiceEntry.Settings"/> stay, and are checked too.</param>
    /// <returns>The plan and the policy, or the errors.</returns>
    public static BootPlanResult Build(ImageDeclaration image, IEnumerable<ServiceEntry> services)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(services);
        var errors = new List<PlanError>();
        ServiceEntry[] entries = [.. services.OrderBy(static service => service.Id, StringComparer.Ordinal)];
        foreach (IGrouping<string, ServiceEntry> same in entries.GroupBy(static service => service.Id).Where(static same => same.Count() > 1))
            errors.Add(new(PlanError.WrongDeclaration, $"The image has {same.Count()} services with the id {same.Key}.") { Services = [same.Key] });
        foreach (ServiceEntry reserved in entries.Where(static service => IsReserved(service.Id)))
            errors.Add(new(PlanError.WrongDeclaration, $"No service can have the id {reserved.Id}. It belongs to the system.") { Services = [reserved.Id] });
        entries = [.. entries.DistinctBy(static service => service.Id)];
        var warnings = new List<string>();
        entries = AddSettings(image.Settings, entries, errors, warnings);

        (string defaultTarget, SortedDictionary<string, PlannedTarget> targets) = BuildTargets(image.Targets, entries, errors);
        var plan = new BootPlan { IsDevelopment = image.IsDevelopment, DefaultTarget = defaultTarget, Targets = targets, Services = entries };
        ServicePolicy policy = BuildPolicy(image, entries, errors);
        CheckContracts(plan, errors);
        CheckConditions(entries, errors);
        foreach (ServiceEntry entry in entries)
        {
            if (policy.Find(entry.Id) is { } rule) CheckRights(plan, entry.Manifest, rule, errors);
        }
        return (errors.Count == 0 ? new BootPlanResult(plan, policy, []) : new BootPlanResult(null, null, [.. errors])) with { Warnings = [.. warnings] };
    }

    /// <summary>Adds the values that the image declares to those that the services have already, and checks all of them.</summary>
    private static ServiceEntry[] AddSettings(ImageSetting[] settings, ServiceEntry[] services, List<PlanError> errors, List<string> warnings)
    {
        foreach (IGrouping<string, string> shared in BootPlan.FindSharedSettings(services))
            errors.Add(new(PlanError.TwoProviders, $"{string.Join(" and ", shared)} have the same settings {shared.Key}.") { Services = [.. shared] });

        // A null in an attribute reaches what cannot be null.
        foreach (ImageSetting setting in settings.Where(static setting => setting is { Group: null } or { Path: null } or { Text: null }))
            errors.Add(new(PlanError.WrongSetting, $"The image has a [Setting] with a null: '{setting.Path}' of '{setting.Group}'."));
        settings = Array.FindAll(settings, static setting => setting is { Group: not null, Path: not null, Text: not null });
        string[] groups = [.. services.SelectMany(static service => service.Manifest.Settings.Keys)];
        foreach (ImageSetting setting in settings.Where(setting => !groups.Contains(setting.Group)))
        {
            errors.Add(new(PlanError.WrongSetting, $"The image sets '{setting.Path}' of '{setting.Group}', and no service of the image has settings with this name. There are {(groups.Length == 0 ? "none" : string.Join(", ", groups))}."));
        }

        return [.. services.Select(service =>
        {
            var values = new SortedDictionary<string, JsonElement>(service.Settings, StringComparer.Ordinal);
            foreach (SettingsSchema schema in service.Manifest.ReadSettings())
            {
                (string, string)[] texts = [.. settings.Where(setting => setting.Group == schema.Name).Select(static setting => (setting.Path, setting.Text))];
                if (texts.Length == 0) continue;
                var problems = new List<SettingProblem>();
                values[schema.Name] = SettingsLayers.ToElement(SettingsLayers.Assemble(schema, texts, problems));
                foreach (SettingProblem problem in problems) Add(ServiceEntry.DescribeProblem(schema.Name, problem.Path, problem.Text));
            }
            ServiceEntry result = service with { Settings = values };
            string[] wrong = [.. result.FindSettingsProblems()];
            foreach (string problem in wrong) Add(problem);
            if (wrong.Length == 0) warnings.AddRange(result.FindOldSettings());
            return result;

            void Add(string problem) => errors.Add(new(PlanError.WrongSetting, problem) { Services = [service.Id] });
        })];
    }

    private static (string Default, SortedDictionary<string, PlannedTarget> Targets) BuildTargets(ImageTarget[] declared, ServiceEntry[] services, List<PlanError> errors)
    {
        ILookup<string, ImageTarget> parts = declared.ToLookup(static target => target.Name, StringComparer.Ordinal);
        var targets = new SortedDictionary<string, PlannedTarget>(StringComparer.Ordinal);
        foreach (IGrouping<string, ImageTarget> part in parts)
        {
            if (!ServiceName.IsWord(part.Key)) Add($"'{part.Key}' is not the name of a target. It has only letters from a to z, digits and hyphens, and starts with a letter.");
            foreach (string service in part.SelectMany(static target => target.Services.Concat(target.Required)).Distinct())
            {
                if (!Array.Exists(services, entry => entry.Id == service)) Add($"The target {part.Key} has the service '{service}', which is not in the image.");
            }
            foreach (string included in part.SelectMany(static target => target.Includes).Distinct())
            {
                if (!parts.Contains(included)) Add($"The target {part.Key} includes the target '{included}', which does not exist.");
            }

            string[] names = GetIncluded(part.Key);
            if (part.SelectMany(static target => target.Includes).Any(included => GetIncluded(included).Contains(part.Key))) Add($"The target {part.Key} includes itself.");
            string[] members = [.. names.SelectMany(name => parts[name]).SelectMany(static target => target.Services).Distinct()];
            string[] required = [.. names.SelectMany(name => parts[name]).SelectMany(static target => target.Required).Distinct()];
            foreach (string service in part.SelectMany(static target => target.Required).Distinct().Except(members)) Add($"The target {part.Key} requires {service}, which is not one of its services.");
            targets.Add(part.Key, new PlannedTarget { Services = members, Required = required });
        }

        string? defaultTarget = declared.LastOrDefault(static target => target.IsDefault)?.Name;
        if (defaultTarget is null) Add("No target has IsDefault = true, so the machine would not know what to start.");
        return (defaultTarget ?? string.Empty, targets);

        void Add(string message) => errors.Add(new(PlanError.WrongDeclaration, message));

        // Each target once, and after the ones that it includes.
        string[] GetIncluded(string target)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var order = new List<string>();
            Visit(target);
            return [.. order];

            void Visit(string name)
            {
                if (!visited.Add(name)) return;
                foreach (string included in parts[name].SelectMany(static part => part.Includes)) Visit(included);
                order.Add(name);
            }
        }
    }

    private static ServicePolicy BuildPolicy(ImageDeclaration image, ServiceEntry[] services, List<PlanError> errors)
    {
        ServiceRule[] grants = image.Grants;
        foreach (ServiceRule grant in grants)
        {
            if (!image.IsDevelopment && grant.Contracts.Contains(ServiceRule.AllContracts))
                errors.Add(new(PlanError.DevelopmentOnly, $"The grant for {grant.Id} has Contracts = [\"{ServiceRule.AllContracts}\"], which is every contract with every permission. Only an image with [assembly: DevelopmentImage] can have it.") { Services = [grant.Id] });
            if (!Array.Exists(services, service => service.Id == grant.Id)) Add($"There is a grant for '{grant.Id}', which is not in the image.", grant.Id);
            else if (grant.FindProblem() is { } problem) Add($"The grant for {grant.Id} is not valid: {problem}", grant.Id);
            foreach (string device in grant.Devices.Select(static device => ServiceRule.Split(device, ServiceRule.AccessSeparator).Name).Distinct())
            {
                if (DeviceClass.Find(device) is null) Add($"The grant for {grant.Id} has the class of devices '{device}', which does not exist. There are {string.Join(", ", DeviceClass.All.Select(static known => known.Name))}.", grant.Id);
            }
        }
        foreach (IGrouping<string, ServiceRule> same in grants.GroupBy(static grant => grant.Id).Where(static same => same.Count() > 1)) Add($"There are {same.Count()} grants for {same.Key}.", same.Key);
        foreach (IGrouping<int, ServiceRule> same in grants.GroupBy(static grant => grant.Uid).Where(static same => same.DistinctBy(static grant => grant.Id).Count() > 1))
            Add($"The grants for {string.Join(" and ", same.Select(static grant => grant.Id).Distinct())} have the same Uid {same.Key}.", [.. same.Select(static grant => grant.Id).Distinct()]);
        foreach (ServiceEntry service in services.Where(service => !Array.Exists(grants, grant => grant.Id == service.Id)))
            Add($"{service.Id} is in the image without a grant. It needs at least [assembly: Grant(\"{service.Id}\", Uid = …)].", service.Id);
        if ((image.Trust.FindProblem() ?? image.Trust.FindKeyProblem()) is { } wrong) Add(wrong);

        return new ServicePolicy
        {
            Rules =
            [
                .. grants.DistinctBy(static grant => grant.Id).OrderBy(static grant => grant.Id, StringComparer.Ordinal).Select(static grant => grant with
                {
                    Limits = new ResourceLimits
                    {
                        MemoryMiB = grant.Limits.MemoryMiB ?? ServiceRule.DefaultLimits.MemoryMiB,
                        Processes = grant.Limits.Processes ?? ServiceRule.DefaultLimits.Processes,
                        CpuPercent = grant.Limits.CpuPercent ?? ServiceRule.DefaultLimits.CpuPercent,
                        OpenFiles = grant.Limits.OpenFiles ?? ServiceRule.DefaultLimits.OpenFiles,
                    },
                }),
            ],
            Trust = image.Trust.Normalize(),
        };

        void Add(string message, params string[] services) => errors.Add(new(PlanError.WrongDeclaration, message) { Services = services });
    }

    private static void CheckContracts(BootPlan plan, List<PlanError> errors)
    {
        // No service can take the name of a contract for developers, also where System does not offer it.
        (string Provider, ProvidedContract Contract)[] offers = [.. (plan with { IsDevelopment = true }).GetContracts()];
        foreach (var same in offers.GroupBy(static offer => (offer.Contract.Contract, offer.Contract.Version.Major)).Where(static same => same.Count() > 1))
            errors.Add(new(PlanError.TwoProviders, $"{string.Join(" and ", same.Select(static offer => offer.Provider))} offer the same contract {same.Key.Contract} {same.Key.Major}.") { Services = [.. same.Select(static offer => offer.Provider).Where(static provider => provider != SystemContracts.Provider).Distinct()] });

        foreach (ServiceEntry client in plan.Services)
        {
            foreach (ContractRequest request in client.Manifest.Use.Contracts)
            {
                if (plan.FindProvider(request.Contract, request.Version.Major, out ProvidedContract? provided) is { } provider)
                {
                    // Also for an optional contract: the connection would open, and the calls would fail.
                    if (!provided!.Version.CanServe(request.Version))
                        errors.Add(new(PlanError.WrongVersion, $"{client.Id} needs {request.Contract} {request.Version}, and {provider} offers {provided.Version}.") { Services = [client.Id] });
                }
                else if (!request.IsOptional)
                {
                    string others = string.Join(" and ", plan.GetContracts().Where(offer => offer.Contract.Contract == request.Contract).Select(static offer => $"{offer.Provider} offers {offer.Contract.Version}"));
                    errors.Add(others.Length > 0
                        ? new(PlanError.WrongVersion, $"{client.Id} needs {request.Contract} {request.Version}, and {others}.") { Services = [client.Id] }
                        : new(PlanError.NoProvider, $"{client.Id} uses {request.Contract} {request.Version}, and no service offers it.") { Services = [client.Id] });
                }
            }
        }
    }

    private static void CheckConditions(ServiceEntry[] services, List<PlanError> errors)
    {
        var setters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (IGrouping<string, string> condition in services.SelectMany(static service => service.Manifest.Sets.Distinct(), static (service, condition) => (service.Id, Condition: condition)).GroupBy(static item => item.Condition, static item => item.Id))
        {
            if (condition.Count() > 1) errors.Add(new(PlanError.TwoProviders, $"{string.Join(" and ", condition)} set the same condition {condition.Key}.") { Services = [.. condition] });
            setters.Add(condition.Key, condition.First());
        }

        foreach (ServiceEntry service in services)
        {
            foreach (string condition in service.Manifest.WaitFor.Distinct().Where(condition => !setters.ContainsKey(condition)))
                errors.Add(new(PlanError.NoSetter, $"{service.Id} waits for {condition}, and no service sets it.") { Services = [service.Id] });
        }

        // Each circle once, from its first service.
        var finished = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<(string Service, string Condition)>();
        foreach (ServiceEntry service in services) Visit(service);

        void Visit(ServiceEntry service)
        {
            int start = path.FindIndex(step => step.Service == service.Id);
            if (start >= 0)
            {
                (string Service, string Condition)[] circle = [.. path.Skip(start)];
                errors.Add(new(PlanError.Cycle, $"No service of this circle can start: {string.Join(", ", circle.Select((step, i) => $"{step.Service} waits for {step.Condition} of {circle[(i + 1) % circle.Length].Service}"))}.") { Services = [.. circle.Select(static step => step.Service)] });
                return;
            }
            if (finished.Contains(service.Id)) return;
            foreach (string condition in service.Manifest.WaitFor)
            {
                if (!setters.TryGetValue(condition, out string? setter)) continue;
                path.Add((service.Id, condition));
                Visit(Array.Find(services, candidate => candidate.Id == setter)!);
                path.RemoveAt(path.Count - 1);
            }
            finished.Add(service.Id);
        }
    }

    /// <summary>Compares what a service asks for with what it would get.</summary>
    private static void CheckRights(BootPlan plan, ServiceManifest service, ServiceRule rule, List<PlanError> errors)
    {
        ServiceRights rights = ServiceRights.Compute(plan, service, rule);
        if (service.Use.AllContracts && !rule.Contracts.Contains(ServiceRule.AllContracts)) Add("all contracts", $"Contracts = [\"{ServiceRule.AllContracts}\"]");
        foreach (ContractRequest request in service.Use.Contracts)
        {
            // An error of its own, or an optional contract that nobody offers.
            if (plan.FindProvider(request.Contract, request.Version.Major, out ProvidedContract? provided) is null) continue;
            ContractRight? right = Array.Find(rights.Contracts, right => right.Contract == request.Contract && right.Major == request.Version.Major);
            if (right is null) Add($"the contract {request.Contract}", $"Contracts = [\"{request.Contract}\"]");
            foreach (string permission in request.Permissions.Except(right?.Permissions ?? request.Permissions))
            {
                if (!plan.IsDevelopment && provided!.Permissions.GetValueOrDefault(permission) == PermissionLevel.Development)
                    AddOnce(PlanError.DevelopmentOnly, $"{service.Id} asks for the permission {permission} of {request.Contract}, which is for developers. Only an image with [assembly: DevelopmentImage] can grant it.");
                else
                    Add($"the permission {permission} of {request.Contract}", $"Contracts = [\"{request.Contract}{ServiceRule.PermissionSeparator}{permission}\"]");
            }
        }
        foreach (DeviceRequest request in service.Use.Devices)
        {
            DeviceRequest? right = Array.Find(rights.Devices, right => right.Class == request.Class);
            string grant = request.ReadWrite ? $"{request.Class}{ServiceRule.AccessSeparator}{ServiceRule.WriteAccess}" : request.Class;
            if (right is null || right.ReadWrite != request.ReadWrite) Add(request.ReadWrite ? $"the devices of the class {request.Class}, also to write," : $"the devices of the class {request.Class}", $"Devices = [\"{grant}\"]");
        }
        foreach (DeviceRequest request in service.Use.Devices.Where(static request => !request.ReadWrite && DeviceClass.Find(request.Class) is { IsAlwaysWritten: true }))
            errors.Add(new(PlanError.WrongDeclaration, $"{service.Id} asks for the devices of the class {request.Class} only to read, but their drivers also draw then. It needs [UseDevice(\"{request.Class}\", ReadWrite = true)].") { Services = [service.Id] });
        foreach (KernelRight right in service.Use.Kernel.Except(rights.Kernel)) Add($"the kernel right {right}", $"KernelRights = [KernelRight.{right}]");
        if (service.HasSecrets() && !rule.Secrets) Add("the passwords in its settings", $"{nameof(GrantAttribute.Secrets)} = true");
        foreach (string program in service.Use.Programs.Except(rights.Programs)) Add($"the program {program}", $"Programs = [\"{program}\"]");
        if (service.Use.Network is { } network)
        {
            if (rights.Network is null) Add("the network", network.Listen.Length > 0 ? $"ListenPorts = [{string.Join(", ", network.Listen)}]" : "Network = true");
            foreach (int port in network.Listen.Except(rights.Network?.Listen ?? network.Listen)) Add($"the port {port}", $"ListenPorts = [{port}]");
        }

        void Add(string what, string grant) => AddOnce(PlanError.NotGranted, $"{service.Id} asks for {what} and the image does not grant it. If it should, its grant needs {grant}.");

        // One grant is for all major versions of a contract, so a service that uses two of them misses it only once.
        void AddOnce(string code, string message)
        {
            if (!errors.Exists(error => error.Code == code && error.Message == message)) errors.Add(new(code, message) { Services = [service.Id] });
        }
    }
}
