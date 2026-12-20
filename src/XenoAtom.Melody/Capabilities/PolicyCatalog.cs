// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Frozen;
using System.Text.Json;

namespace XenoAtom.Melody.Capabilities;

/// <summary>
/// Resource and IPC quota limits enforced on a supervised component.
/// </summary>
/// <param name="MemoryBytes">Maximum cgroup memory usage in bytes.</param>
/// <param name="CpuQuotaPercent">Maximum CPU quota percentage (100 = 1 full core).</param>
/// <param name="MaxPids">Maximum number of processes/threads in the component cgroup.</param>
/// <param name="MaxOpenFiles">Maximum open file descriptors (<c>RLIMIT_NOFILE</c>).</param>
/// <param name="MaxIpcConnections">Maximum concurrent IPC control connections.</param>
/// <param name="MaxPendingRequests">Maximum concurrent in-flight IPC requests.</param>
public sealed record ResourceQuota(
    long MemoryBytes,
    int CpuQuotaPercent,
    int MaxPids,
    int MaxOpenFiles,
    int MaxIpcConnections = 16,
    int MaxPendingRequests = 64)
{
    /// <summary>Conservative default quota for confined <see cref="IsolationProfile.App"/> components.</summary>
    public static ResourceQuota DefaultApp { get; } = new(
        MemoryBytes: 256L * 1024 * 1024,
        CpuQuotaPercent: 100,
        MaxPids: 64,
        MaxOpenFiles: 256,
        MaxIpcConnections: 8,
        MaxPendingRequests: 32);

    /// <summary>Default quota for isolated <see cref="IsolationProfile.BuildWorker"/> invocations.</summary>
    public static ResourceQuota DefaultBuildWorker { get; } = new(
        MemoryBytes: 1536L * 1024 * 1024,
        CpuQuotaPercent: 200,
        MaxPids: 256,
        MaxOpenFiles: 1024,
        MaxIpcConnections: 4,
        MaxPendingRequests: 16);

    /// <summary>Default quota for the trusted <see cref="IsolationProfile.System"/> host.</summary>
    public static ResourceQuota DefaultSystem { get; } = new(
        MemoryBytes: 1024L * 1024 * 1024,
        CpuQuotaPercent: 400,
        MaxPids: 256,
        MaxOpenFiles: 2048,
        MaxIpcConnections: 128,
        MaxPendingRequests: 256);

    /// <summary>
    /// Returns a quota whose every field is the minimum of this quota and <paramref name="ceiling"/>.
    /// </summary>
    /// <param name="ceiling">The supervisor-imposed upper bound.</param>
    /// <returns>The attenuated <see cref="ResourceQuota"/>.</returns>
    public ResourceQuota ClampTo(ResourceQuota ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        return new ResourceQuota(
            MemoryBytes: Math.Clamp(MemoryBytes, 1, ceiling.MemoryBytes),
            CpuQuotaPercent: Math.Clamp(CpuQuotaPercent, 1, ceiling.CpuQuotaPercent),
            MaxPids: Math.Clamp(MaxPids, 1, ceiling.MaxPids),
            MaxOpenFiles: Math.Clamp(MaxOpenFiles, 1, ceiling.MaxOpenFiles),
            MaxIpcConnections: Math.Clamp(MaxIpcConnections, 1, ceiling.MaxIpcConnections),
            MaxPendingRequests: Math.Clamp(MaxPendingRequests, 1, ceiling.MaxPendingRequests));
    }
}

/// <summary>
/// Supervisor-owned mapping from a logical directory name to a concrete host path and maximum rights.
/// </summary>
/// <param name="Name">Logical directory name matching manifest requests.</param>
/// <param name="HostPath">Absolute supervisor-controlled path on disk.</param>
/// <param name="MaxRights">Maximum rights permitted for this directory.</param>
/// <param name="NoSymlinks">Whether to set <c>RESOLVE_NO_SYMLINKS</c> on broker opens.</param>
/// <param name="NoCrossMount">Whether to set <c>RESOLVE_NO_XDEV</c> on broker opens.</param>
public sealed record DirectoryPolicyEntry(
    string Name,
    string HostPath,
    DirectoryRights MaxRights,
    bool NoSymlinks = true,
    bool NoCrossMount = true);

