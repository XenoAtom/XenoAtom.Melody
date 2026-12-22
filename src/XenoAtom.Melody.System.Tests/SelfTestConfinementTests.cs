// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SelfTestConfinementTests
{
    [TestMethod]
    public void LinuxPrivateDirectory_RejectsLinksBeforeChangingOwnership()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.Inconclusive("Requires Linux descriptor-relative directory setup.");
        string root = Directory.CreateTempSubdirectory("melody-private-").FullName;
        try
        {
            var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
            using var rootFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(root), in how).ThrowIfError("open fixture");
            using var lease = rootFd.Borrow();
            LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var before).ThrowIfError("stat fixture");
            if (before.Uid != 0) Assert.Inconclusive("Root-owned fixture is required for supervisor setup.");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            string link = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(link, target);
            Assert.ThrowsExactly<LinuxException>(() => PrivateDirectory.OpenOrCreate(link, 65534, 65534));
            using var targetFd = LinuxFs.OpenAt2(lease.Fd, "target"u8, in how).ThrowIfError("open target");
            using var targetLease = targetFd.Borrow();
            LinuxFs.Statx(targetLease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var after).ThrowIfError("stat target");
            Assert.AreEqual(0u, after.Uid);

            using var created = PrivateDirectory.OpenOrCreate(Path.Combine(root, "private"), 65534, 65534);
            using var createdLease = created.Borrow();
            LinuxFs.Statx(createdLease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var owner).ThrowIfError("stat private");
            Assert.AreEqual(65534u, owner.Uid);
            Assert.AreEqual(0x1C0, owner.Mode & 0x1FF); // 0700
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ProductionAdapter_UsesPolicyQuotaDedicatedIdentityAndOnlyPrivateScratch()
    {
        var options = new DotNetSelfTestOptions { DotnetRoot = "/opt/sdk", DotnetExecutable = "/opt/sdk/dotnet" };
        var broker = new CapabilityBroker(DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-sdk"));
        var runner = new RecordingRunner();
        var adapter = new DotNetSelfTestService.ConfinedSelfTestProcessRunner(options, broker, "gen-sdk", runner);
        string work = Path.GetFullPath(Path.Combine(options.TempRootDirectory, "run-test"));
        var service = new DotNetSelfTestService(options, new StubRunner());
        var invocation = new SelfTestProcessInvocation(options.DotnetExecutable, ["restore", "SelfTest.csproj"],
            service.BuildEnvironment(work), Path.Combine(work, "proj"), options.StepTimeout, options.MaxOutputChars);

        await adapter.RunAsync(invocation);

        Assert.IsNotNull(runner.Invocation);
        Assert.AreEqual(ResourceQuota.DefaultApp, runner.Invocation.Quota);
        Assert.AreEqual(65533u, runner.Invocation.WorkerUid);
        Assert.AreEqual(65533u, runner.Invocation.WorkerGid);
        Assert.AreEqual("gen-sdk", runner.Invocation.Environment["MELODY_GENERATION"]);
        Assert.AreEqual(DefaultPolicyFactory.SelfTestComponentId, runner.Invocation.Environment["MELODY_COMPONENT"]);
        CollectionAssert.AreEqual(new[] { work }, runner.Invocation.WritablePaths.ToArray());
        Assert.AreEqual(options.DotnetExecutable, runner.Invocation.ExecutablePath);
        Assert.AreEqual(options.DotnetRoot, runner.Invocation.DotnetRoot);

        broker.UpdateCatalog(DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-new"));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => adapter.RunAsync(invocation));
        Assert.AreEqual(1, runner.Calls, "Changing policy generation cannot reuse the old approval.");
    }

    [TestMethod]
    public async Task PolicyDenialOrWrongWorkRoot_PreventsProcessLaunch()
    {
        var options = new DotNetSelfTestOptions { TempRootDirectory = "/tmp/not-approved" };
        var runner = new RecordingRunner();
        var broker = new CapabilityBroker(DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-sdk"));
        var adapter = new DotNetSelfTestService.ConfinedSelfTestProcessRunner(options, broker, "gen-sdk", runner);
        var invocation = new SelfTestProcessInvocation(options.DotnetExecutable, [], new Dictionary<string, string>(),
            options.TempRootDirectory, options.StepTimeout, options.MaxOutputChars);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => adapter.RunAsync(invocation));
        broker.UpdateCatalog(new PolicyCatalog("gen-sdk", []));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => adapter.RunAsync(invocation));
        Assert.AreEqual(0, runner.Calls);
    }

    [TestMethod]
    public async Task HostWithCorruptPolicy_DoesNotInvokeInjectedSelfTestRunner()
    {
        string root = Directory.CreateTempSubdirectory("melody-denied-").FullName;
        try
        {
            string policy = Path.Combine(root, "policy.json");
            File.WriteAllText(policy, " ");
            var runner = new StubRunner();
            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                PolicyFilePath = policy,
                GenerationId = "gen-denied",
                BootConfig = new BootConfig(devChannelEnabled: false),
                Logger = new BoundedRingLogger(),
                SelfTestService = new DotNetSelfTestService(new DotNetSelfTestOptions { TempRootDirectory = root }, runner),
            });
            DotNetSelfTestResult result = await host.TriggerSelfTestAsync();
            Assert.IsFalse(result.Succeeded);
            Assert.AreEqual(0, runner.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void OptionsAreValidatedAndSnapshotted_AndPrivateDirectoryRejectsUnsafeParents()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new DotNetSelfTestService(new DotNetSelfTestOptions { WorkerUid = 0 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new DotNetSelfTestService(new DotNetSelfTestOptions { StepTimeout = TimeSpan.Zero }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new DotNetSelfTestService(new DotNetSelfTestOptions { MaxOutputChars = 0 }));
        Assert.ThrowsExactly<ArgumentException>(() => new DotNetSelfTestService(new DotNetSelfTestOptions { TargetFramework = "<invalid>" }));
        Assert.ThrowsExactly<ArgumentException>(() => new DotNetSelfTestService(new DotNetSelfTestOptions { TargetFramework = "net" }));
        var options = new DotNetSelfTestOptions { TempRootDirectory = "/tmp/original" };
        var service = new DotNetSelfTestService(options, new StubRunner());
        options.TempRootDirectory = "/";
        service.Options.TempRootDirectory = "/";
        Assert.AreEqual("/tmp/original", service.Options.TempRootDirectory);
        Assert.IsTrue(PrivateDirectory.IsTrustedParent(0, 0x1ED)); // 0755
        Assert.IsTrue(PrivateDirectory.IsTrustedParent(0, 0x3FF)); // 01777
        Assert.IsFalse(PrivateDirectory.IsTrustedParent(0, 0x1FF)); // 0777 without sticky
        Assert.IsFalse(PrivateDirectory.IsTrustedParent(65534, 0x1ED));
        Assert.ThrowsExactly<ArgumentException>(() => PrivateDirectory.OpenOrCreate("/tmp/../other"));
        Assert.ThrowsExactly<ArgumentException>(() => PrivateDirectory.OpenOrCreate("relative"));
    }

    private sealed class RecordingRunner : IBuildProcessRunner
    {
        public BuildProcessInvocation? Invocation { get; private set; }
        public int Calls { get; private set; }
        public Task<BuildProcessResult> RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken = default)
        {
            Calls++;
            Invocation = invocation;
            return Task.FromResult(new BuildProcessResult(0, "OK", false));
        }
    }

    private sealed class StubRunner : ISelfTestProcessRunner
    {
        public int Calls { get; private set; }
        public Task<(int ExitCode, string Output, bool TimedOut)> RunAsync(SelfTestProcessInvocation invocation, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult((0, DotNetSelfTestService.ExpectedOutputMarker + "11.0", false));
        }
    }
}
