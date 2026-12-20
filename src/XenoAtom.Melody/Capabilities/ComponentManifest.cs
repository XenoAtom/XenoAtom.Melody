// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Capabilities;

/// <summary>
/// Isolation profile requested by a component or approved by supervisor policy.
/// Ordered from least privileged (<see cref="App"/>) to most privileged (<see cref="System"/>).
/// </summary>
public enum IsolationProfile
{
    /// <summary>Confined application profile (unprivileged, Landlock v6, seccomp, no ambient access).</summary>
    [JsonStringEnumMemberName("app")]
    App = 0,

    /// <summary>Isolated offline build worker profile (unprivileged, zero network, zero devices).</summary>
    [JsonStringEnumMemberName("build-worker")]
    BuildWorker = 1,

    /// <summary>Trusted system host profile (broker, display, input).</summary>
    [JsonStringEnumMemberName("system")]
    System = 2,
}

/// <summary>
/// Network namespace isolation mode for a component.
/// </summary>
public enum NetworkIsolationMode
{
    /// <summary>Dedicated empty network namespace with no interfaces or routes.</summary>
    [JsonStringEnumMemberName("none")]
    None = 0,

    /// <summary>Dedicated network namespace with only loopback (<c>lo</c>) enabled.</summary>
    [JsonStringEnumMemberName("loopback")]
    LoopbackOnly = 1,
}

/// <summary>
/// Fine-grained directory access rights that can be requested and attenuated by intersection.
/// </summary>
[Flags]
public enum DirectoryRights : uint
{
    /// <summary>No directory access rights.</summary>
    None = 0,

    /// <summary>Open and read regular files beneath the directory.</summary>
    Read = 1u << 0,

    /// <summary>Open and write existing files beneath the directory.</summary>
    Write = 1u << 1,

    /// <summary>Create new regular files and subdirectories beneath the directory.</summary>
    Create = 1u << 2,

    /// <summary>Unlink or remove files and directories beneath the directory.</summary>
    Delete = 1u << 3,

    /// <summary>Execute binaries beneath the directory.</summary>
    Execute = 1u << 4,

    /// <summary>Enumerate directory entries.</summary>
    List = 1u << 5,

    /// <summary>Standard read-only file and listing access.</summary>
    ReadOnly = Read | List,

    /// <summary>Standard read-write access (read, write, create, delete, list).</summary>
    ReadWrite = Read | Write | Create | Delete | List,

    /// <summary>All defined directory rights.</summary>
    All = Read | Write | Create | Delete | Execute | List,
}

/// <summary>
/// Directory access request declared inside a <see cref="ComponentManifest"/>.
/// Names are logical labels resolved strictly by supervisor policy, never arbitrary filesystem paths.
/// </summary>
public sealed class DirectoryRequest
{
    /// <summary>Gets or sets the logical directory capability name (for example <c>app-data</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the requested right names (for example <c>["read", "write"]</c>).</summary>
    public List<string> Rights { get; set; } = [];

    /// <summary>
    /// Parses the string right tokens in <see cref="Rights"/> into a <see cref="DirectoryRights"/> bitmask.
    /// Rejects unknown or empty tokens to fail closed.
    /// </summary>
    /// <param name="parsed">Receives the parsed rights bitmask when valid.</param>
    /// <param name="invalidToken">Receives the first unrecognized token on failure.</param>
    /// <returns><see langword="true"/> if all tokens were recognized; otherwise <see langword="false"/>.</returns>
    public bool TryParseRights(out DirectoryRights parsed, out string? invalidToken)
    {
        parsed = DirectoryRights.None;
        invalidToken = null;
        if (Rights is null || Rights.Count == 0)
        {
            invalidToken = "(empty)";
            return false;
        }

        foreach (string token in Rights)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                invalidToken = token ?? string.Empty;
                return false;
            }

