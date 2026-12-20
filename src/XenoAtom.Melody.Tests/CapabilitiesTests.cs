// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Net;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Capabilities;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class CapabilitiesTests
{
    [TestMethod]
    public void ReplacingPolicyWithinTheSameGenerationRevokesOldLeases()
    {
        var catalog = CreateSampleCatalog("same");
        var broker = new CapabilityBroker(catalog);
        broker.RegisterComponent(new ComponentManifest { Id = "melody.demo", Entry = "Melody.Demo.dll" },
            123, 1, 1, out var binding);
        Assert.IsNotNull(binding);
        Assert.AreEqual(0, broker.UpdateCatalog(catalog));
        Assert.AreEqual(1, broker.UpdateCatalog(new PolicyCatalog("same", [])));
        Assert.IsTrue(binding.Lease.IsRevoked);
        Assert.IsFalse(broker.ValidatePeerCredentials(binding.Lease.LeaseId, new UCred(123, 1, 1)));
    }

    [TestMethod]
    public void DirectoryOpen_EnforcesActualAccessModeAndRejectsEmptyRights()
    {
        var lease = new CapabilityLease(1, "app", "gen", 123, 1, 1);
        using var writeOnly = new DirectoryCapability("data", "/data", DirectoryRights.Write, lease);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writeOnly.OpenRelative("file", DirectoryRights.Write));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writeOnly.OpenRelative("file", DirectoryRights.None));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writeOnly.OpenRelative("file", DirectoryRights.Write, OpenFlags.ReadWrite));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writeOnly.OpenRelative("file", DirectoryRights.Write, OpenFlags.TmpFile | OpenFlags.WriteOnly));
        using var noRights = writeOnly.Attenuate(DirectoryRights.None);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => noRights.OpenRelative("file", DirectoryRights.None));
    }

    [TestMethod]
    public void EmptyDirectoryRequestsAndUnboundCredentialsAreDenied()
    {
        var manifest = new ComponentManifest
        {
            Id = "melody.demo", Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest { Directories = [new DirectoryRequest { Name = "app-data" }] },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(CreateSampleCatalog(), manifest).IsAllowed);
        var broker = new CapabilityBroker(CreateSampleCatalog());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => broker.RegisterComponent(manifest, 0, 0, 0, out _));
        var lease = new CapabilityLease(1, "app", "gen", 0, 1, 1);
        using var endpoint = new ServiceEndpoint("service", lease);
        Assert.IsFalse(endpoint.ValidatePeerCredentials(new UCred(123, 1, 1)));
    }

    [TestMethod]
    public void PolicyRejectsInvalidEnumsPathsAndRights_AndClampsSmallQuotas()
    {
        PolicyRule Rule(IsolationProfile profile, DirectoryPolicyEntry[] directories, DevicePolicyEntry[] devices) =>
            new("app", "App.dll", profile, NetworkIsolationMode.None, directories, devices, [],
                new ResourceQuota(1024, 1, 1, 1));
        Assert.ThrowsExactly<ArgumentException>(() => Rule((IsolationProfile)99, [], []));
        Assert.ThrowsExactly<ArgumentException>(() => Rule(IsolationProfile.App, [new("x", "/tmp", (DirectoryRights)128)], []));
        Assert.ThrowsExactly<ArgumentException>(() => Rule(IsolationProfile.App, [], [new("x", "/dev/../etc/file")]));
        var ceiling = new ResourceQuota(1024, 1, 1, 1, 1, 1);
        Assert.AreEqual(ceiling, ResourceQuota.DefaultApp.ClampTo(ceiling));
    }

    [TestMethod]
    public void GrantedCollectionsCannotBeMutatedThroughDictionaryCasts()
    {
        var catalog = CreateSampleCatalog();
        var grant = CapabilityPolicyEvaluator.Evaluate(catalog,
            new ComponentManifest { Id = "melody.demo", Entry = "Melody.Demo.dll" }).Grant!;
        Assert.IsFalse(grant.Directories is Dictionary<string, ResolvedDirectoryGrant>);
        Assert.IsFalse(grant.Services is HashSet<string>);
        Assert.IsFalse(catalog.Rules is Dictionary<string, PolicyRule>);
        Assert.IsFalse(catalog.Rules["melody.demo"].Directories is Dictionary<string, DirectoryPolicyEntry>);
    }

    private static PolicyCatalog CreateSampleCatalog(string genId = "gen-001")
    {
        var demoRule = new PolicyRule(
            componentId: "melody.demo",
            allowedEntry: "Melody.Demo.dll",
            allowedProfile: IsolationProfile.App,
            allowedNetwork: NetworkIsolationMode.None,
            directories:
            [
                new DirectoryPolicyEntry("app-data", "/melody/state/melody.demo", DirectoryRights.Read | DirectoryRights.Write | DirectoryRights.List),
                new DirectoryPolicyEntry("readonly-assets", "/melody/bin/gen-001/assets", DirectoryRights.ReadOnly),
            ],
            devices:
            [
                new DevicePolicyEntry("render-node", "/dev/dri/renderD128", AllowReadWrite: false, AllowIoctl: true),
            ],
            allowedServices: ["melody.graphics", "melody.audio"],
            maxQuota: new ResourceQuota(MemoryBytes: 256L * 1024 * 1024, CpuQuotaPercent: 100, MaxPids: 32, MaxOpenFiles: 128),
            requireLandlockV6: true);

        return new PolicyCatalog(genId, [demoRule]);
    }

    [TestMethod]
    public void ComponentManifest_ParseAndEvaluate_GrantsAttenuatedRightsAndClampedQuotas()
    {
        const string json = """
            {
              "id": "melody.demo",
              "entry": "Melody.Demo.dll",
              "use": {
                "directories": [
                  { "name": "app-data", "rights": ["read", "write", "delete"] },
                  { "name": "readonly-assets", "rights": ["read", "list"] }
                ],
                "devices": [
                  { "name": "render-node", "readWrite": false }
                ],
                "services": ["melody.graphics"]
              },
              "isolation": {
                "profile": "app",
                "network": "none",
                "memoryMiB": 512,
                "cpuQuotaPercent": 400,
                "maxPids": 999,
                "maxOpenFiles": 4096
              }
            }
            """;

        ComponentManifest manifest = ComponentManifest.Parse(json);
        PolicyCatalog catalog = CreateSampleCatalog();
        PolicyEvaluationResult result = CapabilityPolicyEvaluator.Evaluate(catalog, manifest);

        Assert.IsTrue(result.IsAllowed, string.Join("; ", result.DenialReasons));
        Assert.IsNotNull(result.Grant);

        // Directory rights must be intersected: "delete" was requested, but policy only allows Read|Write|List.
        ResolvedDirectoryGrant appData = result.Grant.Directories["app-data"];
        Assert.AreEqual("/melody/state/melody.demo", appData.HostPath);
        Assert.AreEqual(DirectoryRights.Read | DirectoryRights.Write, appData.Rights);
        Assert.AreEqual(DirectoryRights.None, appData.Rights & DirectoryRights.Delete);

        // Quotas must be clamped to policy ceiling (256 MiB, 100% CPU, 32 PIDs, 128 FDs).
        Assert.AreEqual(256L * 1024 * 1024, result.Grant.Quota.MemoryBytes);
        Assert.AreEqual(100, result.Grant.Quota.CpuQuotaPercent);
        Assert.AreEqual(32, result.Grant.Quota.MaxPids);
        Assert.AreEqual(128, result.Grant.Quota.MaxOpenFiles);
        Assert.IsTrue(result.Grant.RequireLandlockV6);
    }

    [TestMethod]
    public void PolicyEvaluator_DeniesSelfGrantsAndEscalations()
    {
        PolicyCatalog catalog = CreateSampleCatalog();

        // Unknown component ID -> denied.
        var unknown = new ComponentManifest { Id = "evil.app", Entry = "Evil.dll" };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, unknown).IsAllowed);

        // Entry assembly mismatch -> denied.
        var wrongEntry = new ComponentManifest { Id = "melody.demo", Entry = "Other.dll" };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, wrongEntry).IsAllowed);

        // Profile escalation (app requesting system) -> denied.
        var escalateProfile = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Isolation = new IsolationRequest { Profile = IsolationProfile.System },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, escalateProfile).IsAllowed);

        // Network escalation -> denied.
        var escalateNet = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Isolation = new IsolationRequest { Network = NetworkIsolationMode.LoopbackOnly },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, escalateNet).IsAllowed);

        // Unapproved directory -> denied.
        var unapprovedDir = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest
            {
                Directories = [new DirectoryRequest { Name = "etc-shadow", Rights = ["read"] }],
            },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, unapprovedDir).IsAllowed);

        // Device RW escalation on RO policy -> denied.
        var escalateDev = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest
            {
                Devices = [new DeviceRequest { Name = "render-node", ReadWrite = true }],
            },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, escalateDev).IsAllowed);

        // Unapproved service -> denied.
        var unapprovedSvc = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest { Services = ["melody.privileged-admin"] },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, unapprovedSvc).IsAllowed);

        // Empty rights intersection (requesting write on read-only directory) -> denied.
        var writeOnRo = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest
            {
                Directories = [new DirectoryRequest { Name = "readonly-assets", Rights = ["write"] }],
            },
        };
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, writeOnRo).IsAllowed);
    }

    [TestMethod]
    public void CapabilityBroker_Attenuation_CredentialBinding_AndLeaseRevocation()
    {
        PolicyCatalog catalog = CreateSampleCatalog("gen-alpha");
        var broker = new CapabilityBroker(catalog);

        var manifest = new ComponentManifest
        {
            Id = "melody.demo",
            Entry = "Melody.Demo.dll",
            Use = new ResourceUsageRequest
            {
                Directories = [new DirectoryRequest { Name = "app-data", Rights = ["read", "write"] }],
                Services = ["melody.graphics"],
            },
        };

        PolicyEvaluationResult eval = broker.RegisterComponent(manifest, processId: 4242, uid: 10001, gid: 10001, out ComponentInstanceBinding? binding);
        Assert.IsTrue(eval.IsAllowed);
        Assert.IsNotNull(binding);

        ulong leaseId = binding.Lease.LeaseId;

        // Authorize directory & verify attenuation can only narrow rights, never widen.
        Assert.IsTrue(broker.TryAuthorizeDirectory(leaseId, "app-data", DirectoryRights.Read | DirectoryRights.Write, out DirectoryCapability? dirCap));
        Assert.IsNotNull(dirCap);
        Assert.AreEqual(DirectoryRights.Read | DirectoryRights.Write, dirCap.Rights);

        using DirectoryCapability roCap = dirCap.Attenuate(DirectoryRights.Read);
        Assert.AreEqual(DirectoryRights.Read, roCap.Rights);
        using DirectoryCapability attemptedWiden = roCap.Attenuate(DirectoryRights.All);
        Assert.AreEqual(DirectoryRights.Read, attemptedWiden.Rights);

        // Credential verification binds exact launch PID/UID/GID.
        Assert.IsTrue(broker.TryAuthorizeService(leaseId, "melody.graphics", out ServiceEndpoint? endpoint));
        Assert.IsNotNull(endpoint);
        Assert.IsTrue(endpoint.ValidatePeerCredentials(new UCred(4242, 10001, 10001)));
        Assert.IsFalse(endpoint.ValidatePeerCredentials(new UCred(9999, 10001, 10001)));
        Assert.IsFalse(endpoint.ValidatePeerCredentials(new UCred(4242, 0, 0)));

        // Revoking generation invalidates lease and blocks all subsequent mediated operations.
        int revokedCount = broker.RevokeGeneration("gen-alpha");
        Assert.AreEqual(1, revokedCount);
        Assert.IsTrue(binding.Lease.IsRevoked);
        Assert.IsFalse(broker.TryAuthorizeDirectory(leaseId, "app-data", DirectoryRights.Read, out _));
        Assert.IsFalse(broker.TryAuthorizeService(leaseId, "melody.graphics", out _));
        Assert.IsFalse(endpoint.ValidatePeerCredentials(new UCred(4242, 10001, 10001)));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => roCap.Attenuate(DirectoryRights.Read));

        dirCap.Dispose();
        endpoint.Dispose();
    }

    [TestMethod]
    public void PolicyCatalog_JsonRoundTrip_PreservesRules()
    {
        PolicyCatalog original = CreateSampleCatalog("gen-roundtrip");
        string json = original.ToJson(indented: true);
        PolicyCatalog parsed = PolicyCatalog.Parse(json);

        Assert.AreEqual("gen-roundtrip", parsed.GenerationId);
        Assert.IsTrue(parsed.TryGetRule("melody.demo", out PolicyRule? rule));
        Assert.IsNotNull(rule);
        Assert.AreEqual("Melody.Demo.dll", rule.AllowedEntry);
        Assert.AreEqual(2, rule.Directories.Count);
        Assert.AreEqual(1, rule.Devices.Count);
        Assert.IsTrue(rule.AllowedServices.Contains("melody.graphics"));
    }
}
