// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What System has found of an installed package on the disk.</summary>
/// <param name="Manifest">Its <c>service.json</c>.</param>
/// <param name="AppFolder">The absolute path of the folder with its program.</param>
internal sealed record PackageFiles(ServiceManifest Manifest, string AppFolder);

/// <summary>
/// The services of the image with the installed packages that fit it, and what each package asks for. System computes it at each start of the normal system and for each set that
/// <c>melody.update</c> gives it. It believes nothing of the set that it can check: who vouches for a package limits its rights, a person has to have accepted them, and some services of the image
/// keep their place whatever happens.
/// </summary>
/// <param name="Image">The original plan. It tells which services belong to the image even when a package replaces one.</param>
/// <param name="Installed">The plan and the policy.</param>
/// <param name="Set">The set.</param>
/// <param name="LeftOut">The packages of the set that do not run, with the reason and what to do.</param>
/// <param name="Rights">What each package asks for, by its id, as far as its files could be read.</param>
internal sealed record PackagePlan(BootPlan Image, DeploymentPlan Installed, PackageSet Set, LeftOutPackage[] LeftOut, IReadOnlyDictionary<string, PackageRight[]> Rights)
{
    /// <summary>
    /// The services that no package can replace: the one that installs and takes back packages, and those through which the PC reaches the machine. They change with an image, which the machine leaves
    /// by itself when it does not work.
    /// </summary>
    internal static readonly string[] Irreplaceable = [PackageLayout.UpdateService, "melody.network", "melody.devlink"];

    /// <summary>The app that asks a person whether a change of settings is allowed. Its answers count, so only an image brings it.</summary>
    internal const string SettingsPage = "melody.settings-page";

    /// <summary>The contract with the settings, and the permission to change them. Whoever has it can also answer for a person.</summary>
    private const string SettingsContract = "melody.settings", ChangePermission = "change";

    /// <summary>The contract that changes the set. System gives it to <c>melody.update</c> alone.</summary>
    internal const string PackagesContract = "melody.packages";

    /// <summary>Gets the image alone, for the modes that run no package, or when the set cannot be read.</summary>
    /// <param name="image">The plan and the policy of the image.</param>
    internal static PackagePlan FromImage(DeploymentPlan image) => new(image.Plan, image, PackageSet.Empty, [], new Dictionary<string, PackageRight[]>());

