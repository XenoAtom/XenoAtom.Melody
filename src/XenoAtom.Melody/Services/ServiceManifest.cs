// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace XenoAtom.Melody.Services;

/// <summary>
/// What a service or an app offers and what it asks for: the content of <c>service.json</c>. The build writes it from the attributes, the constructor and the calls.
/// </summary>
/// <remarks>It only asks. What the service really gets is decided by the image. A list that is not in the file is empty.</remarks>
public sealed record ServiceManifest
{
    /// <summary>The name of the file, beside the program of the service.</summary>
    public const string FileName = "service.json";

    /// <summary>The newest format that this version of Melody reads and writes.</summary>
    public const int KnownFormat = 2;

    /// <summary>The greatest size of the file in bytes. The build, System and the reader of packages have the same limit.</summary>
    internal const int MaxLength = 128 * 1024;

    // It has no groups of settings. A service without them still has it, so that an earlier version of Melody can run the service.
    private const int FirstFormat = 1;

    private const int MaxVersionLength = 64;

    private static readonly JsonSerializerOptions s_options = new(ServiceManifestJson.Default.Options) { TypeInfoResolver = ServiceManifestJson.Default.WithAddedModifier(LeaveOutWhatIsEmpty) };

    /// <summary>Gets the format of the file: 2 for a service with <see cref="Settings"/>, otherwise 1.</summary>
    public int Format => Settings.Count > 0 ? KnownFormat : FirstFormat;

    /// <summary>Gets whether this is a service or an app. A file without it is of a service.</summary>
    public ServiceKind Kind { get; init; }

    /// <summary>Gets the id of the service, such as <c>sample.clock</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the version of the service, such as <c>1.2.0</c>.</summary>
    public required string Version { get; init; }

    /// <summary>Gets the assembly with the <c>Main</c> method, beside this file.</summary>
    public required string Entry { get; init; }

    /// <summary>Gets when the service starts.</summary>
    public required ServiceStart Start { get; init; }

    /// <summary>Gets the contracts that the service offers.</summary>
    public ProvidedContract[] Provides { get; init => field = value ?? []; } = [];

    /// <summary>Gets what the service asks for.</summary>
    public ServiceRequests Use { get; init => field = value ?? new(); } = new();

    /// <summary>Gets the conditions that must be true before the service starts.</summary>
    public string[] WaitFor { get; init => field = value ?? []; } = [];

    /// <summary>Gets the conditions that the service can set.</summary>
    public string[] Sets { get; init => field = value ?? []; } = [];

    /// <summary>Gets what can be set from outside.</summary>
    public SettingDefinition[] OldSettings { get; init => field = value ?? []; } = [];

    /// <summary>Gets what can be set from outside: the JSON Schema of each record with a <c>[MelodySettings]</c>, by the name of its group. System checks the values against it, and shows a person its descriptions.</summary>
    public SortedDictionary<string, JsonElement> Settings { get; init => field = value ?? new(StringComparer.Ordinal); } = new(StringComparer.Ordinal);

    /// <summary>Gets the most that the service needs of the machine.</summary>
    public ResourceLimits Limits { get; init => field = value ?? new(); } = new();

    /// <summary>Reads a <c>service.json</c>.</summary>
    /// <param name="json">The content of the file.</param>
    /// <returns>The manifest. All its values are possible.</returns>
    /// <exception cref="InvalidDataException">The file is damaged, has a value that is not possible, or asks for something that this version of Melody does not know. The message tells what.</exception>
    public static ServiceManifest Parse(ReadOnlySpan<byte> json)
    {
        ServiceManifest? manifest;
        try
        {
            // First, because another format can have anything.
            int format = JsonSerializer.Deserialize(json, ServiceManifestJson.Default.ManifestFormat)?.Format ?? 0;
            if (format is not (FirstFormat or KnownFormat)) throw new InvalidDataException($"{FileName} has the format {format}. This version of Melody reads the formats {FirstFormat} and {KnownFormat}.");
            manifest = JsonSerializer.Deserialize(json, (JsonTypeInfo<ServiceManifest>)s_options.GetTypeInfo(typeof(ServiceManifest)));
            if (manifest!.Format > format) throw new InvalidDataException($"{FileName} has settings, which need the format {manifest.Format}, and it has the format {format}.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{FileName} cannot be read: {exception.Message}", exception);
        }
        if (manifest.FindProblem() is { } problem) throw new InvalidDataException($"{FileName} is not valid: {problem}");
        return manifest;
    }

