// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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
    public const int KnownFormat = 1;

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
            if (!ServiceEntry.IsValidPath(service.Path)) return $"'{service.Path}' is not the path of a folder.";
            foreach ((string name, string value) in service.Settings)
            {
                if (service.FindSettingProblem(name, value) is { } wrong) return wrong;
            }
        }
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

    /// <summary>Gets the values of the image for settings of the service, by their name.</summary>
    public SortedDictionary<string, string> Settings { get; init => field = value ?? new(StringComparer.Ordinal); } = new(StringComparer.Ordinal);

    /// <summary>Gets the id of the service.</summary>
    [JsonIgnore]
    public string Id => Manifest.Id;

    /// <summary>Finds out why a setting of the service cannot have a value.</summary>
    internal string? FindSettingProblem(string name, string? value)
    {
        if (!Array.Exists(Manifest.OldSettings, setting => setting.Name == name))
            return $"{Id} has no setting '{name}'. {(Manifest.OldSettings.Length == 0 ? "It has none at all." : $"It has: {string.Join(", ", Manifest.OldSettings.Select(static setting => setting.Name))}.")}";
        return (value is null ? "is null" : SettingDefinition.FindValueProblem(value)) is { } problem ? $"The value for the setting '{name}' of {Id} {problem}." : null;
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
                ["read-settings"] = PermissionLevel.Sensitive,
                ["change-settings"] = PermissionLevel.Restricted,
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
    private static readonly JsonSerializerOptions s_options = new(ImageJson.Default.Options) { TypeInfoResolver = ImageJson.Default.WithAddedModifier(ServiceManifest.LeaveOutWhatIsEmpty) };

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
