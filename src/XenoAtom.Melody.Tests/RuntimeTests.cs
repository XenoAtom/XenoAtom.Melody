// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class RuntimeTests
{
    [TestMethod]
    public void SpawnOptionsRequireAndForwardTheRequestedWorkingDirectory()
    {
        var spec = new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant("system", "gen", "System.dll", IsolationProfile.System,
                NetworkIsolationMode.None, ResourceQuota.DefaultSystem, false,
                new Dictionary<string, ResolvedDirectoryGrant>(), new Dictionary<string, ResolvedDeviceGrant>(), new HashSet<string>()),
            ExecutablePath = "/usr/dotnet/dotnet", Arguments = ["/usr/dotnet/dotnet"], WorkingDirectory = "/source",
        };
        var supervisor = new ComponentSupervisor();
        Assert.ThrowsExactly<InvalidOperationException>(() => supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64));
        var options = supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64, workingDirectoryFd: BorrowedFd.FromRaw(12));
        Assert.AreEqual(12, options.WorkdirFd.RawFd);
        Assert.IsFalse(options.CgroupFd.IsValid);
        Assert.IsFalse(options.LandlockRulesetFd.IsValid);
        Assert.IsFalse(options.Environment.Any(e => e.StartsWith("MELODY_READY_FD=", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void OversizedBootRecordIsTreatedAsCorrupt()
    {
        string root = Directory.CreateTempSubdirectory("melody-bootrecord-size-").FullName;
        try
        {
            var store = new GenerationStore(root);
            File.WriteAllText(store.BootRecordPath, new string(' ', 65537));
            store.LoadBootRecord(out bool corrupt);
            Assert.IsTrue(corrupt);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void LoggerBoundsCategoryAndNeutralizesTerminalControlCharacters()
    {
        var logger = new BoundedRingLogger(2, maxMessageLength: 10);
        logger.Info(new string('x', 100), "a\u001bb\nc\u009bd");
        var entry = logger.GetRecentEntries()[0];
        Assert.AreEqual(64, entry.Category.Length);
        Assert.IsTrue(entry.Message.Length <= 10);
        Assert.IsFalse(entry.Message.Any(char.IsControl));
    }

    [TestMethod]
    [DataRow(LinuxArchitecture.X64)]
    [DataRow(LinuxArchitecture.Arm64)]
    public void SeccompPolicyRetainsThreadsButDeniesNamespaceAndCrossProcessOperations(LinuxArchitecture architecture)
    {
        var filter = SeccompProfiles.BuildConfinedProfile(architecture);
        uint arch = architecture == LinuxArchitecture.X64 ? (uint)SeccompAuditArch.X64 : (uint)SeccompAuditArch.Arm64;
        uint Evaluate(uint nr, uint flags = 0, uint? auditArch = null)
        {
            uint accumulator = 0;
            var instructions = filter.Instructions;
            for (int pc = 0; pc < instructions.Length; pc++)
            {
                var instruction = instructions[pc];
                switch (instruction.Code)
                {
                    case 0x20: accumulator = instruction.K switch { 0 => nr, 4 => auditArch ?? arch, 16 => flags, _ => 0 }; break;
                    case 0x15: pc += accumulator == instruction.K ? instruction.Jt : instruction.Jf; break;
                    case 0x45: pc += (accumulator & instruction.K) != 0 ? instruction.Jt : instruction.Jf; break;
                    case 0x06: return instruction.K;
                    default: Assert.Fail("Unexpected BPF opcode."); break;
                }
            }
            throw new InvalidOperationException("Filter did not return.");
        }
        uint clone = architecture == LinuxArchitecture.X64 ? 56u : 220u;
        Assert.AreEqual((uint)SeccompReturn.Allow, Evaluate(clone, 0x00010100));
        Assert.AreEqual(Seccomp.ReturnErrno(LinuxError.OperationNotPermitted), Evaluate(clone, 0x10000000));
        Assert.AreEqual(Seccomp.ReturnErrno(LinuxError.FunctionNotImplemented), Evaluate(435));
        foreach (uint nr in new uint[] { 425, 426, 427, 438, architecture == LinuxArchitecture.X64 ? 101u : 117u })
            Assert.AreEqual(Seccomp.ReturnErrno(LinuxError.OperationNotPermitted), Evaluate(nr));
        Assert.AreEqual((uint)SeccompReturn.KillProcess, Evaluate(0, auditArch: 0));
        if (architecture == LinuxArchitecture.X64) Assert.AreEqual((uint)SeccompReturn.KillProcess, Evaluate(0x40000000));
    }

    [TestMethod]
    public void ReadinessRequiresAnExactCompleteLine()
    {
        Assert.IsTrue(SupervisedProcess.HasCompleteReadinessToken("log\nMELODY_READY:gen-1\n", "gen-1"));
        Assert.IsFalse(SupervisedProcess.HasCompleteReadinessToken("MELODY_READY:gen-10\n", "gen-1"));
        Assert.IsFalse(SupervisedProcess.HasCompleteReadinessToken("MELODY_READY:gen-1", "gen-1"));
        Assert.IsFalse(SupervisedProcess.HasCompleteReadinessToken("prefix-MELODY_READY:gen-1\n", "gen-1"));
    }

    [TestMethod]
    public void ConfirmedGenerationFailuresStayBoundedAcrossReadiness()
    {
        string root = Directory.CreateTempSubdirectory("melody-retries-").FullName;
        try
        {
            var store = new GenerationStore(root, 2);
            Directory.CreateDirectory(store.GetGenerationDirectory("one"));
            store.RecordPendingGeneration("one");
            store.ConfirmActiveGeneration("one");
            for (int i = 0; i < 2; i++)
            {
                Assert.IsFalse(store.SelectGenerationToLaunch().EnterRecovery);
                store.ConfirmActiveGeneration("one");
                store.RecordLaunchFailure("one", "crash after readiness");
            }
            Assert.IsTrue(store.SelectGenerationToLaunch().EnterRecovery);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void InstallingAnAlreadyInstalledDirectoryDoesNotDeleteIt()
    {
        string root = Directory.CreateTempSubdirectory("melody-same-stage-").FullName;
        try
        {
            var store = new GenerationStore(root);
            string installed = store.GetGenerationDirectory("one");
            Directory.CreateDirectory(installed);
            File.WriteAllText(Path.Combine(installed, "App.dll"), "binary");
            Assert.AreEqual(installed, store.StageAndInstallGeneration("one", installed, ["App.dll"]));
            Assert.IsTrue(File.Exists(Path.Combine(installed, "App.dll")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void EnvironmentIsAnAllowlist_NotAnInjectionBlocklist()
    {
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("UNRECOGNIZED_SECRET"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("DOTNET_PROFILER"));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            EnvironmentAllowlist.Build(new Dictionary<string, string> { ["DOTNET_EnableWriteXorExecute"] = "0" }));
    }

    [TestMethod]
    public void CgroupConfigurationFailsWhenControllersAreMissing()
    {
        string root = Directory.CreateTempSubdirectory("melody-cgroup-test-").FullName;
        try
        {
            var manager = new CgroupManager(root);
            Assert.ThrowsExactly<FileNotFoundException>(() =>
                manager.CreateAndConfigureCgroup("app", ResourceQuota.DefaultApp, out _));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "app")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void BootConfig_ParsesKernelCommandLineFlags()
    {
        const string cmdline = "console=ttyS0,115200n8 rdinit=/init melody.mode=dev melody.prebuilt=1 melody.grace_sec=45 melody.dev_channel=1 melody.max_attempts=5 melody.root=/dev/vda";
        BootConfig cfg = BootConfig.Parse(cmdline);

        Assert.AreEqual(MelodyBootMode.Dev, cfg.Mode);
        Assert.IsTrue(cfg.Prebuilt);
        Assert.AreEqual("ttyS0", cfg.ConsoleDevice);
        Assert.AreEqual(45, cfg.GraceSeconds);
        Assert.IsTrue(cfg.DevChannelEnabled);
        Assert.AreEqual(5, cfg.MaxAttempts);
        Assert.AreEqual("/dev/vda", cfg.RootDevice);

        // Default config has dev_channel disabled and SelfHost mode.
        BootConfig defaults = BootConfig.Parse("console=ttyAMA0 rdinit=/init");
        Assert.AreEqual(MelodyBootMode.SelfHost, defaults.Mode);
        Assert.IsFalse(defaults.Prebuilt);
        Assert.IsFalse(defaults.DevChannelEnabled);
        Assert.AreEqual("ttyAMA0", defaults.ConsoleDevice);
        Assert.AreEqual(BootConfig.DefaultGraceSeconds, defaults.GraceSeconds);
    }

    [TestMethod]
    public void GenerationStore_Lifecycle_ColdWarmRebuildRollbackAndCorruption()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-genstore-test-").FullName;
        try
        {
            string srcDir = Path.Combine(tempRoot, "src");
            string binDir = Path.Combine(tempRoot, "bin");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(binDir);

            File.WriteAllText(Path.Combine(srcDir, "Program.cs"), "Console.WriteLine(\"v1\");");
            var inputs = new SourceIdentityInputs
            {
                SourceRoot = srcDir,
                SdkVersion = "11.0.100",
                TargetRid = "linux-musl-x64",
                BuildOptions = new Dictionary<string, string> { ["Configuration"] = "Release" },
            };

            string gen1 = GenerationStore.ComputeSourceIdentity(inputs)[..16];
            string gen1Again = GenerationStore.ComputeSourceIdentity(inputs)[..16];
            Assert.AreEqual(gen1, gen1Again);

            var store = new GenerationStore(binDir, defaultMaxAttempts: 2);

            // Empty store -> enter recovery.
            GenerationLaunchDecision emptyDecision = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.IsTrue(emptyDecision.EnterRecovery);

            // Cold first boot: stage & install gen1, mark pending, launch, confirm.
            string stage1 = Path.Combine(binDir, ".stage-1");
            Directory.CreateDirectory(stage1);
            File.WriteAllText(Path.Combine(stage1, "XenoAtom.Melody.System.dll"), "fake-dll-v1");
            store.StageAndInstallGeneration(gen1, stage1, ["XenoAtom.Melody.System.dll"]);
            store.RecordPendingGeneration(gen1);

            GenerationLaunchDecision d1 = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.IsFalse(d1.EnterRecovery);
            Assert.IsTrue(d1.IsPending);
            Assert.AreEqual(gen1, d1.GenerationId);

            store.ConfirmActiveGeneration(gen1);
            BootRecord recAfterGen1 = store.LoadBootRecord(out bool corrupted);
            Assert.IsFalse(corrupted);
            Assert.AreEqual(gen1, recAfterGen1.ConfirmedGenerationId);
            Assert.IsNull(recAfterGen1.PendingGenerationId);

            // Source change -> different identity hash -> stage gen2 -> crash twice -> automatic rollback to gen1!
            File.WriteAllText(Path.Combine(srcDir, "Program.cs"), "Console.WriteLine(\"v2-broken\");");
            string gen2 = GenerationStore.ComputeSourceIdentity(inputs)[..16];
            Assert.AreNotEqual(gen1, gen2);

            string stage2 = Path.Combine(binDir, ".stage-2");
            Directory.CreateDirectory(stage2);
            File.WriteAllText(Path.Combine(stage2, "XenoAtom.Melody.System.dll"), "fake-dll-v2");
            store.StageAndInstallGeneration(gen2, stage2, ["XenoAtom.Melody.System.dll"]);
            store.RecordPendingGeneration(gen2);

            // Attempt 1 fails before ready.
            GenerationLaunchDecision try1 = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.AreEqual(gen2, try1.GenerationId);
            Assert.IsTrue(try1.IsPending);
            store.RecordLaunchFailure(gen2, "crashed attempt 1");

            // Attempt 2 fails before ready.
            GenerationLaunchDecision try2 = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.AreEqual(gen2, try2.GenerationId);
            store.RecordLaunchFailure(gen2, "crashed attempt 2");

            // Attempt 3 -> retries exhausted -> automatic rollback to gen1!
            GenerationLaunchDecision rollback = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.IsFalse(rollback.EnterRecovery);
            Assert.IsTrue(rollback.IsRollback);
            Assert.AreEqual(gen1, rollback.GenerationId);

            // Corrupted boot-record.json must be handled safely without throwing.
            File.WriteAllText(store.BootRecordPath, "{ not valid json !!!");
            BootRecord corruptedRec = store.LoadBootRecord(out bool wasCorrupted);
            Assert.IsTrue(wasCorrupted);
            Assert.IsNull(corruptedRec.ConfirmedGenerationId);
            GenerationLaunchDecision recoveryAfterCorruption = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.IsTrue(recoveryAfterCorruption.EnterRecovery);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ComponentSupervisor_EnforcesEnvAllowlist_LandlockV6FailClosed_AndSeccomp()
    {
        // Dangerous injection variables must be rejected by EnvironmentAllowlist.
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("LD_PRELOAD"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("LD_LIBRARY_PATH"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("DOTNET_STARTUP_HOOKS"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("CORECLR_PROFILER"));
        Assert.IsTrue(EnvironmentAllowlist.IsForbidden("COMPlus_EnableDiagnostics"));
        Assert.IsFalse(EnvironmentAllowlist.IsForbidden("DOTNET_ROOT"));

        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            EnvironmentAllowlist.Build(new Dictionary<string, string> { ["LD_PRELOAD"] = "/tmp/evil.so" }));

        var appGrant = new CapabilityGrant(
            "melody.demo",
            "gen-1",
            "Melody.Demo.dll",
            IsolationProfile.App,
            NetworkIsolationMode.None,
            ResourceQuota.DefaultApp,
            requireLandlockV6: true,
            new Dictionary<string, ResolvedDirectoryGrant>(),
            new Dictionary<string, ResolvedDeviceGrant>(),
            new HashSet<string>());

        var spec = new ComponentLaunchSpec
        {
            Grant = appGrant,
            ExecutablePath = "/usr/dotnet/dotnet",
            Arguments = ["/usr/dotnet/dotnet", "/melody/bin/gen-1/Melody.Demo.dll"],
            Environment = new Dictionary<string, string> { ["DOTNET_ROOT"] = "/usr/dotnet" },
        };

        // Fail closed when Landlock ABI < 6 for confined app!
        var supervisorNoLandlock = new ComponentSupervisor(landlockAbiProber: () => 5);
        Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
            supervisorNoLandlock.BuildSpawnOptions(spec, LinuxArchitecture.X64));

        // Succeeds with full confinement when Landlock ABI >= 6.
        var supervisorV6 = new ComponentSupervisor(landlockAbiProber: () => 6);
        Assert.ThrowsExactly<InvalidOperationException>(() => supervisorV6.BuildSpawnOptions(spec, LinuxArchitecture.X64));
        SpawnOptions spawn = supervisorV6.BuildSpawnOptions(spec, LinuxArchitecture.X64,
            cgroupFd: BorrowedFd.FromRaw(5), landlockRulesetFd: BorrowedFd.FromRaw(6), readinessWriteFd: BorrowedFd.FromRaw(7));
        Assert.IsTrue(spawn.Flags.HasFlag(SpawnFlags.CloseOtherFds));
        Assert.IsTrue(spawn.Flags.HasFlag(SpawnFlags.SetNoNewPrivs));
        Assert.IsTrue(spawn.Flags.HasFlag(SpawnFlags.DropCapabilities));
        Assert.IsTrue(spawn.CloneFlags.HasFlag(CloneFlags.NewNet));
        Assert.IsNotNull(spawn.SeccompFilter);
        Assert.IsTrue(spawn.SeccompFilter.Count > 10);
        CollectionAssert.Contains(spawn.Environment.ToList(), "MELODY_READY_FD=3");
    }

    [TestMethod]
    public async Task IsolatedBuildWorker_OfflineArgs_EnvironmentIsolation_AndInstallation()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-worker-test-").FullName;
        try
        {
            string srcDir = Path.Combine(tempRoot, "src");
            string binDir = Path.Combine(tempRoot, "bin");
            string objDir = Path.Combine(tempRoot, "obj");
            Directory.CreateDirectory(Path.Combine(srcDir, "XenoAtom.Melody.System"));
            File.WriteAllText(Path.Combine(srcDir, "NuGet.Config"), "<configuration/>");

            var store = new GenerationStore(binDir);
            var options = new BuildWorkerOptions
            {
                SourceDirectory = srcDir,
                WorkRootDirectory = objDir,
                PackagesFeedDirectory = "/melody/packages",
            };

            var invocations = new List<BuildProcessInvocation>();
            var fakeRunner = new DelegateBuildProcessRunner((inv, _) =>
            {
                invocations.Add(inv);
                if (inv.Arguments[0] == "build")
                {
                    int outIdx = inv.Arguments.ToList().IndexOf("-o");
                    string stageDir = inv.Arguments[outIdx + 1];
                    File.WriteAllText(Path.Combine(stageDir, "XenoAtom.Melody.System.dll"), "compiled-binary");
                }

                return Task.FromResult(new BuildProcessResult(0, $"ok:{inv.Arguments[0]}", TimedOut: false));
            });

            var worker = new IsolatedBuildWorker(options, store, fakeRunner);
            BuildWorkerResult result = await worker.BuildAndInstallAsync("gen-abc123");

            Assert.IsTrue(result.Succeeded, result.Diagnostics);
            Assert.AreEqual(2, invocations.Count);

            // Verify restore step: offline feed + locked mode + NuGetAudit=false.
            CollectionAssert.Contains(invocations[0].Arguments.ToList(), "restore");
            CollectionAssert.Contains(invocations[0].Arguments.ToList(), "--source");
            CollectionAssert.Contains(invocations[0].Arguments.ToList(), "/melody/packages");
            CollectionAssert.Contains(invocations[0].Arguments.ToList(), "--locked-mode");

            // Verify build step: --no-restore + MinVerSkip=true + NuGetAudit=false.
            CollectionAssert.Contains(invocations[1].Arguments.ToList(), "build");
            CollectionAssert.Contains(invocations[1].Arguments.ToList(), "--no-restore");
            CollectionAssert.Contains(invocations[1].Arguments.ToList(), "-p:MinVerSkip=true");
            CollectionAssert.Contains(invocations[1].Arguments.ToList(), "-p:NuGetAudit=false");

            // Verify environment: has DOTNET_ROOT, writable caches, NO invariant globalization exported to SDK!
            Assert.AreEqual("/usr/dotnet", invocations[0].Environment["DOTNET_ROOT"]);
            Assert.AreEqual("1", invocations[0].Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.IsFalse(invocations[0].Environment.ContainsKey("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));
            foreach (var invocation in invocations)
            {
                CollectionAssert.Contains(invocation.Arguments.ToList(), "--artifacts-path");
                var confinement = LinuxConfinedBuildProcessRunner.CreateConfinementSpec(invocation);
                Assert.IsTrue(confinement.Grant.RequireLandlockV6);
                Assert.AreEqual(NetworkIsolationMode.None, confinement.Grant.Network);
                Assert.IsFalse(confinement.Grant.Directories.Values.Any(d => d.HostPath == srcDir));
                CollectionAssert.Contains(confinement.ReadOnlyRuntimePaths.ToList(), srcDir);
                Assert.AreEqual(2, confinement.Grant.Directories.Count);
            }

            Assert.IsTrue(store.IsGenerationDirectoryValid("gen-abc123", ["XenoAtom.Melody.System.dll"]));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ComponentSupervisor_EnsureStandardFdMappings_BindsMissingStdFdsToNullDeviceWithoutOverridingExplicitMaps()
    {
        var nullFd = new BorrowedFd(99);
        var customStderrFd = new BorrowedFd(42);
        var ipcFd = new BorrowedFd(55);

        IReadOnlyList<FdMapping> existing =
        [
            new(customStderrFd, 2, KeepCloExec: false),
            new(ipcFd, 4, KeepCloExec: false),
        ];

        IReadOnlyList<FdMapping> result = ComponentSupervisor.EnsureStandardFdMappings(existing, nullFd);

        Assert.AreEqual(4, result.Count);
        Assert.IsTrue(result.Any(m => m.TargetFd == 0 && m.Source.RawFd == 99 && !m.KeepCloExec));
        Assert.IsTrue(result.Any(m => m.TargetFd == 1 && m.Source.RawFd == 99 && !m.KeepCloExec));
        Assert.IsTrue(result.Any(m => m.TargetFd == 2 && m.Source.RawFd == 42 && !m.KeepCloExec));
        Assert.IsTrue(result.Any(m => m.TargetFd == 4 && m.Source.RawFd == 55 && !m.KeepCloExec));

        // When 0, 1, and 2 are already mapped, the list is returned unchanged.
        IReadOnlyList<FdMapping> full =
        [
            new(new BorrowedFd(10), 0),
            new(new BorrowedFd(11), 1),
            new(new BorrowedFd(12), 2),
        ];
        IReadOnlyList<FdMapping> unchanged = ComponentSupervisor.EnsureStandardFdMappings(full, nullFd);
        Assert.AreSame(full, unchanged);
    }

    private sealed class DelegateBuildProcessRunner(Func<BuildProcessInvocation, CancellationToken, Task<BuildProcessResult>> callback)
        : IBuildProcessRunner
    {
        public Task<BuildProcessResult> RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken = default) =>
            callback(invocation, cancellationToken);
    }
}