/// <summary>
/// Supervisor-owned mapping from a logical device name to a concrete Linux device node.
/// </summary>
/// <param name="Name">Logical device name matching manifest requests.</param>
/// <param name="DevicePath">Absolute device node path (for example <c>/dev/dri/renderD128</c>).</param>
/// <param name="AllowReadWrite">Whether read-write access is permitted.</param>
/// <param name="AllowIoctl">Whether <c>ioctl</c> operations are permitted on this device.</param>
public sealed record DevicePolicyEntry(
    string Name,
    string DevicePath,
    bool AllowReadWrite = false,
    bool AllowIoctl = false);

/// <summary>
/// Serializable policy rule document used by <see cref="PolicyCatalogDocument"/>.
/// </summary>
public sealed class PolicyRuleDocument
{
    /// <summary>Gets or sets the authorized component identifier.</summary>
    public string ComponentId { get; set; } = string.Empty;

    /// <summary>Gets or sets the exact permitted entry assembly filename.</summary>
    public string AllowedEntry { get; set; } = string.Empty;

    /// <summary>Gets or sets the maximum permitted isolation profile.</summary>
    public IsolationProfile AllowedProfile { get; set; } = IsolationProfile.App;

    /// <summary>Gets or sets the maximum permitted network mode.</summary>
    public NetworkIsolationMode AllowedNetwork { get; set; } = NetworkIsolationMode.None;

    /// <summary>Gets or sets approved logical directory mappings.</summary>
    public List<DirectoryPolicyEntry> Directories { get; set; } = [];

    /// <summary>Gets or sets approved logical device mappings.</summary>
    public List<DevicePolicyEntry> Devices { get; set; } = [];

    /// <summary>Gets or sets approved logical service names.</summary>
    public List<string> AllowedServices { get; set; } = [];

    /// <summary>Gets or sets the maximum allowed resource quota.</summary>
    public ResourceQuota MaxQuota { get; set; } = ResourceQuota.DefaultApp;

    /// <summary>Gets or sets whether Landlock ABI v6 is mandatory (fail-closed) for this component.</summary>
    public bool RequireLandlockV6 { get; set; } = true;
}

/// <summary>
/// Serializable root document for a <see cref="PolicyCatalog"/>.
/// </summary>
public sealed class PolicyCatalogDocument
{
    /// <summary>Gets or sets the schema version (currently 1).</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets or sets the immutable OS generation ID bound to this policy snapshot.</summary>
    public string GenerationId { get; set; } = string.Empty;

    /// <summary>Gets or sets the list of component policy rules.</summary>
    public List<PolicyRuleDocument> Rules { get; set; } = [];
}

/// <summary>
/// Immutable supervisor-owned policy rule governing a single component ID.
/// </summary>
public sealed class PolicyRule
{
    private readonly FrozenDictionary<string, DirectoryPolicyEntry> _directories;
    private readonly FrozenDictionary<string, DevicePolicyEntry> _devices;
    private readonly FrozenSet<string> _allowedServices;

