// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Graphics.Compositor;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class DefaultPolicyTests
{
    [TestMethod]
    public async Task DemoLaunchPolicyCheck_PrecedesPlatformAndFilesystemWork_AndBindsGeneration()
    {
        var broker = new CapabilityBroker(new PolicyCatalog("gen-policy", []));
        using var surfaces = new CompositorSurfaceTable();
        var launcher = new DemoAppLauncher(broker, new ComponentSupervisor(), surfaces);
        DemoAppRunResult denied = await launcher.LaunchAndVerifyAsync();
        StringAssert.StartsWith(denied.Summary, "DENIED BY POLICY");
        broker.UpdateCatalog(DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-different"));
        DemoAppRunResult stale = await launcher.LaunchAndVerifyAsync();
        StringAssert.StartsWith(stale.Summary, "DENIED BY POLICY");
        Assert.AreEqual(0, broker.GetActiveLeases().Count);
    }

    [TestMethod]
    public void BuiltInV1Policy_AllowsMinimalDemoAppManifest_AndClampsExcessiveQuotas()
    {
        PolicyCatalog catalog = DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-v1-test");
        ComponentManifest manifest = DemoAppLauncher.CreateDemoAppManifest();
        manifest.Isolation.MemoryMiB = 4096; // Exceeds DefaultApp (256 MiB) -> must clamp!

        PolicyEvaluationResult result = CapabilityPolicyEvaluator.Evaluate(catalog, manifest);
        Assert.IsTrue(result.IsAllowed, string.Join("; ", result.DenialReasons));
        Assert.IsNotNull(result.Grant);
        Assert.AreEqual(IsolationProfile.App, result.Grant.Profile);
        Assert.AreEqual(NetworkIsolationMode.None, result.Grant.Network);
        Assert.IsTrue(result.Grant.RequireLandlockV6);
        Assert.AreEqual(ResourceQuota.DefaultApp.MemoryBytes, result.Grant.Quota.MemoryBytes);
        Assert.AreEqual(1, result.Grant.Directories.Count);
        Assert.AreEqual("/melody/state/melody.demo", result.Grant.Directories["app-data"].HostPath);
        Assert.AreEqual(0, result.Grant.Devices.Count);
        Assert.AreEqual(1, result.Grant.Services.Count);
        Assert.IsTrue(result.Grant.Services.Contains(DefaultPolicyFactory.GraphicsServiceName));
    }

    [TestMethod]
    public void BuiltInV1Policy_DeniesDeviceAdminNetworkAndProfileEscalationFromDemoApp()
    {
        PolicyCatalog catalog = DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-v1-test");

        // 1. Device request (DRM primary / render / evdev) must be denied.
        ComponentManifest withDevice = DemoAppLauncher.CreateDemoAppManifest();
        withDevice.Use.Devices.Add(new DeviceRequest { Name = "drm-primary", ReadWrite = true });
        PolicyEvaluationResult devResult = CapabilityPolicyEvaluator.Evaluate(catalog, withDevice);
        Assert.IsFalse(devResult.IsAllowed);

        // 2. Admin / dev / broker service request must be denied.
        ComponentManifest withAdminSvc = DemoAppLauncher.CreateDemoAppManifest();
        withAdminSvc.Use.Services.Add("melody.admin");
        PolicyEvaluationResult svcResult = CapabilityPolicyEvaluator.Evaluate(catalog, withAdminSvc);
        Assert.IsFalse(svcResult.IsAllowed);

        // 3. Network escalation (LoopbackOnly) must be denied.
        ComponentManifest withNet = DemoAppLauncher.CreateDemoAppManifest();
        withNet.Isolation.Network = NetworkIsolationMode.LoopbackOnly;
        PolicyEvaluationResult netResult = CapabilityPolicyEvaluator.Evaluate(catalog, withNet);
        Assert.IsFalse(netResult.IsAllowed);

        // 4. Isolation profile escalation (System or BuildWorker) must be denied.
        ComponentManifest withSystemProfile = DemoAppLauncher.CreateDemoAppManifest();
        withSystemProfile.Isolation.Profile = IsolationProfile.System;
        PolicyEvaluationResult profResult = CapabilityPolicyEvaluator.Evaluate(catalog, withSystemProfile);
        Assert.IsFalse(profResult.IsAllowed);

        // 5. Unauthorized directory request (e.g. system-config) must be denied.
        ComponentManifest withConfigDir = DemoAppLauncher.CreateDemoAppManifest();
        withConfigDir.Use.Directories.Add(new DirectoryRequest { Name = "system-config", Rights = ["read"] });
        PolicyEvaluationResult dirResult = CapabilityPolicyEvaluator.Evaluate(catalog, withConfigDir);
        Assert.IsFalse(dirResult.IsAllowed);

        // 6. Wrong entry assembly must be denied.
        ComponentManifest withWrongEntry = DemoAppLauncher.CreateDemoAppManifest();
        withWrongEntry.Entry = "Evil.dll";
        PolicyEvaluationResult entryResult = CapabilityPolicyEvaluator.Evaluate(catalog, withWrongEntry);
        Assert.IsFalse(entryResult.IsAllowed);

        // 7. Unknown component ID must be denied fail-closed.
        var unknown = new ComponentManifest
        {
            Id = "melody.untrusted",
            Entry = "Untrusted.dll",
        };
        PolicyEvaluationResult unknownResult = CapabilityPolicyEvaluator.Evaluate(catalog, unknown);
        Assert.IsFalse(unknownResult.IsAllowed);
    }

    [TestMethod]
    public void BuiltInV1Policy_GrantsMinimalSelfTestRightsOnly()
    {
        PolicyCatalog catalog = DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-v1-test");
        var selfTestManifest = new ComponentManifest
        {
            Id = DefaultPolicyFactory.SelfTestComponentId,
            Entry = DefaultPolicyFactory.SelfTestEntryAssembly,
            Use = new ResourceUsageRequest
            {
                Directories = [new DirectoryRequest { Name = DefaultPolicyFactory.SelfTestDirectoryName, Rights = ["read", "write", "create", "delete", "list"] }],
            },
            Isolation = new IsolationRequest
            {
                Profile = IsolationProfile.App,
                Network = NetworkIsolationMode.None,
            },
        };

        PolicyEvaluationResult ok = CapabilityPolicyEvaluator.Evaluate(catalog, selfTestManifest);
        Assert.IsTrue(ok.IsAllowed, string.Join("; ", ok.DenialReasons));
        Assert.IsNotNull(ok.Grant);
        Assert.AreEqual(0, ok.Grant.Devices.Count);
        Assert.AreEqual(0, ok.Grant.Services.Count);

        // Self-test requesting graphics service must be denied.
        selfTestManifest.Use.Services.Add(DefaultPolicyFactory.GraphicsServiceName);
        Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(catalog, selfTestManifest).IsAllowed);
    }

    [TestMethod]
    public void LoadOrCreateDefault_LoadsValidPolicyFile_FallsBackWhenMissing_FailsClosedWhenCorrupt()
    {
        string tempDir = Directory.CreateTempSubdirectory("melody-policy-test-").FullName;
        try
        {
            // 1. Missing file -> built-in strict V1 policy.
            string missingPath = Path.Combine(tempDir, "missing-policy.json");
            PolicyCatalog defaultCatalog = DefaultPolicyFactory.LoadOrCreateDefault("gen-1", missingPath);
            Assert.IsTrue(defaultCatalog.TryGetRule(DefaultPolicyFactory.DemoComponentId, out _));
            Assert.IsTrue(defaultCatalog.TryGetRule(DefaultPolicyFactory.SelfTestComponentId, out _));

            // 2. Valid policy file -> loaded from disk.
            string validPath = Path.Combine(tempDir, "policy.json");
            var customCatalog = new PolicyCatalog("gen-custom", [
                new PolicyRule(
                    "melody.custom",
                    "Custom.dll",
                    IsolationProfile.App,
                    NetworkIsolationMode.None,
                    directories: [],
                    devices: [],
                    allowedServices: [],
                    maxQuota: ResourceQuota.DefaultApp,
                    requireLandlockV6: true),
            ]);
            File.WriteAllText(validPath, customCatalog.ToJson());

            PolicyCatalog loaded = DefaultPolicyFactory.LoadOrCreateDefault("gen-custom", validPath);
            Assert.AreEqual("gen-custom", loaded.GenerationId);
            Assert.IsTrue(loaded.TryGetRule("melody.custom", out _));
            Assert.IsFalse(loaded.TryGetRule(DefaultPolicyFactory.DemoComponentId, out _));

            PolicyCatalog wrongGeneration = DefaultPolicyFactory.LoadOrCreateDefault("gen-1", validPath);
            Assert.AreEqual("gen-1", wrongGeneration.GenerationId);
            Assert.AreEqual(0, wrongGeneration.Rules.Count);

            // 3. Corrupt existing policy file -> fails closed (deny-all empty catalog).
            string corruptPath = Path.Combine(tempDir, "corrupt-policy.json");
            File.WriteAllText(corruptPath, "{ not valid json !!!");

            PolicyCatalog failedClosed = DefaultPolicyFactory.LoadOrCreateDefault("gen-1", corruptPath);
            Assert.AreEqual(0, failedClosed.Rules.Count);
            Assert.IsFalse(CapabilityPolicyEvaluator.Evaluate(failedClosed, DemoAppLauncher.CreateDemoAppManifest()).IsAllowed);

            File.WriteAllText(corruptPath, "   ");
            Assert.AreEqual(0, DefaultPolicyFactory.LoadOrCreateDefault("gen-1", corruptPath).Rules.Count);
            Assert.AreEqual(0, DefaultPolicyFactory.LoadOrCreateDefault("gen-1", tempDir).Rules.Count,
                "An existing but unreadable policy path must not enable built-in grants.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
