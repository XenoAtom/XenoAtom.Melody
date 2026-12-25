// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace XenoAtom.Melody.Services;

/// <summary>
/// All services of an image and its targets: the content of <c>boot-plan.json</c>. What each service can get at most is in the <see cref="ServicePolicy"/>.
/// </summary>
public sealed record BootPlan
{
    /// <summary>The name of the file, beside System.</summary>
    public const string FileName = "boot-plan.json";

    /// <summary>The format that this version of Melody reads and writes.</summary>
    public const int KnownFormat = 2;

    /// <summary>Gets the format of the file.</summary>
    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets whether this is a development image. Only then does System offer <see cref="SystemContracts.Development"/>.</summary>
    [JsonPropertyName("development")]
    public bool IsDevelopment { get; init; }

    /// <summary>Gets the time of the source of the image: of its last commit, or what the build says with <c>SOURCE_DATE_EPOCH</c>. No machine with this image is at an earlier time. It is 1970 when nobody knows it.</summary>
    public DateTimeOffset ImageTime { get; init => field = value > DateTimeOffset.UnixEpoch ? value : DateTimeOffset.UnixEpoch; } = DateTimeOffset.UnixEpoch;

    /// <summary>Gets the target that starts when the kernel command line has no <c>melody.target</c>.</summary>
    public required string DefaultTarget { get; init; }

    /// <summary>Gets the targets by their name.</summary>
    public required SortedDictionary<string, PlannedTarget> Targets { get; init; }

    /// <summary>Gets the services, sorted by their id.</summary>
    public required ServiceEntry[] Services { get; init; }

    /// <summary>Reads a <c>boot-plan.json</c>.</summary>
    /// <param name="json">The content of the file.</param>
    /// <returns>The plan. All services and targets that it names exist.</returns>
    /// <exception cref="InvalidDataException">The file cannot be used. The message tells why.</exception>
    public static BootPlan Parse(ReadOnlySpan<byte> json)
    {
        BootPlan plan = ImageFile.Read<BootPlan>(json, FileName, KnownFormat);
        if (plan.FindProblem() is { } problem) throw new InvalidDataException($"{FileName} is not valid: {problem}");
        return plan;
    }

    /// <summary>Gets the content of the file.</summary>
    /// <returns>JSON with indentation and a line feed at the end. What is empty is left out.</returns>
    public string ToJson() => ImageFile.Write(this);

    /// <summary>Finds a service.</summary>
    /// <param name="id">The id of the service.</param>
    /// <returns>The service, or <see langword="null"/>.</returns>
    public ServiceEntry? Find(string id) => Array.Find(Services, service => service.Id == id);

    /// <summary>Finds who offers a contract.</summary>
    /// <param name="contract">The name of the contract.</param>
    /// <param name="major">Its major version.</param>
    /// <param name="provided">What the provider says about the contract.</param>
    /// <returns>The id of the service, <see cref="SystemContracts.Provider"/>, or <see langword="null"/> when nobody offers it.</returns>
    public string? FindProvider(string contract, int major, out ProvidedContract? provided)
    {
        foreach ((string provider, ProvidedContract offered) in GetContracts())
        {
            if (offered.Contract != contract || offered.Version.Major != major) continue;
            provided = offered;
            return provider;
        }
        provided = null;
        return null;
    }

    /// <summary>Gets all contracts of the machine, those of System first.</summary>
    /// <returns>Each contract with the id of the service that offers it, or <see cref="SystemContracts.Provider"/>.</returns>
    public IEnumerable<(string Provider, ProvidedContract Contract)> GetContracts()
    {
        foreach (ProvidedContract contract in SystemContracts.All) yield return (SystemContracts.Provider, contract);
        if (IsDevelopment)
        {
            foreach (ProvidedContract contract in SystemContracts.Development) yield return (SystemContracts.Provider, contract);
        }
        foreach (ServiceEntry service in Services)
        {
            foreach (ProvidedContract contract in service.Manifest.Provides) yield return (service.Id, contract);
        }
    }