    /// <summary>
    /// Initializes a new immutable <see cref="PolicyRule"/>.
    /// </summary>
    /// <param name="componentId">The component identifier governed by this rule.</param>
    /// <param name="allowedEntry">The exact permitted entry assembly filename.</param>
    /// <param name="allowedProfile">The permitted isolation profile.</param>
    /// <param name="allowedNetwork">The permitted network isolation mode.</param>
    /// <param name="directories">Approved logical directory mappings.</param>
    /// <param name="devices">Approved logical device mappings.</param>
    /// <param name="allowedServices">Approved logical service names.</param>
    /// <param name="maxQuota">Maximum resource quota ceiling.</param>
    /// <param name="requireLandlockV6">Whether Landlock ABI v6 is strictly required.</param>
    /// <exception cref="ArgumentException">Thrown when identifiers or paths are invalid.</exception>
    public PolicyRule(
        string componentId,
        string allowedEntry,
        IsolationProfile allowedProfile,
        NetworkIsolationMode allowedNetwork,
        IEnumerable<DirectoryPolicyEntry>? directories,
        IEnumerable<DevicePolicyEntry>? devices,
        IEnumerable<string>? allowedServices,
        ResourceQuota maxQuota,
        bool requireLandlockV6 = true)
    {
        if (!ComponentManifest.IsValidLogicalName(componentId))
        {
            throw new ArgumentException($"Invalid policy component ID '{componentId}'.", nameof(componentId));
        }

        if (string.IsNullOrWhiteSpace(allowedEntry) ||
            allowedEntry.Contains('/') ||
            allowedEntry.Contains('\\') ||
            allowedEntry.Contains(".."))
        {
            throw new ArgumentException($"Invalid policy allowed entry '{allowedEntry}'.", nameof(allowedEntry));
        }

        ArgumentNullException.ThrowIfNull(maxQuota);
        if (!Enum.IsDefined(allowedProfile) || !Enum.IsDefined(allowedNetwork))
        {
            throw new ArgumentException("Policy isolation profile and network mode must be defined.");
        }
        if (maxQuota.MemoryBytes <= 0 || maxQuota.CpuQuotaPercent <= 0 || maxQuota.MaxPids <= 0 || maxQuota.MaxOpenFiles <= 0 ||
            maxQuota.MaxIpcConnections <= 0 || maxQuota.MaxPendingRequests <= 0)
        {
            throw new ArgumentException("Policy quota limits must be strictly positive.", nameof(maxQuota));
        }

        ComponentId = componentId;
        AllowedEntry = allowedEntry;
        AllowedProfile = allowedProfile;
        AllowedNetwork = allowedNetwork;
        MaxQuota = maxQuota;
        RequireLandlockV6 = requireLandlockV6;

        var directoryMap = new Dictionary<string, DirectoryPolicyEntry>(StringComparer.Ordinal);
        if (directories is not null)
        {
            foreach (DirectoryPolicyEntry entry in directories)
            {
                ArgumentNullException.ThrowIfNull(entry);
                if (!ComponentManifest.IsValidLogicalName(entry.Name))
                {
                    throw new ArgumentException($"Invalid directory policy name '{entry.Name}'.", nameof(directories));
                }

                if (!IsCanonicalAbsolutePath(entry.HostPath) ||
                    entry.MaxRights == DirectoryRights.None || (entry.MaxRights & ~DirectoryRights.All) != 0)
                {
                    throw new ArgumentException($"Directory policy host path '{entry.HostPath}' must be an absolute path.", nameof(directories));
                }

                if (!directoryMap.TryAdd(entry.Name, entry))
                {
                    throw new ArgumentException($"Duplicate directory policy name '{entry.Name}'.", nameof(directories));
                }
            }
        }

        var deviceMap = new Dictionary<string, DevicePolicyEntry>(StringComparer.Ordinal);
        if (devices is not null)
        {
            foreach (DevicePolicyEntry entry in devices)
            {
                ArgumentNullException.ThrowIfNull(entry);
                if (!ComponentManifest.IsValidLogicalName(entry.Name))
                {
                    throw new ArgumentException($"Invalid device policy name '{entry.Name}'.", nameof(devices));
                }

                if (!IsCanonicalAbsolutePath(entry.DevicePath) || !entry.DevicePath.StartsWith("/dev/", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Device policy path '{entry.DevicePath}' must be under /dev/.", nameof(devices));
                }

                if (!deviceMap.TryAdd(entry.Name, entry))
                {
                    throw new ArgumentException($"Duplicate device policy name '{entry.Name}'.", nameof(devices));
                }
            }
        }

        var serviceSet = new HashSet<string>(StringComparer.Ordinal);
        if (allowedServices is not null)
        {
            foreach (string svc in allowedServices)
            {
                if (!ComponentManifest.IsValidLogicalName(svc))
                {
                    throw new ArgumentException($"Invalid service name '{svc}'.", nameof(allowedServices));
                }

                serviceSet.Add(svc);
            }
        }
        _directories = directoryMap.ToFrozenDictionary(StringComparer.Ordinal);
        _devices = deviceMap.ToFrozenDictionary(StringComparer.Ordinal);
        _allowedServices = serviceSet.ToFrozenSet(StringComparer.Ordinal);
    }

    private static bool IsCanonicalAbsolutePath(string? path) =>
        !string.IsNullOrEmpty(path) && path.StartsWith('/') && !path.Contains('\0') &&
        !path.Contains('\\') && (path == "/" ||
        path[1..].Split('/').All(static segment => segment.Length > 0 && segment is not ("." or "..")));

    /// <summary>Gets the component ID governed by this rule.</summary>
    public string ComponentId { get; }

    /// <summary>Gets the exact authorized entry assembly filename.</summary>
    public string AllowedEntry { get; }

    /// <summary>Gets the permitted isolation profile.</summary>
    public IsolationProfile AllowedProfile { get; }

    /// <summary>Gets the permitted network isolation mode.</summary>
    public NetworkIsolationMode AllowedNetwork { get; }

    /// <summary>Gets the approved directory mappings keyed by logical name.</summary>
    public IReadOnlyDictionary<string, DirectoryPolicyEntry> Directories => _directories;

    /// <summary>Gets the approved device mappings keyed by logical name.</summary>
    public IReadOnlyDictionary<string, DevicePolicyEntry> Devices => _devices;

    /// <summary>Gets the approved logical service names.</summary>
    public IReadOnlySet<string> AllowedServices => _allowedServices;

    /// <summary>Gets the supervisor-imposed resource quota ceiling.</summary>
    public ResourceQuota MaxQuota { get; }

    /// <summary>Gets a value indicating whether Landlock ABI v6 is strictly required.</summary>
    public bool RequireLandlockV6 { get; }

    /// <summary>Creates a <see cref="PolicyRule"/> from a <see cref="PolicyRuleDocument"/>.</summary>
    /// <param name="doc">The deserialized rule document.</param>
    /// <returns>An immutable <see cref="PolicyRule"/>.</returns>
    public static PolicyRule FromDocument(PolicyRuleDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return new PolicyRule(
            doc.ComponentId,
            doc.AllowedEntry,
            doc.AllowedProfile,
            doc.AllowedNetwork,
            doc.Directories,
            doc.Devices,
            doc.AllowedServices,
            doc.MaxQuota ?? ResourceQuota.DefaultApp,
            doc.RequireLandlockV6);
    }

    /// <summary>Converts this rule to a serializable <see cref="PolicyRuleDocument"/>.</summary>
    public PolicyRuleDocument ToDocument() => new()
    {
        ComponentId = ComponentId,
        AllowedEntry = AllowedEntry,
        AllowedProfile = AllowedProfile,
        AllowedNetwork = AllowedNetwork,
        Directories = [.. _directories.Values],
        Devices = [.. _devices.Values],
        AllowedServices = [.. _allowedServices],
        MaxQuota = MaxQuota,
        RequireLandlockV6 = RequireLandlockV6,
    };
}

/// <summary>
/// Immutable supervisor-owned catalog of approved component policies bound to a single OS generation.
/// </summary>
public sealed class PolicyCatalog
{
    private readonly FrozenDictionary<string, PolicyRule> _rules;