    /// <summary>Puts the packages of a set beside the services of the image.</summary>
    /// <param name="image">The plan and the policy of the image.</param>
    /// <param name="set">The set, without the mistakes that <see cref="PackageSet.FindProblem"/> finds.</param>
    /// <param name="read">Reads the files of a package. It throws <see cref="InvalidDataException"/>, <see cref="IOException"/>, <see cref="UnauthorizedAccessException"/> or
    /// <see cref="LinuxException"/> when they cannot be used.</param>
    /// <param name="isStrict">Whether the paired PC is refused as a source, also in a development image.</param>
    /// <param name="assumeAccepted">The id of a package whose rights count as accepted, so that its other mistakes are found, or <see langword="null"/>.</param>
    /// <returns>The plan. Each package that does not fit is left out, and the rest of the system runs.</returns>
    internal static PackagePlan Create(DeploymentPlan image, PackageSet set, Func<PackageEntry, PackageFiles> read, bool isStrict, string? assumeAccepted)
    {
        var leftOut = new List<LeftOutPackage>();
        var candidates = new List<Candidate>();
        foreach (PackageEntry entry in set.Packages)
        {
            if (Check(image, entry, read, isStrict, out Candidate? candidate) is { } problem) leftOut.Add(new LeftOutPackage(entry.Id, problem));
            else candidates.Add(candidate!);
        }

        var rights = new Dictionary<string, PackageRight[]>(StringComparer.Ordinal);
        while (true)
        {
            DeploymentPlan plan = Compose(image, candidates);
            var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (Candidate candidate in candidates)
            {
                PackageEntry entry = candidate.Entry;
                PackageRight[] asked = RightLevels.List(plan.Plan, candidate.Files.Manifest, candidate.Replaced?.Manifest);
                rights[entry.Id] = asked;
                foreach (PackageRight right in asked.Where(right => right.Level > candidate.Level))
                    Add(entry.Id, new PlanError(PlanError.NotTrusted, $"{entry.Id} {entry.Version} asks for {right.Name} ({right.Level}: {right.Description}), and this image trusts {Describe(entry.Source)} only with {candidate.Level}.").ToString());
                if (entry.Id == assumeAccepted) continue;
                PackageRight[] missing = [.. asked.Where(right => RightLevels.NeedsAcceptance(right, entry.Accepted))];
                if (missing.Length > 0)
                {
                    Add(entry.Id, new PlanError(PlanError.NotAccepted, $"{entry.Id} {entry.Version} asks for {string.Join(", ", missing.Select(static right => $"{right.Name} ({right.Level}: {right.Description})"))}, which nobody has accepted. " +
                        $"Install it again and accept {(missing.Length == 1 ? "it" : "them")}: {string.Join(' ', missing.Select(static right => $"--accept {right.Name}"))}.").ToString());
                }
            }

            if (errors.Count == 0)
            {
                PlanError[] mistakes = plan.FindErrors();
                foreach (PlanError mistake in mistakes)
                {
                    foreach (string service in mistake.Services.Where(service => candidates.Exists(candidate => candidate.Entry.Id == service)))
                        Add(service, mistake.Code == PlanError.NoProvider ? $"{mistake} Install a package that offers it first, or a version of {service} that does not need it." : mistake.ToString());
                }

                // The image fits together by itself, so a package has broken it: no plan with a mistake runs.
                if (errors.Count == 0 && mistakes.Length > 0 && FindBreaking(plan.Plan, candidates, mistakes) is { } breaking)
                {
                    Add(breaking.Entry.Id, new PlanError(PlanError.WrongPackage, $"The services of the image do not work with {breaking.Entry.Id} {breaking.Entry.Version}, which " +
                        $"{(breaking.Replaced is null ? "offers a contract that they use" : "replaces the one of the image")}: {string.Join(' ', mistakes.Select(static mistake => mistake.ToString()))}").ToString());
                }
                if (errors.Count == 0) return new PackagePlan(image.Plan, plan, set, [.. leftOut.OrderBy(static package => package.Id, StringComparer.Ordinal)], rights);
            }

            foreach ((string id, List<string> messages) in errors)
            {
                leftOut.Add(new LeftOutPackage(id, string.Join(' ', messages.Distinct())));
                candidates.RemoveAll(candidate => candidate.Entry.Id == id);
            }

            void Add(string id, string message)
            {
                if (!errors.TryGetValue(id, out List<string>? messages)) errors.Add(id, messages = []);
                messages.Add(message);
            }
        }
    }

    /// <summary>Reads the set that runs from the state directory of <c>melody.update</c>, without following a link, and believes no length.</summary>
    /// <param name="root">The state directory of <c>melody.update</c>.</param>
    /// <returns>The set, or <see cref="PackageSet.Empty"/> when nothing was installed.</returns>
    /// <exception cref="InvalidDataException">A file is damaged.</exception>
    /// <exception cref="IOException">A file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A part of a path is a link.</exception>
    /// <exception cref="LinuxException">A part of a path is a link, or cannot be opened.</exception>
    internal static PackageSet ReadCurrentSet(string root)
    {
        int number = ReadCurrentNumber(root);
        if (number == 0) return PackageSet.Empty;
        string path = Path.Combine(root, PackageLayout.GetSetPath(number));
        PackageSet set = PackageSet.Parse(Read(path, PackageSet.MaxLength));
        return set.Number == number ? set : throw new InvalidDataException($"'{path}' has the set {set.Number}.");
    }