    /// <summary>Gets the content of the file.</summary>
    /// <returns>JSON with indentation and a line feed at the end. What is empty is left out.</returns>
    /// <exception cref="InvalidDataException">A value is not possible. The message tells which one.</exception>
    public string ToJson()
    {
        if (FindProblem() is { } problem) throw new InvalidDataException(problem);

        // The same on every system.
        return JsonSerializer.Serialize(this, (JsonTypeInfo<ServiceManifest>)s_options.GetTypeInfo(typeof(ServiceManifest))).Replace("\r\n", "\n") + "\n";
    }

    /// <summary>Reads the schemas in <see cref="Settings"/>.</summary>
    /// <exception cref="InvalidDataException">The service cannot have one of them, or this version of Melody does not know a part of it.</exception>
    internal SettingsSchema[] ReadSettings()
    {
        if (Kind == ServiceKind.App && Settings.Count > 0) throw new InvalidDataException("An app has no settings.");
        return [.. Settings.Select(group =>
        {
            if (SettingsGroupName.FindWord(Id, group.Key) is null) throw new InvalidDataException($"'{group.Key}' cannot be a group of settings of the service '{Id}'. {SettingsGroupName.Rule}.");
            try
            {
                SettingsSchema schema = SettingsSchema.Parse(group.Value);
                return schema.Name == group.Key ? schema : throw new InvalidDataException($"it is the schema of '{schema.Name}'");
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"The settings '{group.Key}' have a schema that cannot be used: {exception.Message}.", exception);
            }
        })];
    }

    /// <summary>Finds the first value that is not possible.</summary>
    internal string? FindProblem()
    {
        // A null in the file reaches what cannot be null.
        if (Array.Exists(Provides, static contract => contract?.Hash is null) || Array.Exists(Use.Contracts, static contract => contract is null || Array.Exists(contract.Permissions, static permission => permission is null)) || Array.Exists(Use.Devices, static device => device?.Class is null)
            || Array.Exists(OldSettings, static setting => setting is null) || Array.Exists(Use.Programs, static program => program is null)) return "A value is null.";

        // The id and the version are also names of folders.
        foreach (string? name in new[] { Id }.Concat(Provides.Select(static contract => contract.Contract)).Concat(Use.Contracts.Select(static contract => contract.Contract)).Concat(WaitFor).Concat(Sets))
        {
            if (!ServiceName.IsValid(name)) return $"'{name}' is not a valid name. It needs {ServiceName.Rule}.";
        }
        if (!IsVersion(Version)) return $"'{Version}' is not a version such as '1.2.0'.";
        if (Entry is null || !Entry.EndsWith(".dll", StringComparison.Ordinal) || Entry[0] is '.' or '-' || Entry.Any(static c => c is '/' or '\\' || char.IsControl(c))) return $"'{Entry}' is not the name of an assembly beside this file.";
        if (Kind == ServiceKind.App && (Provides.Length > 0 || Sets.Length > 0)) return "An app offers no contract and sets no condition.";
        if (Provides.GroupBy(static contract => (contract.Contract, contract.Version.Major)).FirstOrDefault(static contracts => contracts.Count() > 1) is { } provided) return $"The service offers {provided.Key.Contract} {provided.Key.Major} twice.";
        if (Use.Contracts.GroupBy(static contract => (contract.Contract, contract.Version.Major)).FirstOrDefault(static contracts => contracts.Count() > 1) is { } used) return $"The service uses {used.Key.Contract} {used.Key.Major} twice.";
        if (Provides.SelectMany(static contract => contract.Permissions.Keys).Concat(Use.Contracts.SelectMany(static contract => contract.Permissions)).Concat(Use.Devices.Select(static device => device.Class)).FirstOrDefault(static name => !ServiceName.IsWord(name)) is { } word)
            return $"'{word}' is not the name of a permission or of a class of devices. It has only letters from a to z, digits and hyphens, and starts with a letter.";
        if (Array.Find(Use.Programs, static program => !ServiceName.IsProgram(program)) is { } wrong) return $"'{wrong}' is not the name of a program. {ServiceName.ProgramRule}.";
        foreach (int port in Use.Network?.Listen ?? [])
        {
            if (port is < 1 or > 65535) return $"{port} is not a port. A port is a number from 1 to 65535.";
        }
        foreach (SettingDefinition setting in OldSettings)
        {
            if (setting.FindProblem() is { } problem) return problem;
        }
        if (OldSettings.GroupBy(static setting => setting.Name).FirstOrDefault(static settings => settings.Count() > 1) is { } twice) return $"The service has the setting '{twice.Key}' twice.";
        try
        {
            ReadSettings();
        }
        catch (InvalidDataException exception)
        {
            return exception.Message;
        }
        return Limits.FindProblem();
    }

    /// <summary>Checks a version. It is also a part of the name of a folder.</summary>
    internal static bool IsVersion(string? version) => version is { Length: > 0 and <= MaxVersionLength } && version[0] is >= '0' and <= '9' && version.All(static c => IsLetterOrDigit(c) || c is '.' or '-' or '+');

    private static bool IsLetterOrDigit(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');

    /// <summary>Changes the type information so that empty values are not written.</summary>
    internal static void LeaveOutWhatIsEmpty(JsonTypeInfo type)
    {
        foreach (JsonPropertyInfo property in type.Properties)
        {
            // The reader refuses a file without it, also when it is empty.
            if (property.IsRequired) continue;

            property.ShouldSerialize = static (_, value) => value switch
            {
                null or false or ServiceKind.Service => false,
                ICollection collection => collection.Count > 0,
                ICanBeEmpty part => !part.IsEmpty,
                ResourceLimits limits => limits != new ResourceLimits(),
                _ => true,
            };
        }
    }
}

