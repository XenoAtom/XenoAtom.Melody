// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Loads the supervisor-owned <see cref="PolicyCatalog"/> from disk (<c>/melody/config/policy.json</c>)
/// when present, or constructs the strict built-in V1 least-privilege policy catalog granting minimal
/// rights to <c>melody.demo</c> and <c>melody.selftest</c>.
/// </summary>
public static class DefaultPolicyFactory
{
    /// <summary>Default supervisor-owned policy catalog file path inside Melody OS.</summary>
    public const string DefaultPolicyPath = "/melody/config/policy.json";

    /// <summary>Component identifier for the confined V1b sample application.</summary>
    public const string DemoComponentId = "melody.demo";

    /// <summary>Entry assembly filename for the confined V1b sample application.</summary>
    public const string DemoEntryAssembly = "XenoAtom.Melody.DemoApp.dll";

    /// <summary>Logical directory name granted to <see cref="DemoComponentId"/>.</summary>
    public const string DemoDirectoryName = "app-data";

    /// <summary>Logical compositor graphics service name granted to <see cref="DemoComponentId"/>.</summary>
    public const string GraphicsServiceName = "melody.graphics";

    /// <summary>Component identifier for the isolated .NET SDK self-test component.</summary>
    public const string SelfTestComponentId = "melody.selftest";

    /// <summary>Entry assembly filename for the isolated .NET SDK self-test component.</summary>
    public const string SelfTestEntryAssembly = "XenoAtom.Melody.SelfTest.dll";

    /// <summary>Logical directory name granted to <see cref="SelfTestComponentId"/>.</summary>
    public const string SelfTestDirectoryName = "selftest-work";

    /// <summary>
    /// Loads a <see cref="PolicyCatalog"/> from <paramref name="policyFilePath"/> if it exists;
    /// otherwise returns <see cref="CreateDefaultPolicyCatalog"/>.
    /// If the policy file exists but is malformed or unreadable, fails closed with an empty deny-all catalog
    /// rather than widening permissions silently.
    /// </summary>
    /// <param name="generationId">Active OS generation identifier.</param>
    /// <param name="policyFilePath">Optional path to supervisor-owned <c>policy.json</c>.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    /// <returns>The resolved immutable <see cref="PolicyCatalog"/>.</returns>
    public static PolicyCatalog LoadOrCreateDefault(
        string generationId,
        string? policyFilePath = DefaultPolicyPath,
        BoundedRingLogger? logger = null)
    {
        ValidateGenerationId(generationId);

        if (!string.IsNullOrWhiteSpace(policyFilePath))
        {
            bool missing = false;
            try
            {
                // File.Exists also returns false for access errors and directories. Neither
                // is evidence that policy is absent, so only explicit not-found falls back.
                try
                {
                    FileAttributes attributes = File.GetAttributes(policyFilePath);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new InvalidDataException("Policy must be a regular, non-symlink file.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    missing = true;
                }

                if (!missing)
                {
                    string json = File.ReadAllText(policyFilePath);
                    PolicyCatalog loaded = PolicyCatalog.Parse(json);
                    if (!string.Equals(loaded.GenerationId, generationId, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Policy generation does not match the running generation.");
                    }
                    logger?.Info("policy", $"Loaded policy catalog from '{policyFilePath}' ({loaded.Rules.Count} rule(s), gen='{loaded.GenerationId}').");
                    return loaded;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                logger?.Error("policy", $"Failed to load policy catalog '{policyFilePath}': {ex.Message}. Failing closed with deny-all policy.");
                return new PolicyCatalog(generationId, []);
            }
        }

        PolicyCatalog builtIn = CreateDefaultPolicyCatalog(generationId);
        logger?.Info("policy", $"Using built-in strict V1 policy catalog ({builtIn.Rules.Count} rule(s), gen='{generationId}').");
        return builtIn;
    }

    /// <summary>
    /// Builds the strict built-in V1 <see cref="PolicyCatalog"/> enforcing least privilege:
    /// <list type="bullet">
    /// <item><description><c>melody.demo</c>: <see cref="IsolationProfile.App"/>, <see cref="NetworkIsolationMode.None"/>, Landlock ABI v6 required, zero devices, only its private <c>app-data</c> directory and <c>melody.graphics</c> service.</description></item>
    /// <item><description><c>melody.selftest</c>: <see cref="IsolationProfile.App"/>, <see cref="NetworkIsolationMode.None"/>, Landlock ABI v6 required, zero devices, zero services, only its isolated <c>selftest-work</c> directory.</description></item>
    /// </list>
    /// </summary>
    /// <param name="generationId">Active OS generation identifier bound to the policy snapshot.</param>
    /// <param name="stateRoot">Canonical POSIX state root directory (defaults to <c>/melody/state</c>).</param>
    /// <param name="selfTestWorkRoot">Canonical POSIX self-test work root directory (defaults to <c>/tmp/melody-selftest</c>).</param>
    /// <returns>An immutable least-privilege <see cref="PolicyCatalog"/>.</returns>
    public static PolicyCatalog CreateDefaultPolicyCatalog(
        string generationId,
        string stateRoot = "/melody/state",
        string selfTestWorkRoot = "/tmp/melody-selftest")
    {
        ValidateGenerationId(generationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(selfTestWorkRoot);

        string normalizedStateRoot = stateRoot.TrimEnd('/');
        if (normalizedStateRoot.Length == 0)
        {
            normalizedStateRoot = "/melody/state";
        }

        string normalizedSelfTestRoot = selfTestWorkRoot.TrimEnd('/');
        if (normalizedSelfTestRoot.Length == 0)
        {
            normalizedSelfTestRoot = "/tmp/melody-selftest";
        }

        var demoRule = new PolicyRule(
            componentId: DemoComponentId,
            allowedEntry: DemoEntryAssembly,
            allowedProfile: IsolationProfile.App,
            allowedNetwork: NetworkIsolationMode.None,
            directories:
            [
                new DirectoryPolicyEntry(
                    Name: DemoDirectoryName,
                    HostPath: $"{normalizedStateRoot}/{DemoComponentId}",
                    MaxRights: DirectoryRights.ReadWrite,
                    NoSymlinks: true,
                    NoCrossMount: true),
            ],
            devices: [],
            allowedServices: [GraphicsServiceName],
            maxQuota: ResourceQuota.DefaultApp,
            requireLandlockV6: true);

        var selfTestRule = new PolicyRule(
            componentId: SelfTestComponentId,
            allowedEntry: SelfTestEntryAssembly,
            allowedProfile: IsolationProfile.App,
            allowedNetwork: NetworkIsolationMode.None,
            directories:
            [
                new DirectoryPolicyEntry(
                    Name: SelfTestDirectoryName,
                    HostPath: normalizedSelfTestRoot,
                    MaxRights: DirectoryRights.ReadWrite,
                    NoSymlinks: true,
                    NoCrossMount: true),
            ],
            devices: [],
            allowedServices: [],
            maxQuota: ResourceQuota.DefaultApp,
            requireLandlockV6: true);

        return new PolicyCatalog(generationId, [demoRule, selfTestRule]);
    }

    internal static void ValidateGenerationId(string generationId)
    {
        if (!GenerationStore.IsValidGenerationId(generationId))
        {
            throw new ArgumentException("Generation ID must contain 1..64 ASCII letters, digits, hyphens or underscores.", nameof(generationId));
        }
    }
}