            DirectoryRights bit = token.Trim().ToLowerInvariant() switch
            {
                "read" => DirectoryRights.Read,
                "write" => DirectoryRights.Write,
                "create" => DirectoryRights.Create,
                "delete" => DirectoryRights.Delete,
                "execute" or "exec" => DirectoryRights.Execute,
                "list" => DirectoryRights.List,
                "readonly" or "read-only" => DirectoryRights.ReadOnly,
                "readwrite" or "read-write" => DirectoryRights.ReadWrite,
                _ => DirectoryRights.None,
            };

            if (bit == DirectoryRights.None)
            {
                invalidToken = token;
                return false;
            }

            parsed |= bit;
        }

        return true;
    }
}

/// <summary>
/// Device access request declared inside a <see cref="ComponentManifest"/>.
/// </summary>
public sealed class DeviceRequest
{
    /// <summary>Gets or sets the logical device name (for example <c>render-node</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether read-write access is requested.</summary>
    public bool ReadWrite { get; set; }
}

/// <summary>
/// Resource usage requests declared by a component manifest.
/// </summary>
public sealed class ResourceUsageRequest
{
    /// <summary>Gets or sets requested logical directories.</summary>
    public List<DirectoryRequest> Directories { get; set; } = [];

    /// <summary>Gets or sets requested logical devices.</summary>
    public List<DeviceRequest> Devices { get; set; } = [];

    /// <summary>Gets or sets requested logical service endpoints.</summary>
    public List<string> Services { get; set; } = [];
}

/// <summary>
/// Isolation and resource limit requests declared by a component manifest.
/// </summary>
public sealed class IsolationRequest
{
    /// <summary>Gets or sets the requested isolation profile (defaults to <see cref="IsolationProfile.App"/>).</summary>
    public IsolationProfile Profile { get; set; } = IsolationProfile.App;

    /// <summary>Gets or sets the requested network isolation mode (defaults to <see cref="NetworkIsolationMode.None"/>).</summary>
    public NetworkIsolationMode Network { get; set; } = NetworkIsolationMode.None;

    /// <summary>Gets or sets the optional requested memory limit in MiB.</summary>
    public int? MemoryMiB { get; set; }

    /// <summary>Gets or sets the optional requested CPU quota percentage (1..10000).</summary>
    public int? CpuQuotaPercent { get; set; }

    /// <summary>Gets or sets the optional requested maximum PIDs/threads.</summary>
    public int? MaxPids { get; set; }

    /// <summary>Gets or sets the optional requested maximum open file descriptors.</summary>
    public int? MaxOpenFiles { get; set; }
}

/// <summary>
/// Represents a component's declarative capability <b>request</b> parsed from JSON.
/// A manifest never grants authority by itself; it must be resolved against a supervisor-owned
/// <see cref="PolicyCatalog"/> using <see cref="CapabilityPolicyEvaluator"/>.
/// </summary>
public sealed class ComponentManifest
{
    /// <summary>Maximum number of resource entries permitted in any single manifest list.</summary>
    public const int MaxEntriesPerList = 64;

    /// <summary>Gets or sets the logical component identifier (for example <c>melody.demo</c>).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the requested managed entry assembly filename (for example <c>Melody.Demo.dll</c>).</summary>
    public string Entry { get; set; } = string.Empty;

    /// <summary>Gets or sets requested directories, devices, and services.</summary>
    public ResourceUsageRequest Use { get; set; } = new();

    /// <summary>Gets or sets requested isolation profile and quotas.</summary>
    public IsolationRequest Isolation { get; set; } = new();