    /// <summary>
    /// Initializes a new immutable <see cref="PolicyCatalog"/>.
    /// </summary>
    /// <param name="generationId">The OS generation ID this policy snapshot applies to.</param>
    /// <param name="rules">The approved component policy rules.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="generationId"/> is empty or duplicate component IDs exist.</exception>
    public PolicyCatalog(string generationId, IEnumerable<PolicyRule> rules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        ArgumentNullException.ThrowIfNull(rules);

        GenerationId = generationId;
        var ruleMap = new Dictionary<string, PolicyRule>(StringComparer.Ordinal);
        foreach (PolicyRule rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (!ruleMap.TryAdd(rule.ComponentId, rule))
            {
                throw new ArgumentException($"Duplicate policy rule for component '{rule.ComponentId}'.", nameof(rules));
            }
        }
        _rules = ruleMap.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Gets the immutable OS generation identifier bound to this policy catalog.</summary>
    public string GenerationId { get; }

    /// <summary>Gets the policy rules indexed by component ID.</summary>
    public IReadOnlyDictionary<string, PolicyRule> Rules => _rules;

    /// <summary>Attempts to retrieve the policy rule for <paramref name="componentId"/>.</summary>
    public bool TryGetRule(string componentId, out PolicyRule? rule) =>
        _rules.TryGetValue(componentId, out rule);

    /// <summary>Parses a <see cref="PolicyCatalog"/> from JSON.</summary>
    /// <param name="json">UTF-8 JSON representation of a <see cref="PolicyCatalogDocument"/>.</param>
    /// <returns>An immutable <see cref="PolicyCatalog"/>.</returns>
    /// <exception cref="InvalidDataException">Thrown when the JSON is malformed or invalid.</exception>
    public static PolicyCatalog Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        PolicyCatalogDocument doc;
        try
        {
            doc = JsonSerializer.Deserialize(json, MelodyJsonContext.Default.PolicyCatalogDocument)
                ?? throw new InvalidDataException("Policy catalog JSON deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid policy catalog JSON: {ex.Message}", ex);
        }

        if (doc.SchemaVersion != 1)
        {
            throw new InvalidDataException($"Unsupported policy catalog schema version {doc.SchemaVersion}.");
        }

        try
        {
            var rules = new List<PolicyRule>(doc.Rules?.Count ?? 0);
            if (doc.Rules is not null)
            {
                foreach (PolicyRuleDocument ruleDoc in doc.Rules)
                {
                    rules.Add(PolicyRule.FromDocument(ruleDoc));
                }
            }

            return new PolicyCatalog(doc.GenerationId, rules);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"Invalid policy catalog content: {ex.Message}", ex);
        }
    }