    /// <summary>Reads only the number of the set that <see cref="ReadCurrentSet"/> reads. It is 0 when nothing was installed.</summary>
    /// <inheritdoc cref="ReadCurrentSet" path="/param|/exception"/>
    internal static int ReadCurrentNumber(string root)
    {
        string current = Path.Combine(root, PackageLayout.CurrentFile);
        if (!File.Exists(current)) return 0;
        string text = Encoding.UTF8.GetString(Read(current, 32));
        return PackageLayout.ParseCurrent(text) is { } number and >= 0 ? number : throw new InvalidDataException($"'{current}' does not have the number of a set.");
    }

    // At most a length, and nothing that a link points to.
    private static byte[] Read(string path, int maxLength)
    {
        using FileStream file = SecureDirectory.OpenReadPath(path);
        var content = new byte[maxLength + 1];
        int length = file.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
        if (length > maxLength) throw new InvalidDataException($"'{path}' has more than {maxLength} bytes.");
        return content[..length];
    }

    /// <summary>Reads the files of a package below the state directory of <c>melody.update</c>, without following a link: that service could have put one there, to a file of another one.</summary>
    /// <param name="root">The state directory of <c>melody.update</c>.</param>
    /// <param name="entry">The package.</param>
    /// <returns>The files.</returns>
    /// <exception cref="InvalidDataException">The files are not those of the package.</exception>
    /// <exception cref="IOException">A file is missing, or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A part of a path is a link.</exception>
    /// <exception cref="LinuxException">A part of a path is a link, or cannot be opened.</exception>
    internal static PackageFiles ReadFiles(string root, PackageEntry entry)
    {
        string folder = Path.GetFullPath(Path.Combine(root, PackageLayout.GetFolder(entry)));
        ServiceManifest manifest = ServiceManifest.Parse(Read(Path.Combine(folder, ServiceManifest.FileName), ServiceManifest.MaxLength));
        if (manifest.Id != entry.Id || manifest.Version != entry.Version)
            throw new InvalidDataException($"Its {ServiceManifest.FileName} is the one of {manifest.Id} {manifest.Version}.");
        string app = Path.Combine(folder, PackageLayout.AppFolder);
        using (var directory = new SecureDirectory(app))
        using (directory.OpenRead(manifest.Entry))
        {
            // It is there, and not a link.
        }
        return new PackageFiles(manifest, app.Replace('\\', '/'));
    }