    private string? FindProblem()
    {
        if (Targets is null || Services is null || Array.Exists(Services, static service => service?.Path is null || service.Manifest is null)) return "A value is null.";
        foreach (ServiceEntry service in Services)
        {
            if (service.Manifest.FindProblem() is { } problem) return problem;
            if (BootPlanBuilder.IsReserved(service.Id)) return $"No service can have the id {service.Id}. It belongs to the system.";
            if (!ServiceEntry.IsValidPath(service.Path)) return $"'{service.Path}' is not the path of a folder.";
            if (service.FindSettingsProblems().FirstOrDefault() is { } problemOfSettings) return problemOfSettings;
        }
        if (FindSharedSettings(Services).FirstOrDefault() is { } shared) return $"The services {string.Join(" and ", shared)} have the same settings {shared.Key}.";
        if (Services.GroupBy(static service => service.Id).FirstOrDefault(static services => services.Count() > 1) is { } twice) return $"The service {twice.Key} is there twice.";
        if (DefaultTarget is null || !Targets.ContainsKey(DefaultTarget)) return $"The target '{DefaultTarget}' does not exist.";
        foreach ((string name, PlannedTarget target) in Targets)
        {
            if (target is null || Array.IndexOf(target.Services, null) >= 0 || Array.IndexOf(target.Required, null) >= 0) return $"The target {name} is null, or has a value that is null.";
            if (Array.Find(target.Services, id => Find(id) is null) is { } unknown) return $"The target {name} has the service '{unknown}', which does not exist.";
            if (Array.Find(target.Required, id => !target.Services.Contains(id)) is { } missing) return $"The target {name} requires '{missing}', which it does not have.";
        }
        return null;
    }

    /// <summary>Finds the groups of settings that more than one service has. Their values would be in the same file.</summary>
    /// <returns>The ids of the services by the name of the group.</returns>
    internal static IEnumerable<IGrouping<string, string>> FindSharedSettings(IEnumerable<ServiceEntry> services) =>
        services.SelectMany(static service => service.Manifest.Settings.Keys, static (service, group) => (service.Id, Group: group)).GroupBy(static item => item.Group, static item => item.Id).Where(static ids => ids.Count() > 1);
}

/// <summary>A target, with the services of the targets that it includes.</summary>
public sealed record PlannedTarget
{
    /// <summary>Gets the ids of the services.</summary>
    public string[] Services { get; init => field = value ?? []; } = [];

    /// <summary>Gets those without which the system is not usable.</summary>
    public string[] Required { get; init => field = value ?? []; } = [];
}

/// <summary>A service of a <see cref="BootPlan"/>.</summary>
public sealed record ServiceEntry
{
    /// <summary>Gets the folder of the service: relative to the one of System, with <c>/</c>, or absolute.</summary>
    public required string Path { get; init; }

    /// <summary>Gets what the service offers and asks for: its <c>service.json</c>.</summary>
    [JsonPropertyName("service")]
    public required ServiceManifest Manifest { get; init; }

    /// <summary>Gets the values of the image for the settings of the service: an object with what the image sets, by the name of the group.</summary>
    public SortedDictionary<string, JsonElement> Settings { get; init => field = value ?? new(StringComparer.Ordinal); } = new(StringComparer.Ordinal);

    /// <summary>Gets the id of the service.</summary>
    [JsonIgnore]
    public string Id => Manifest.Id;