    /// <summary>Serializes this catalog to JSON.</summary>
    /// <param name="indented">Whether to indent output.</param>
    /// <returns>The JSON representation.</returns>
    public string ToJson(bool indented = true)
    {
        var doc = new PolicyCatalogDocument
        {
            SchemaVersion = 1,
            GenerationId = GenerationId,
            Rules = [.. _rules.Values.Select(static r => r.ToDocument())],
        };

        return indented
            ? JsonSerializer.Serialize(doc, MelodyIndentedJsonContext.Default.PolicyCatalogDocument)
            : JsonSerializer.Serialize(doc, MelodyJsonContext.Default.PolicyCatalogDocument);
    }
}

/// <summary>
/// Resolved directory grant produced by <see cref="CapabilityPolicyEvaluator"/> after explicit rights intersection.
/// </summary>
/// <param name="Name">Logical directory name.</param>
/// <param name="HostPath">Supervisor-resolved host directory path.</param>
/// <param name="Rights">Attenuated effective rights (intersection of request and policy).</param>
/// <param name="NoSymlinks">Whether symlinks are blocked during resolution.</param>
/// <param name="NoCrossMount">Whether cross-mount traversal is blocked during resolution.</param>
public sealed record ResolvedDirectoryGrant(
    string Name,
    string HostPath,
    DirectoryRights Rights,
    bool NoSymlinks,
    bool NoCrossMount);