/// <summary>A contract that a service offers.</summary>
public sealed record ProvidedContract
{
    /// <summary>Gets the name of the contract.</summary>
    public required string Contract { get; init; }

    /// <summary>Gets its version.</summary>
    public required ContractVersion Version { get; init; }

    /// <summary>Gets the hash of its description. Two sides with the same hash have exactly the same contract.</summary>
    public required string Hash { get; init; }

    /// <summary>Gets the permissions of its methods, and how much harm each one can do. Only the provider says this: a client could state a lower level.</summary>
    public SortedDictionary<string, PermissionLevel> Permissions { get; init => field = value ?? new(StringComparer.Ordinal); } = new(StringComparer.Ordinal);
}

/// <summary>A part of a file that is not written when it says nothing.</summary>
internal interface ICanBeEmpty
{
    bool IsEmpty { get; }
}

/// <summary>What a service asks for.</summary>
public sealed record ServiceRequests : ICanBeEmpty
{
    /// <summary>Gets the contracts of other services.</summary>
    public ContractRequest[] Contracts { get; init => field = value ?? []; } = [];

    /// <summary>Gets whether the service asks for all contracts of the machine with all their permissions.</summary>
    public bool AllContracts { get; init; }

    /// <summary>Gets the devices.</summary>
    public DeviceRequest[] Devices { get; init => field = value ?? []; } = [];

    /// <summary>Gets the privileges of the kernel.</summary>
    public KernelRight[] Kernel { get; init => field = value ?? []; } = [];

    /// <summary>Gets the programs of the image that the service starts, such as <c>mke2fs</c>.</summary>
    public string[] Programs { get; init => field = value ?? []; } = [];

    /// <summary>Gets the access to the network of the machine, or <see langword="null"/>.</summary>
    public NetworkRequest? Network { get; init; }

    /// <summary>Gets whether the service needs a directory that stays over restarts and updates.</summary>
    public bool State { get; init; }

    bool ICanBeEmpty.IsEmpty => Contracts.Length == 0 && !AllContracts && Devices.Length == 0 && Kernel.Length == 0 && Programs.Length == 0 && Network is null && !State;
}

/// <summary>A contract that a service calls.</summary>
public sealed record ContractRequest
{
    /// <summary>Gets the name of the contract.</summary>
    public required string Contract { get; init; }

