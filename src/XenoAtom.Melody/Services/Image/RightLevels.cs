// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Services;

/// <summary>Something that an installed package asks for.</summary>
/// <param name="Name">Its name, which a person accepts, such as <c>melody.time/set</c>, <c>listen:7000</c>, <c>gpu:write</c> or <c>kernel:set-time</c>.</param>
/// <param name="Level">Who has to agree.</param>
/// <param name="Description">What the package can do with it, for people.</param>
public sealed record PackageRight(string Name, PermissionLevel Level, string Description);

/// <summary>
/// Tells how much harm each right of an installed package can do. This is the only place that decides it. <see cref="PermissionLevel.Normal"/> is granted, <see cref="PermissionLevel.Sensitive"/> and
/// <see cref="PermissionLevel.Restricted"/> only when a person has accepted it, and never more than the image trusts the owner of the package with.
/// </summary>
public static class RightLevels
{
    /// <summary>The beginning of the name of each service and contract that belongs to Melody.</summary>
    private const string SystemPrefix = "melody.";

    /// <summary>The first port that everybody can open on an ordinary Linux.</summary>
    private const int FirstFreePort = 1024;

    // Without a question, and what a person can accept for each owner that the image trusts at all. More could leave too little for the services of the image.
    private static readonly LimitLevels[] s_limits =
    [
        new("memory", 256, 1024, static limits => limits.MemoryMiB, "{0} MiB of memory"),
        new("processes", ServiceRule.DefaultLimits.Processes!.Value, 256, static limits => limits.Processes, "{0} processes and threads"),
        new("cpu", ServiceRule.DefaultLimits.CpuPercent!.Value, 400, static limits => limits.CpuPercent, "{0} % of the time of one processor"),
        new("open-files", ServiceRule.DefaultLimits.OpenFiles!.Value, 4096, static limits => limits.OpenFiles, "{0} open files"),
    ];

    private sealed record LimitLevels(string Name, int Normal, int Sensitive, Func<ResourceLimits, int?> Get, string Description);

    /// <summary>Lists what a package asks for.</summary>
    /// <param name="plan">The plan with the package and with those whose contracts it uses. Only the provider of a contract says how much harm a permission can do.</param>
    /// <param name="package">What the package asks for.</param>
    /// <param name="replaced">The service of the image that the package replaces, or <see langword="null"/>.</param>
    /// <returns>The rights, each one once. A limit is only among them when it is more than what everybody can have.</returns>
    public static PackageRight[] List(BootPlan plan, ServiceManifest package, ServiceManifest? replaced)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(package);
        var rights = new List<PackageRight>();

        // Others trust these names: a service that uses an optional contract of the system would talk to the package.
        if (replaced is not null) Add($"replace:{package.Id}", PermissionLevel.Restricted, $"Takes the place of {package.Id} {replaced.Version} of the image, with its data");
        string[] known = replaced is null ? [] : [replaced.Id, .. replaced.Provides.Select(static contract => contract.Contract)];
        foreach (string name in package.Provides.Select(static contract => contract.Contract).Prepend(package.Id).Except(known).Where(static name => name.StartsWith(SystemPrefix, StringComparison.Ordinal)))
            Add($"provide:{name}", PermissionLevel.Restricted, $"Calls itself {name}, which is a name of the system");

        if (package.Use.AllContracts) Add(ServiceRule.AllContracts, PermissionLevel.Development, "Can call every method of every service");
        foreach (ContractRequest request in package.Use.Contracts)
        {
            // Nothing is granted of a contract that nobody offers. When somebody does later, the rights are listed again.
            if (plan.FindProvider(request.Contract, request.Version.Major, out ProvidedContract? provided) is not { } provider) continue;
            Add(request.Contract, PermissionLevel.Normal, $"Calls {provider}");
            foreach (string permission in request.Permissions)
            {
                Add($"{request.Contract}{ServiceRule.PermissionSeparator}{permission}", provided!.Permissions.TryGetValue(permission, out PermissionLevel level) ? level : PermissionLevel.Restricted,
                    $"Calls the methods of {provider} that need the permission '{permission}'");
            }
        }