    /// <summary>Checks the values of the image against the schemas of the service, which can be another version than the one of the image.</summary>
    /// <returns>What is wrong. System can write it into its log, so it names only the first name of each path: the key of an entry can be private.</returns>
    internal IEnumerable<string> FindSettingsProblems()
    {
        SettingsSchema[] schemas = Manifest.ReadSettings();
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (SettingsSchema schema in schemas) groups.Add(schema.Name, "{}");
        foreach ((string name, JsonElement values) in Settings)
        {
            if (Array.Find(schemas, schema => schema.Name == name) is not { } schema)
            {
                yield return $"The image sets values of {name}, and {Id} {Manifest.Version} has no settings with this name.";
                continue;
            }
            var problems = new List<SettingProblem>();
            var checkedValues = SettingsChecker.Read(schema, values, isLayer: false, problems);
            foreach (SecretPlace place in SettingsLayers.FindSecrets(schema, checkedValues)) problems.Add(new SettingProblem(place.Path, "A password cannot come from the image, because everybody who has the image could read it."));
            if (problems.Count == 0) groups[name] = checkedValues.ToJsonString();
            foreach (string problem in problems.Select(problem => DescribeProblem(name, problem.Path.Split('/')[0], problem.Text)).Distinct()) yield return problem;
        }
        if (SettingsChecker.GetMessageSize(groups.Select(static group => (group.Key, group.Value))) is var size and > SettingsChecker.MaxBytes)
            yield return string.Create(CultureInfo.InvariantCulture, $"The values of the image for {Id} have {size} bytes in the message that a service gets at its start, and at most {SettingsChecker.MaxBytes} are possible.");
    }

    /// <summary>Finds the settings of the image that a newer one of the service replaces.</summary>
    /// <returns>A sentence about each one, without its value.</returns>
    internal IEnumerable<string> FindOldSettings()
    {
        foreach (SettingsSchema schema in Manifest.ReadSettings())
        {
            if (!Settings.TryGetValue(schema.Name, out JsonElement values) || values.ValueKind != JsonValueKind.Object) continue;
            foreach (SettingMember old in schema.Root.Members.Where(member => member.ReplacedBy is not null && values.TryGetProperty(member.Name, out _)))
            {
                yield return values.TryGetProperty(old.ReplacedBy!, out _) ? $"The image sets the old setting '{old.Name}' of {schema.Name}, which has no effect beside '{old.ReplacedBy}'. Remove it."
                    : $"The image sets the old setting '{old.Name}' of {schema.Name}. Use '{old.ReplacedBy}' instead.";
            }
        }
    }

    /// <summary>Describes a wrong value of the image.</summary>
    internal static string DescribeProblem(string group, string path, string text) => path.Length == 0 ? $"The values of the image for {group} are not possible. {text}" : $"The value of the image for '{path}' of {group} is not possible. {text}";

    /// <summary>Gets whether the image has the same values for another version of the service.</summary>
    internal bool HasSameSettings(ServiceEntry other) =>
        Settings.Count == other.Settings.Count && Settings.All(group => other.Settings.TryGetValue(group.Key, out JsonElement values) && JsonElement.DeepEquals(group.Value, values));

    /// <summary>Finds out why another version of the service cannot take the place of this one: a change of its settings would need less care than the image wants.</summary>
    internal string? FindRiskProblem(ServiceManifest other)
    {
        SettingsSchema[] others = other.ReadSettings();
        foreach (SettingsSchema schema in Manifest.ReadSettings())
        {
            if (schema.Risk != SettingRisk.None && Array.Find(others, candidate => candidate.Name == schema.Name) is { } changed && changed.Risk != schema.Risk)
                return $"A change of the settings {schema.Name} has the risk {schema.Risk} in the installed version, and {changed.Risk} in {other.Id} {other.Version}. Another version keeps the risk.";
        }
        return null;
    }

    internal static bool IsValidPath(string path) =>
        path.Length > 0 && !path.Contains('\\') && !path.Any(char.IsControl) && path.Split('/').Skip(path[0] == '/' ? 1 : 0).All(static name => name is not ("" or "." or ".."));
}

/// <summary>The contracts that System offers itself. No service can offer them.</summary>
public static class SystemContracts
{
    /// <summary>The id of System as the provider of contracts.</summary>
    public const string Provider = "melody.system";

