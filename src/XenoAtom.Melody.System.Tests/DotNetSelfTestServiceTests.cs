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
public sealed class DotNetSelfTestServiceTests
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
    public async Task ProductionAdapter_UsesQuotaDedicatedIdentityAndOnlyPrivateScratch()
    {
        var options = new DotNetSelfTestOptions { DotnetRoot = "/opt/sdk", DotnetExecutable = "/opt/sdk/dotnet" };
        var runner = new RecordingRunner();
        var adapter = new DotNetSelfTestService.ConfinedSelfTestProcessRunner(options, runner);
        string work = Path.GetFullPath(Path.Combine(options.TempRootDirectory, "run-test"));
        var service = new DotNetSelfTestService(options, new FakeRunner(static _ => throw new InvalidOperationException()));
        var invocation = new SelfTestProcessInvocation(options.DotnetExecutable, ["restore", "SelfTest.csproj"],
            service.BuildEnvironment(work), Path.Combine(work, "proj"), options.StepTimeout, options.MaxOutputChars);

        await adapter.RunAsync(invocation);

        Assert.IsNotNull(runner.Invocation);
        Assert.AreEqual(ResourceQuota.DefaultApp, runner.Invocation.Quota);
        Assert.AreEqual(65533u, runner.Invocation.WorkerUid);
        Assert.AreEqual(65533u, runner.Invocation.WorkerGid);
        CollectionAssert.AreEqual(new[] { work }, runner.Invocation.WritablePaths.ToArray());
        Assert.AreEqual(options.DotnetExecutable, runner.Invocation.ExecutablePath);
        Assert.AreEqual(options.DotnetRoot, runner.Invocation.DotnetRoot);
    }

    [TestMethod]
    public async Task WrongWorkRoot_PreventsProcessLaunch()
    {
        var options = new DotNetSelfTestOptions { TempRootDirectory = "/tmp/melody-selftest" };
        var runner = new RecordingRunner();
        var adapter = new DotNetSelfTestService.ConfinedSelfTestProcessRunner(options, runner);
        var invocation = new SelfTestProcessInvocation(options.DotnetExecutable, [], new Dictionary<string, string> { ["HOME"] = "/tmp/other/run-test/home" },
            options.TempRootDirectory, options.StepTimeout, options.MaxOutputChars);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => adapter.RunAsync(invocation));
        Assert.AreEqual(0, runner.Calls);
    }

    [TestMethod]
    public async Task Run_RestoresAndBuildsOffline_AndCleansTheFolder()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-selftest-unit-").FullName;
        string fakeFeed = Path.Combine(tempRoot, "packages");
        Directory.CreateDirectory(fakeFeed);
        try
        {
            var recorded = new List<SelfTestProcessInvocation>();
            var runner = new FakeRunner(inv =>
            {
                recorded.Add(inv);
                if (inv.Arguments[0] == "restore")
                {
                    return Task.FromResult((0, "Restored offline.", false));
                }

                if (inv.Arguments[0] == "build")
                {
                    return Task.FromResult((0, "Build succeeded.", false));
                }

                return Task.FromResult((0, $"{DotNetSelfTestService.ExpectedOutputMarker}11.0.0\n", false));
            });

            var service = new DotNetSelfTestService(
                new DotNetSelfTestOptions
                {
                    DotnetExecutable = "/usr/dotnet/dotnet",
                    DotnetRoot = "/usr/dotnet",
                    PackagesFeedDirectory = fakeFeed,
                    TempRootDirectory = Path.Combine(tempRoot, "work"),
                },
                runner);

            DotNetSelfTestResult result = await service.RunAsync();
            Assert.IsTrue(result.Succeeded, result.Output);
            Assert.AreEqual(0, result.ExitCode);
            StringAssert.StartsWith(result.Summary, "PASS");
            Assert.AreEqual(3, recorded.Count);

            // Step 1: offline restore with --source and --configfile and --disable-build-servers.
            Assert.AreEqual("restore", recorded[0].Arguments[0]);
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "--source");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), fakeFeed);
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "--disable-build-servers");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryBuildProps=false");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryBuildTargets=false");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryPackagesProps=false");

            // Step 2: build --no-restore.
            Assert.AreEqual("build", recorded[1].Arguments[0]);
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "--no-restore");
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "-p:ImportDirectoryBuildProps=false");
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "-p:ImportDirectoryBuildTargets=false");

            // Step 3: direct dll execution (no dotnet run rebuild).
            StringAssert.EndsWith(recorded[2].Arguments[0], "SelfTest.dll");

            // Verify SDK environment never sets invariant globalization and isolates telemetry.
            Assert.IsFalse(recorded[0].Environment.ContainsKey("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));
            Assert.AreEqual("1", recorded[0].Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.AreEqual("1", recorded[0].Environment["DOTNET_EnableWriteXorExecute"]);

            // Temp run directory must be cleaned up.
            string workParent = Path.Combine(tempRoot, "work");
            if (Directory.Exists(workParent))
            {
                Assert.AreEqual(0, Directory.GetDirectories(workParent).Length);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void Sdk_IsInstalledOnlyWithItsFiles()
    {
        string root = Directory.CreateTempSubdirectory("melody-sdk-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.1"));
            Assert.IsFalse(DotNetSelfTestService.IsSdkInstalled(root));

            string sdk = Path.Combine(root, "sdk", "11.0.101");
            Directory.CreateDirectory(sdk);
            Assert.IsFalse(DotNetSelfTestService.IsSdkInstalled(root), "The folder is empty.");

            File.WriteAllBytes(Path.Combine(sdk, "dotnet.dll"), [1]);
            File.WriteAllBytes(Path.Combine(sdk, "MSBuild.dll"), [1]);
            Assert.IsTrue(DotNetSelfTestService.IsSdkInstalled(root));
        }
        finally { Directory.Delete(root, recursive: true); }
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
        var service = new DotNetSelfTestService(options, new FakeRunner(static _ => throw new InvalidOperationException()));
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

    private sealed class FakeRunner(Func<SelfTestProcessInvocation, Task<(int ExitCode, string Output, bool TimedOut)>> run) : ISelfTestProcessRunner
    {
        public Task<(int ExitCode, string Output, bool TimedOut)> RunAsync(SelfTestProcessInvocation invocation, CancellationToken cancellationToken = default) => run(invocation);
    }
}