        foreach (DeviceRequest device in package.Use.Devices)
        {
            Add(device.ReadWrite ? $"{device.Class}{ServiceRule.AccessSeparator}{ServiceRule.WriteAccess}" : device.Class, device.Class == "gpu" ? PermissionLevel.Sensitive : PermissionLevel.Restricted, device.Class switch
            {
                "gpu" => "Computes and draws with the graphics card, but shows nothing",
                "display" => "Shows pictures on the screens",
                "disks" => device.ReadWrite ? "Reads and changes everything on the disks" : "Reads everything on the disks",
                "input" => device.ReadWrite ? "Sees each key, and can keep the keyboards and mice from all others" : "Sees each key and each movement of the mouse",
                _ => $"{(device.ReadWrite ? "Reads and writes" : "Reads")} the devices of the class {device.Class}",
            });
        }
        foreach (KernelRight right in package.Use.Kernel) Add($"kernel:{JsonNamingPolicy.KebabCaseLower.ConvertName(right.ToString())}", PermissionLevel.Restricted, Describe(right));
        foreach (string program in package.Use.Programs) Add($"program:{program}", PermissionLevel.Restricted, $"Starts the program {program} of the image, with the rights of the package");

        if (package.Use.Network is { } network)
        {
            Add("network", PermissionLevel.Normal, "Connects to other machines");
            foreach (int port in network.Listen)
                Add($"listen:{port.ToString(CultureInfo.InvariantCulture)}", port >= FirstFreePort ? PermissionLevel.Sensitive : PermissionLevel.Restricted, $"Other machines can connect to the port {port.ToString(CultureInfo.InvariantCulture)}");
        }
        if (package.Use.State) Add("state", PermissionLevel.Normal, "Keeps files of its own");

        foreach (LimitLevels limit in s_limits)
        {
            if (limit.Get(package.Limits) is not { } value || value <= limit.Normal) continue;
            string number = value.ToString(CultureInfo.InvariantCulture);
            Add($"{limit.Name}:{number}", value <= limit.Sensitive ? PermissionLevel.Sensitive : PermissionLevel.Restricted, $"Uses up to {string.Format(CultureInfo.InvariantCulture, limit.Description, number)}");
        }
        // A name can come twice, as through two major versions of a contract. Its highest level counts: a package could offer itself one of them with a lower level.
        return [.. rights.GroupBy(static right => right.Name, StringComparer.Ordinal).Select(static group => group.OrderByDescending(static right => right.Level).First())];

        void Add(string name, PermissionLevel level, string description) => rights.Add(new PackageRight(name, level, description));
    }

    /// <summary>Finds out whether a person has to accept a right.</summary>
    /// <param name="right">The right.</param>
    /// <param name="accepted">The names of the rights that somebody has accepted already.</param>
    /// <returns>Whether nobody has. Who has accepted a limit has accepted each lower one, and who has accepted that devices are written has accepted that they are read.</returns>
    public static bool NeedsAcceptance(PackageRight right, IEnumerable<string> accepted)
    {
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(accepted);
        return right.Level != PermissionLevel.Normal && !accepted.Any(name => Includes(name, right.Name));
    }

    private static bool Includes(string accepted, string name)
    {
        if (accepted == name || (DeviceClass.Find(name) is not null && accepted == $"{name}{ServiceRule.AccessSeparator}{ServiceRule.WriteAccess}")) return true;
        (string kind, string? value) = ServiceRule.Split(name, ServiceRule.AccessSeparator);
        (string acceptedKind, string? acceptedValue) = ServiceRule.Split(accepted, ServiceRule.AccessSeparator);
        return kind == acceptedKind && Array.Exists(s_limits, limit => limit.Name == kind) && TryRead(value, out int asked) && TryRead(acceptedValue, out int most) && asked <= most;

        static bool TryRead(string? text, out int number) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static string Describe(KernelRight right) => right switch
    {
        KernelRight.ReadKernelLog => "Reads the messages of the kernel",
        KernelRight.SetTime => "Sets the clock of the machine",
        KernelRight.ManageNetwork => "Changes the network cards, their addresses and the routes",
        KernelRight.ReceiveCrashDumps => "Gets the memory of each program that crashes, with its secrets",
        KernelRight.ReadKernelCrashes => "Reads and deletes what the kernel kept of its own crashes",
        KernelRight.LoadModules => "Loads drivers into the kernel, and removes them",
        KernelRight.ManageDevices => "Decides who can use which device",
        KernelRight.ReadPairing => "Reads the keys of the machine and of the PC that is paired with it",
        _ => $"Has the right {right} of the kernel",
    };
}