    /// <summary>Gets the contracts of each image. They have no hash, because no <c>service.json</c> describes them.</summary>
    public static ProvidedContract[] All { get; } =
    [
        new()
        {
            Contract = "melody.services",
            Version = new(1, 0),
            Hash = string.Empty,
            Permissions = new(StringComparer.Ordinal)
            {
                ["control"] = PermissionLevel.Restricted,
                ["power"] = PermissionLevel.Restricted,
            },
        },
        new()
        {
            Contract = "melody.packages",
            Version = new(1, 0),
            Hash = string.Empty,
            Permissions = new(StringComparer.Ordinal) { ["apply"] = PermissionLevel.Restricted },
        },
        new()
        {
            Contract = "melody.settings",
            Version = new(1, 0),
            Hash = string.Empty,
            Permissions = new(StringComparer.Ordinal)
            {
                ["read"] = PermissionLevel.Sensitive,
                ["change"] = PermissionLevel.Restricted,
                ["propose"] = PermissionLevel.Sensitive,
            },
        },
        new()
        {
            Contract = "melody.machine",
            Version = new(1, 0),
            Hash = string.Empty,
        },
    ];

    /// <summary>Gets the contracts that only a development image has besides.</summary>
    public static ProvidedContract[] Development { get; } =
    [
        new()
        {
            Contract = "melody.deploy",
            Version = new(1, 0),
            Hash = string.Empty,
            Permissions = new(StringComparer.Ordinal) { ["deploy"] = PermissionLevel.Development },
        },
        new()
        {
            Contract = "melody.selfhost",
            Version = new(1, 0),
            Hash = string.Empty,
            Permissions = new(StringComparer.Ordinal) { ["change"] = PermissionLevel.Development },
        },
    ];
}

/// <summary>Reads and writes <c>boot-plan.json</c> and <c>policy.json</c>.</summary>
internal static class ImageFile
{
    private static readonly JsonSerializerOptions s_options = new(ImageJson.Default.Options) { AllowDuplicateProperties = false, TypeInfoResolver = ImageJson.Default.WithAddedModifier(ServiceManifest.LeaveOutWhatIsEmpty) };

    internal static T Read<T>(ReadOnlySpan<byte> json, string name, int knownFormat) where T : class
    {
        try
        {
            // First, because another format can have anything.
            int format = JsonSerializer.Deserialize(json, ImageJson.Default.ManifestFormat)?.Format ?? 0;
            if (format != knownFormat) throw new InvalidDataException($"{name} has the format {format}. This version of Melody reads the format {knownFormat}.");
            return JsonSerializer.Deserialize(json, (JsonTypeInfo<T>)s_options.GetTypeInfo(typeof(T)))!;
        }
        catch (JsonException exception)
        {
            // Even the path or the inner exception can contain a dictionary key from the image.
            if (name == BootPlan.FileName) throw new InvalidDataException($"{name} cannot be read. Check the JSON at line {exception.LineNumber + 1}, byte {exception.BytePositionInLine + 1}.");
            throw new InvalidDataException($"{name} cannot be read: {exception.Message}", exception);
        }
    }

    // The same on every system.
    internal static string Write<T>(T value) => JsonSerializer.Serialize(value, (JsonTypeInfo<T>)s_options.GetTypeInfo(typeof(T))).ReplaceLineEndings("\n") + "\n";
}

/// <summary>The types of <c>boot-plan.json</c> and <c>policy.json</c>. A member that is not known is an error, as in <c>service.json</c>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(KebabCaseEnumConverter<ServiceKind>), typeof(KebabCaseEnumConverter<ServiceStart>), typeof(KebabCaseEnumConverter<KernelRight>), typeof(KebabCaseEnumConverter<PermissionLevel>)])]
[JsonSerializable(typeof(BootPlan))]
[JsonSerializable(typeof(ServicePolicy))]
[JsonSerializable(typeof(ManifestFormat))]
internal sealed partial class ImageJson : JsonSerializerContext;