    // Everything that can be checked of one package alone.
    private static string? Check(DeploymentPlan image, PackageEntry entry, Func<PackageEntry, PackageFiles> read, bool isStrict, out Candidate? candidate)
    {
        candidate = null;
        bool isDevelopment = image.Plan.IsDevelopment;
        PermissionLevel? level = isStrict && entry.Source == PackageSource.Pc ? null : PackageSource.GetLevel(entry.Source, image.Policy.Trust, isDevelopment);
        if (level is not { } trusted)
        {
            string why = entry.Source != PackageSource.Pc ? "which this image does not trust. Another owner needs [assembly: TrustedOwner(\"<name>\", <level>)] in the project of the image"
                : isDevelopment ? "and the machine has started with melody.strict=1, so it trusts what a release image does" : "which only a development image trusts";
            return Error(PlanError.NotTrusted, $"{entry.Id} {entry.Version} comes from {Describe(entry.Source)}, {why}.");
        }

        PackageFiles files;
        try
        {
            files = read(entry);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or LinuxException)
        {
            return Error(PlanError.WrongPackage, $"The files of {entry.Id} {entry.Version} on the disk cannot be used: {exception.Message} Install it again.");
        }

        if (Array.Exists(files.Manifest.Use.Contracts, static request => request.Contract == PackagesContract))
            return Error(PlanError.WrongPackage, $"{entry.Id} {entry.Version} asks for {PackagesContract}, which System gives to {PackageLayout.UpdateService} alone: it would install packages without their checks.");
        if (files.Manifest.Use.AllContracts || Array.Exists(files.Manifest.Use.Contracts, static request => request.Contract == SettingsContract && request.Permissions.Contains(ChangePermission)))
            return Error(PlanError.WrongPackage, $"{entry.Id} {entry.Version} asks for {(files.Manifest.Use.AllContracts ? "all contracts, and so for " : string.Empty)}{SettingsContract}/{ChangePermission}, which no package gets: it could answer for a person. It can ask for {SettingsContract}/propose, and then a person decides.");
        if (files.Manifest.HasSecrets())
            return Error(PlanError.WrongPackage, $"{entry.Id} {entry.Version} has a password among its settings. Only a service of the image can get one, and no package can, whatever its name is.");
        if (entry.Id == SettingsPage) return Error(PlanError.WrongPackage, $"No package can be {entry.Id}: it answers for a person whether a change of settings is allowed. Only an image brings it.");

        int uid = entry.User;
        ServiceEntry? replaced = image.Plan.Find(entry.Id);
        if (replaced is not null && Irreplaceable.Contains(entry.Id))
            return Error(PlanError.WrongPackage, $"No package can replace {entry.Id}: without it, nobody could take the package back, or the PC could not reach the machine. A new image brings another version of it.");

        // Also where the image has none, as a release image without the door of the PC.
        const string OnlyTheImage = "only an image brings the service that installs packages, and those through which the PC reaches the machine.";
        if (Irreplaceable.Contains(entry.Id)) return Error(PlanError.WrongPackage, $"No package can be {entry.Id}: {OnlyTheImage}");
        if (Array.Find(files.Manifest.Provides, static offer => Irreplaceable.Contains(offer.Contract)) is { } door) return Error(PlanError.WrongPackage, $"No package can offer {door.Contract}: {OnlyTheImage}");
        if (replaced is not null)
        {
            if (image.Plan.Targets.FirstOrDefault(target => target.Value.Required.Contains(entry.Id)) is { Value: not null } required)
                return Error(PlanError.WrongPackage, $"No package can replace {entry.Id}, because the target {required.Key} requires it, and System ends when it fails. A new image brings another version of it.");
            if (FindRequiredUser(image.Plan, entry.Id) is { } user)
                return Error(PlanError.WrongPackage, $"No package can replace {entry.Id}, because {user.Service} needs it, which the target {user.Target} requires, and System ends when that fails. A new image brings another version of it.");
            if (PackageVersion.Parse(files.Manifest.Version) is not { } version || PackageVersion.Parse(replaced.Manifest.Version) is not { } imageVersion || version.CompareTo(imageVersion) <= 0)
                return Error(PlanError.WrongPackage, $"The image has {entry.Id} {replaced.Manifest.Version}, which is not older than the package {entry.Version}, so the one of the image runs. Install a newer version, or remove the package.");
            if (replaced.FindRiskProblem(files.Manifest) is { } risk) return Error(PlanError.WrongSetting, risk);

            // The data of the service belongs to its user, so the package keeps it.
            uid = image.Policy.Find(entry.Id)!.Uid;
        }

        ServiceEntry service = new()
        {
            Path = files.AppFolder,
            Manifest = files.Manifest,
            Settings = replaced?.Settings ?? [],
        };
        candidate = new Candidate(entry, files, service, replaced, trusted, uid);
        return null;

        static string Error(string code, string message) => new PlanError(code, message).ToString();
    }