    /// <summary>
    /// Parses and validates a JSON <see cref="ComponentManifest"/> using source-generated <see cref="JsonSerializer"/>.
    /// </summary>
    /// <param name="json">The UTF-8 JSON manifest text.</param>
    /// <returns>The validated <see cref="ComponentManifest"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="json"/> is empty.</exception>
    /// <exception cref="InvalidDataException">Thrown when the JSON is malformed or fails structural validation.</exception>
    public static ComponentManifest Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ComponentManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, MelodyJsonContext.Default.ComponentManifest)
                ?? throw new InvalidDataException("Component manifest JSON deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid component manifest JSON: {ex.Message}", ex);
        }

        Validate(manifest);
        return manifest;
    }

    /// <summary>
    /// Attempts to parse and validate a JSON <see cref="ComponentManifest"/>.
    /// </summary>
    /// <param name="json">The JSON manifest text.</param>
    /// <param name="manifest">Receives the parsed manifest on success.</param>
    /// <param name="error">Receives a diagnostic error message on failure.</param>
    /// <returns><see langword="true"/> if parsed and valid; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string json, out ComponentManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Component manifest JSON is empty.";
            return false;
        }

        try
        {
            manifest = Parse(json);
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Serializes this manifest to JSON using the source-generated serializer context.
    /// </summary>
    /// <param name="indented">Whether to format output with indentation.</param>
    /// <returns>Serialized JSON string.</returns>
    public string ToJson(bool indented = false) => indented
        ? JsonSerializer.Serialize(this, MelodyIndentedJsonContext.Default.ComponentManifest)
        : JsonSerializer.Serialize(this, MelodyJsonContext.Default.ComponentManifest);

    /// <summary>
    /// Validates manifest structural invariants (component ID format, entry filename safety, and list bounds).
    /// </summary>
    /// <param name="manifest">The manifest to validate.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="manifest"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown when any invariant is violated.</exception>
    public static void Validate(ComponentManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (!IsValidLogicalName(manifest.Id))
        {
            throw new InvalidDataException($"Invalid component manifest ID '{manifest.Id}'.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Entry) ||
            manifest.Entry.Length > 128 ||
            manifest.Entry.Contains('/') ||
            manifest.Entry.Contains('\\') ||
            manifest.Entry.Contains("..") ||
            manifest.Entry.Contains('\0') ||
            !manifest.Entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Invalid component entry assembly name '{manifest.Entry}'. Expected a single .dll filename.");
        }

        manifest.Use ??= new ResourceUsageRequest();
        manifest.Use.Directories ??= [];
        manifest.Use.Devices ??= [];
        manifest.Use.Services ??= [];
        manifest.Isolation ??= new IsolationRequest();

        if (!Enum.IsDefined(manifest.Isolation.Profile))
        {
            throw new InvalidDataException($"Unsupported isolation profile '{manifest.Isolation.Profile}'.");
        }

        if (!Enum.IsDefined(manifest.Isolation.Network))
        {
            throw new InvalidDataException($"Unsupported network isolation mode '{manifest.Isolation.Network}'.");
        }

        if (manifest.Use.Directories.Count > MaxEntriesPerList ||
            manifest.Use.Devices.Count > MaxEntriesPerList ||
            manifest.Use.Services.Count > MaxEntriesPerList)
        {
            throw new InvalidDataException($"Manifest resource lists must not exceed {MaxEntriesPerList} entries.");
        }

        foreach (DirectoryRequest dir in manifest.Use.Directories)
        {
            if (dir is null || !IsValidLogicalName(dir.Name))
            {
                throw new InvalidDataException($"Invalid logical directory name '{dir?.Name}' in component manifest.");
            }
        }

        foreach (DeviceRequest dev in manifest.Use.Devices)
        {
            if (dev is null || !IsValidLogicalName(dev.Name))
            {
                throw new InvalidDataException($"Invalid logical device name '{dev?.Name}' in component manifest.");
            }
        }

        foreach (string svc in manifest.Use.Services)
        {
            if (!IsValidLogicalName(svc))
            {
                throw new InvalidDataException($"Invalid logical service name '{svc}' in component manifest.");
            }
        }
    }

    /// <summary>
    /// Validates that a logical identifier contains only ASCII letters, digits, <c>.</c>, <c>-</c>, or <c>_</c>
    /// and never looks like a filesystem path.
    /// </summary>
    /// <param name="name">The identifier to validate.</param>
    /// <returns><see langword="true"/> if valid; otherwise <see langword="false"/>.</returns>
    public static bool IsValidLogicalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
        {
            return false;
        }

        if (name is "." or ".." || name.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c is >= 'a' and <= 'z') ||
                      (c is >= 'A' and <= 'Z') ||
                      (c is >= '0' and <= '9') ||
                      c is '.' or '-' or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}