/// <summary>
/// Resolved device grant produced by <see cref="CapabilityPolicyEvaluator"/>.
/// </summary>
/// <param name="Name">Logical device name.</param>
/// <param name="DevicePath">Supervisor-resolved Linux device path.</param>
/// <param name="ReadWrite">Whether read-write access is granted.</param>
/// <param name="AllowIoctl">Whether device ioctl access is granted.</param>
public sealed record ResolvedDeviceGrant(
    string Name,
    string DevicePath,
    bool ReadWrite,
    bool AllowIoctl);

/// <summary>
/// Immutable capability grant produced by resolving a <see cref="ComponentManifest"/> against a <see cref="PolicyCatalog"/>.
/// </summary>
public sealed class CapabilityGrant
{
    /// <summary>
    /// Initializes a new <see cref="CapabilityGrant"/>.
    /// </summary>
    public CapabilityGrant(
        string componentId,
        string generationId,
        string entry,
        IsolationProfile profile,
        NetworkIsolationMode network,
        ResourceQuota quota,
        bool requireLandlockV6,
        IReadOnlyDictionary<string, ResolvedDirectoryGrant> directories,
        IReadOnlyDictionary<string, ResolvedDeviceGrant> devices,
        IReadOnlySet<string> services)
    {
        ComponentId = componentId;
        GenerationId = generationId;
        Entry = entry;
        Profile = profile;
        Network = network;
        Quota = quota;
        RequireLandlockV6 = requireLandlockV6;
        Directories = directories.ToFrozenDictionary(StringComparer.Ordinal);
        Devices = devices.ToFrozenDictionary(StringComparer.Ordinal);
        Services = services.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Gets the authorized component ID.</summary>
    public string ComponentId { get; }

    /// <summary>Gets the OS generation ID this grant is bound to.</summary>
    public string GenerationId { get; }

    /// <summary>Gets the authorized entry assembly filename.</summary>
    public string Entry { get; }

    /// <summary>Gets the effective isolation profile.</summary>
    public IsolationProfile Profile { get; }

    /// <summary>Gets the effective network isolation mode.</summary>
    public NetworkIsolationMode Network { get; }

    /// <summary>Gets the effective clamped resource quotas.</summary>
    public ResourceQuota Quota { get; }

    /// <summary>Gets a value indicating whether Landlock ABI v6 is strictly required.</summary>
    public bool RequireLandlockV6 { get; }

    /// <summary>Gets the resolved directory grants keyed by logical name.</summary>
    public IReadOnlyDictionary<string, ResolvedDirectoryGrant> Directories { get; }

    /// <summary>Gets the resolved device grants keyed by logical name.</summary>
    public IReadOnlyDictionary<string, ResolvedDeviceGrant> Devices { get; }

    /// <summary>Gets the resolved logical service names.</summary>
    public IReadOnlySet<string> Services { get; }
}

/// <summary>
/// Outcome of evaluating a <see cref="ComponentManifest"/> against a supervisor-owned <see cref="PolicyCatalog"/>.
/// </summary>
public sealed class PolicyEvaluationResult
{
    private PolicyEvaluationResult(bool isAllowed, CapabilityGrant? grant, IReadOnlyList<string> denialReasons)
    {
        IsAllowed = isAllowed;
        Grant = grant;
        DenialReasons = denialReasons;
    }

    /// <summary>Gets a value indicating whether the manifest was approved by policy.</summary>
    public bool IsAllowed { get; }

    /// <summary>Gets the resolved <see cref="CapabilityGrant"/> when <see cref="IsAllowed"/> is <see langword="true"/>.</summary>
    public CapabilityGrant? Grant { get; }

    /// <summary>Gets the explicit denial reasons when <see cref="IsAllowed"/> is <see langword="false"/>.</summary>
    public IReadOnlyList<string> DenialReasons { get; }

    /// <summary>Creates an approved evaluation result.</summary>
    public static PolicyEvaluationResult Allow(CapabilityGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return new PolicyEvaluationResult(true, grant, []);
    }