    /// <summary>Gets the version that the service was compiled with.</summary>
    public required ContractVersion Version { get; init; }

    /// <summary>Gets whether the service also runs when no other one offers the contract.</summary>
    [JsonPropertyName("optional")]
    public bool IsOptional { get; init; }

    /// <summary>Gets the permissions for the methods that the service calls.</summary>
    public string[] Permissions { get; init => field = value ?? []; } = [];
}

/// <summary>Devices that a service uses.</summary>
public sealed record DeviceRequest
{
    /// <summary>Gets the class of the devices, such as <c>input</c>.</summary>
    public required string Class { get; init; }

    /// <summary>Gets whether the service also writes to them.</summary>
    public bool ReadWrite { get; init; }
}

/// <summary>The network that a service uses.</summary>
public sealed record NetworkRequest
{
    /// <summary>Gets the ports on which the service listens.</summary>
    public int[] Listen { get; init => field = value ?? []; } = [];
}

/// <summary>Something that can be set from outside of a service: by the image, on the machine or on the kernel command line. It is never a secret.</summary>
public sealed record SettingDefinition
{
    /// <summary>The greatest number of characters of a value.</summary>
    public const int MaxValueLength = 1024;

    /// <summary>Gets the name, such as <c>servers</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets what the setting does and what a value looks like, for the person who sets it.</summary>
    public required string Description { get; init; }

    /// <summary>Gets the value when nobody sets one, or <see langword="null"/>.</summary>
    public string? Default { get; init; }

    /// <summary>Finds the first value that is not possible.</summary>
    internal string? FindProblem()
    {
        if (!ServiceName.IsWord(Name)) return $"'{Name}' is not the name of a setting. It has only letters from a to z, digits and hyphens, and starts with a letter.";
        if (string.IsNullOrWhiteSpace(Description)) return $"The setting '{Name}' has no description.";
        return Default is not null && FindValueProblem(Default) is { } problem ? $"The setting '{Name}' has a default value that {problem}." : null;
    }

    /// <summary>Finds out why a text cannot be the value of any setting. Whether the service understands it is another question.</summary>
    /// <returns>The end of a sentence such as "The value …", or <see langword="null"/>.</returns>
    internal static string? FindValueProblem(string value) =>
        value.Length > MaxValueLength ? $"has more than {MaxValueLength} characters" : value.Any(char.IsControl) ? "has a line break or another control character" : null;
}

/// <summary>What a service gets of the machine at most. What is <see langword="null"/> has the default of the machine.</summary>
public sealed record ResourceLimits
{
    /// <summary>Gets the memory in MiB.</summary>
    public int? MemoryMiB { get; init; }

    /// <summary>Gets the number of processes and threads.</summary>
    public int? Processes { get; init; }

    /// <summary>Gets the time of the processors in percent. Two processors are 200.</summary>
    public int? CpuPercent { get; init; }

    /// <summary>Gets the number of open files.</summary>
    public int? OpenFiles { get; init; }

    /// <summary>Finds the first value that is not possible.</summary>
    internal string? FindProblem()
    {
        foreach ((string name, int? value) in new[] { ("memory", MemoryMiB), ("processes", Processes), ("processor time", CpuPercent), ("open files", OpenFiles) })
        {
            if (value <= 0) return $"The limit for {name} is {value}. It has to be greater than 0.";
        }
        return null;
    }
}

/// <summary>The part of a <c>service.json</c> that every format has.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record ManifestFormat(int Format);

/// <summary>Writes the values of an enum as <c>read-kernel-log</c>.</summary>
internal sealed class KebabCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false) where T : struct, Enum;

/// <summary>The types of <c>service.json</c>. A member that is not known is an error: a service must not start without something that it asks for.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(KebabCaseEnumConverter<ServiceKind>), typeof(KebabCaseEnumConverter<ServiceStart>), typeof(KebabCaseEnumConverter<KernelRight>), typeof(KebabCaseEnumConverter<PermissionLevel>)])]
[JsonSerializable(typeof(ServiceManifest))]
[JsonSerializable(typeof(ManifestFormat))]
internal sealed partial class ServiceManifestJson : JsonSerializerContext;