    // The image without the services that packages replace, and with the packages. They get exactly what they ask for: everything above Normal was accepted, or the package is left out.
    // A new service belongs to the default target. A new app belongs to none: it starts when somebody asks for it, and not again after a crash. A replacement keeps the targets of the image.
    private static DeploymentPlan Compose(DeploymentPlan image, List<Candidate> candidates)
    {
        var targets = new SortedDictionary<string, PlannedTarget>(image.Plan.Targets, StringComparer.Ordinal);
        PlannedTarget main = targets[image.Plan.DefaultTarget];
        targets[image.Plan.DefaultTarget] = main with
        {
            Services = [.. main.Services, .. candidates.Where(static candidate => candidate.Replaced is null && candidate.Service.Manifest.Kind != ServiceKind.App).Select(static candidate => candidate.Entry.Id)],
        };
        BootPlan plan = image.Plan with
        {
            Targets = targets,
            Services = [.. image.Plan.Services.Where(service => !candidates.Exists(candidate => candidate.Entry.Id == service.Id)).Concat(candidates.Select(static candidate => candidate.Service)).OrderBy(static service => service.Id, StringComparer.Ordinal)],
        };

        // Nothing is granted of a contract that nobody offers now. When a later plan has its provider, the rights are listed again.
        IEnumerable<ServiceRule> rules = candidates.Select(candidate =>
        {
            ServiceManifest manifest = candidate.Files.Manifest;
            ServiceManifest offered = manifest with { Use = manifest.Use with { Contracts = [.. manifest.Use.Contracts.Where(request => plan.FindProvider(request.Contract, request.Version.Major, out _) is not null)] } };
            return DeploymentPlan.CreateRule(plan, offered, candidate.Uid) with { Signer = candidate.Entry.Source };
        });
        ServicePolicy policy = image.Policy with { Rules = [.. image.Policy.Rules.Where(rule => !candidates.Exists(candidate => candidate.Entry.Id == rule.Id)).Concat(rules).OrderBy(static rule => rule.Id, StringComparer.Ordinal)] };
        return new DeploymentPlan(plan, policy, null);
    }

    /// <summary>
    /// Finds the package that the mistakes of a plan come from, whose services do not name one: the first that offers a contract that a service of a mistake uses, else the first that replaces a
    /// service of the image, else the last one. So each round leaves one out, and the image alone is left at worst.
    /// </summary>
    private static Candidate? FindBreaking(BootPlan plan, List<Candidate> candidates, PlanError[] mistakes)
    {
        ServiceEntry[] named = [.. mistakes.SelectMany(static mistake => mistake.Services).Distinct().Select(plan.Find).OfType<ServiceEntry>()];
        return candidates.Find(candidate => candidate.Replaced is null && Array.Exists(candidate.Files.Manifest.Provides,
                offer => Array.Exists(named, service => Array.Exists(service.Manifest.Use.Contracts, request => request.Contract == offer.Contract))))
            ?? candidates.Find(static candidate => candidate.Replaced is not null)
            ?? candidates.LastOrDefault();
    }

    /// <summary>Finds a required service that needs another one, through the conditions that it waits for or the contracts that it cannot do without, also through others.</summary>
    /// <returns>The target and the required service, or <see langword="null"/>.</returns>
    private static (string Target, string Service)? FindRequiredUser(BootPlan plan, string id)
    {
        foreach ((string target, PlannedTarget planned) in plan.Targets)
        {
            foreach (string required in planned.Required)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal) { required };
                var next = new Queue<string>([required]);
                while (next.TryDequeue(out string? service))
                {
                    if (plan.Find(service) is not { } entry) continue;
                    IEnumerable<string?> needed = entry.Manifest.WaitFor.Select(condition => Array.Find(plan.Services, setter => setter.Manifest.Sets.Contains(condition))?.Id)
                        .Concat(entry.Manifest.Use.Contracts.Where(static request => !request.IsOptional).Select(request => plan.FindProvider(request.Contract, request.Version.Major, out _)));
                    foreach (string? other in needed)
                    {
                        if (other == id) return (target, required);
                        if (other is not null && seen.Add(other)) next.Enqueue(other);
                    }
                }
            }
        }
        return null;
    }

    private static string Describe(string source) => source == PackageSource.Pc ? "the paired PC" : source;

    /// <summary>A package that can run as far as it alone is concerned.</summary>
    private sealed record Candidate(PackageEntry Entry, PackageFiles Files, ServiceEntry Service, ServiceEntry? Replaced, PermissionLevel Level, int Uid);
}