    /// <summary>Creates a denied evaluation result.</summary>
    public static PolicyEvaluationResult Deny(IReadOnlyList<string> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        return new PolicyEvaluationResult(false, null, reasons.Count == 0 ? ["Denied by policy."] : reasons);
    }
}

/// <summary>
/// Evaluates untrusted <see cref="ComponentManifest"/> requests against a supervisor-owned <see cref="PolicyCatalog"/>.
/// Enforces fail-closed denial of unapproved components, profiles, devices, services, and directories,
/// and computes explicit rights intersection and quota clamping.
/// </summary>
public static class CapabilityPolicyEvaluator
{
    /// <summary>
    /// Evaluates <paramref name="manifest"/> against <paramref name="catalog"/>.
    /// </summary>
    /// <param name="catalog">The supervisor-owned policy catalog.</param>
    /// <param name="manifest">The component's capability request.</param>
    /// <returns>A <see cref="PolicyEvaluationResult"/> containing either a resolved grant or explicit denial reasons.</returns>
    public static PolicyEvaluationResult Evaluate(PolicyCatalog catalog, ComponentManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(manifest);

        var denials = new List<string>();
        try
        {
            ComponentManifest.Validate(manifest);
        }
        catch (InvalidDataException ex)
        {
            denials.Add(ex.Message);
            return PolicyEvaluationResult.Deny(denials);
        }

        if (!catalog.TryGetRule(manifest.Id, out PolicyRule? rule) || rule is null)
        {
            denials.Add($"Component '{manifest.Id}' is not authorized in policy catalog for generation '{catalog.GenerationId}'.");
            return PolicyEvaluationResult.Deny(denials);
        }

        if (!string.Equals(manifest.Entry, rule.AllowedEntry, StringComparison.Ordinal))
        {
            denials.Add($"Component '{manifest.Id}' requested entry '{manifest.Entry}', but policy requires '{rule.AllowedEntry}'.");
        }

        // Reject privilege escalation of isolation profile (e.g. an app requesting system or build-worker).
        if ((int)manifest.Isolation.Profile > (int)rule.AllowedProfile)
        {
            denials.Add($"Component '{manifest.Id}' requested isolation profile '{manifest.Isolation.Profile}', exceeding allowed '{rule.AllowedProfile}'.");
        }

        // Reject network privilege escalation.
        if ((int)manifest.Isolation.Network > (int)rule.AllowedNetwork)
        {
            denials.Add($"Component '{manifest.Id}' requested network mode '{manifest.Isolation.Network}', exceeding allowed '{rule.AllowedNetwork}'.");
        }

        // Resolve requested directories via explicit rights intersection.
        var resolvedDirs = new Dictionary<string, ResolvedDirectoryGrant>(StringComparer.Ordinal);
        foreach (DirectoryRequest dirReq in manifest.Use.Directories)
        {
            if (resolvedDirs.ContainsKey(dirReq.Name))
            {
                denials.Add($"Duplicate directory request '{dirReq.Name}'.");
                continue;
            }

            if (!rule.Directories.TryGetValue(dirReq.Name, out DirectoryPolicyEntry? policyDir))
            {
                denials.Add($"Directory '{dirReq.Name}' is not permitted by policy for component '{manifest.Id}'.");
                continue;
            }

            if (!dirReq.TryParseRights(out DirectoryRights requestedRights, out string? badToken))
            {
                denials.Add($"Directory '{dirReq.Name}' requested unknown right '{badToken}'.");
                continue;
            }

            DirectoryRights effectiveRights = requestedRights & policyDir.MaxRights;
            if (requestedRights != DirectoryRights.None && effectiveRights == DirectoryRights.None)
            {
                denials.Add($"Directory '{dirReq.Name}' requested rights '{requestedRights}' have empty intersection with policy rights '{policyDir.MaxRights}'.");
                continue;
            }

            resolvedDirs.Add(
                dirReq.Name,
                new ResolvedDirectoryGrant(
                    dirReq.Name,
                    policyDir.HostPath,
                    effectiveRights,
                    policyDir.NoSymlinks,
                    policyDir.NoCrossMount));
        }

        // Resolve requested devices (strict allowlist + deny RW escalation).
        var resolvedDevices = new Dictionary<string, ResolvedDeviceGrant>(StringComparer.Ordinal);
        foreach (DeviceRequest devReq in manifest.Use.Devices)
        {
            if (resolvedDevices.ContainsKey(devReq.Name))
            {
                denials.Add($"Duplicate device request '{devReq.Name}'.");
                continue;
            }

            if (!rule.Devices.TryGetValue(devReq.Name, out DevicePolicyEntry? policyDev))
            {
                denials.Add($"Device '{devReq.Name}' is not permitted by policy for component '{manifest.Id}'.");
                continue;
            }

            if (devReq.ReadWrite && !policyDev.AllowReadWrite)
            {
                denials.Add($"Device '{devReq.Name}' read-write access is denied by policy for component '{manifest.Id}'.");
                continue;
            }

            resolvedDevices.Add(
                devReq.Name,
                new ResolvedDeviceGrant(
                    devReq.Name,
                    policyDev.DevicePath,
                    devReq.ReadWrite && policyDev.AllowReadWrite,
                    policyDev.AllowIoctl));
        }

        // Resolve requested services (strict allowlist).
        var resolvedServices = new HashSet<string>(StringComparer.Ordinal);
        foreach (string serviceName in manifest.Use.Services)
        {
            if (!rule.AllowedServices.Contains(serviceName))
            {
                denials.Add($"Service '{serviceName}' is not permitted by policy for component '{manifest.Id}'.");
                continue;
            }

            resolvedServices.Add(serviceName);
        }

        // Validate optional requested quotas (must be positive when specified) and clamp to policy ceiling.
        if (manifest.Isolation.MemoryMiB is <= 0)
        {
            denials.Add("Requested MemoryMiB must be positive.");
        }

        if (manifest.Isolation.CpuQuotaPercent is <= 0)
        {
            denials.Add("Requested CpuQuotaPercent must be positive.");
        }

        if (manifest.Isolation.MaxPids is <= 0)
        {
            denials.Add("Requested MaxPids must be positive.");
        }

        if (manifest.Isolation.MaxOpenFiles is <= 0)
        {
            denials.Add("Requested MaxOpenFiles must be positive.");
        }

        if (denials.Count > 0)
        {
            return PolicyEvaluationResult.Deny(denials);
        }

        long requestedMemBytes = manifest.Isolation.MemoryMiB.HasValue
            ? checked((long)manifest.Isolation.MemoryMiB.Value * 1024L * 1024L)
            : rule.MaxQuota.MemoryBytes;

        var requestedQuota = new ResourceQuota(
            MemoryBytes: requestedMemBytes,
            CpuQuotaPercent: manifest.Isolation.CpuQuotaPercent ?? rule.MaxQuota.CpuQuotaPercent,
            MaxPids: manifest.Isolation.MaxPids ?? rule.MaxQuota.MaxPids,
            MaxOpenFiles: manifest.Isolation.MaxOpenFiles ?? rule.MaxQuota.MaxOpenFiles,
            MaxIpcConnections: rule.MaxQuota.MaxIpcConnections,
            MaxPendingRequests: rule.MaxQuota.MaxPendingRequests);

        ResourceQuota effectiveQuota = requestedQuota.ClampTo(rule.MaxQuota);

        var grant = new CapabilityGrant(
            componentId: manifest.Id,
            generationId: catalog.GenerationId,
            entry: rule.AllowedEntry,
            profile: manifest.Isolation.Profile,
            network: manifest.Isolation.Network,
            quota: effectiveQuota,
            requireLandlockV6: rule.RequireLandlockV6 || manifest.Isolation.Profile != IsolationProfile.System,
            directories: resolvedDirs,
            devices: resolvedDevices,
            services: resolvedServices);

        return PolicyEvaluationResult.Allow(grant);
    }
}
