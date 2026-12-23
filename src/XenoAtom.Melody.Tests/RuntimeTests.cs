// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Linux;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class RuntimeTests
{
    [TestMethod]
    public void SpawnOptions_OfTheSystemComponentKeepTheSystemView()
    {
        var spec = new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant("system", "gen", "System.dll", IsolationProfile.System,
                NetworkIsolationMode.None, ResourceQuota.DefaultSystem, false,
                new Dictionary<string, ResolvedDirectoryGrant>(), new Dictionary<string, ResolvedDeviceGrant>(), new HashSet<string>()),
            ExecutablePath = "/usr/dotnet/dotnet", Arguments = ["/usr/dotnet/dotnet"], WorkingDirectory = "/source",
        };
        var supervisor = new ComponentSupervisor();
        var options = supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64);
        Assert.AreEqual("/source", options.WorkingDirectory);
        Assert.IsFalse(options.MountNamespaceFd.IsValid);
        Assert.IsTrue(options.CloneFlags.HasFlag(ComponentSupervisor.SupervisedCloneFlags), "Stage 2 lives as long as its pidfd too.");
        Assert.IsFalse(options.CgroupFd.IsValid);
        Assert.IsFalse(options.LandlockRulesetFd.IsValid);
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
    public void ConfirmedGenerationFailuresStayBoundedAcrossReadiness()
    {
        string root = Directory.CreateTempSubdirectory("melody-retries-").FullName;
        try
        {
            var store = new GenerationStore(root, 2);
            Directory.CreateDirectory(store.GetGenerationDirectory("one"));
            Assert.IsTrue(store.TryStartNext("one"));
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
    [DataRow("nothing", 3)]
    [DataRow("somebody uses the machine", 2)]
    [DataRow("the system works", 0)]
    [DataRow("somebody has seen it", 0)]
    [DataRow("a generation is chosen", 0)]
    [DataRow("a rollback", 0)]
    public void BootsThatDoNotWork_AreCounted(string then, int expected)
    {
        string root = Directory.CreateTempSubdirectory("melody-boots-").FullName;
        try
        {
            CreateGeneration(root, "os-1");
            CreateGeneration(Path.Combine(root, "bin"), "added");
            for (int before = 0; before < 2; before++) Assert.AreEqual(before, Start().BeginBoot());
            GenerationStore store = Start();
            if (then == "a rollback") Assert.IsTrue(store.TryStartNext("added", RequiredFiles));
            int unfinished = store.BeginBoot();
            switch (then)
            {
                case "somebody uses the machine": store.EndBoot(unfinished); break;
                case "the system works": store.ConfirmActiveGeneration("os-1"); break;
                case "somebody has seen it":
                    Assert.IsTrue(store.ForgetFailures());
                    store.EndBoot(unfinished); // The later one does not bring them back.
                    break;
                case "a generation is chosen": Assert.IsTrue(store.TryStartNext("added", RequiredFiles)); break;
                case "a rollback": Assert.IsTrue(store.TryForceRollback(RequiredFiles)); break;
            }

            Assert.AreEqual(expected, Start().BeginBoot());

            GenerationStore Start()
            {
                var store = new GenerationStore(Path.Combine(root, "bin"));
                store.UseImage(root);
                return store;
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void OnlyFailuresInARowGiveAGenerationUp()
    {
        string root = Directory.CreateTempSubdirectory("melody-failures-").FullName;
        try
        {
            CreateGeneration(root, "os-1");
            for (int boot = 0; boot < 6; boot++)
            {
                // It fails in every second boot, and runs well in the others.
                Assert.IsFalse(Start().SelectGenerationToLaunch(RequiredFiles).EnterRecovery, $"Boot {boot}");
                if (boot % 2 == 0) Start().RecordLaunchFailure("os-1", "ended");
                else Assert.IsTrue(Start().ForgetFailures());
            }

            Assert.IsFalse(Start().ForgetFailures());
            for (int failure = 0; failure < 3; failure++)
            {
                Assert.IsFalse(Start().SelectGenerationToLaunch(RequiredFiles).EnterRecovery);
                Start().RecordLaunchFailure("os-1", "ended");
            }

            Assert.IsTrue(Start().SelectGenerationToLaunch(RequiredFiles).EnterRecovery);
            Assert.IsTrue(Start().ForgetFailures());
            Assert.AreEqual("os-1", Start().SelectGenerationToLaunch(RequiredFiles).GenerationId);

            // Each boot reads what the one before has stored.
            GenerationStore Start()
            {
                var store = new GenerationStore(Path.Combine(root, "bin"));
                store.UseImage(root);
                return store;
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void AGenerationThatSomebodyAsksForStartsNextWithAllItsAttempts()
    {
        string root = Directory.CreateTempSubdirectory("melody-start-next-").FullName;
        try
        {
            CreateGeneration(root, "os-1");
            var store = new GenerationStore(Path.Combine(root, "bin"), maxAttempts: 2);
            store.UseImage(root);
            CreateGeneration(store.RootDirectory, "added");
            store.RecordLaunchFailure("os-1", "ended");

            Assert.IsFalse(store.TryStartNext("missing", RequiredFiles));
            Assert.IsFalse(store.TryStartNext("../os-1", RequiredFiles));
            Assert.AreEqual("ended", store.LoadBootRecord(out _).LastFailureReason, "Nothing is written.");

            // When it fails, the one that worked before follows, with the failures that it already had.
            for (int round = 0; round < 2; round++)
            {
                Assert.IsTrue(store.TryStartNext("added", RequiredFiles));
                for (int attempt = 0; attempt < 2; attempt++) Assert.AreEqual("added", store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
                Assert.AreEqual("os-1", store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
            }

            Assert.AreEqual(1, store.LoadBootRecord(out _).ConfirmedFailures);
            store.RecordLaunchFailure("os-1", "ended again");
            Assert.IsTrue(store.SelectGenerationToLaunch(RequiredFiles).EnterRecovery);

            // The one that worked can replace one that waits.
            Assert.IsTrue(store.TryStartNext("added"));
            Assert.IsTrue(store.TryStartNext("os-1", RequiredFiles));
            BootRecord record = store.LoadBootRecord(out _);
            Assert.AreEqual(("os-1", null, 0, null), (record.ConfirmedGenerationId, record.PendingGenerationId, record.ConfirmedFailures, record.LastFailureReason));
            Assert.AreEqual("os-1", store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void ADeployedGenerationThatIsNotConfirmedDoesNotStartInTheNextBoot()
    {
        string root = Directory.CreateTempSubdirectory("melody-deployed-").FullName;
        try
        {
            CreateGeneration(root, "os-1");
            GenerationStore boot = Start();
            foreach (string id in (string[])["built", "deployed"]) CreateGeneration(boot.RootDirectory, id);
            File.WriteAllText(Path.Combine(boot.GetGenerationDirectory("deployed"), GenerationStore.DeployedFileName), string.Empty);

            // In the boot of the deployment, it has all its attempts. Then the power goes.
            Assert.IsTrue(boot.TryStartNext("deployed", RequiredFiles));
            for (int attempt = 0; attempt < 2; attempt++) Assert.AreEqual("deployed", boot.SelectGenerationToLaunch(RequiredFiles).GenerationId);
            boot = Start();
            GenerationLaunchDecision decision = boot.SelectGenerationToLaunch(RequiredFiles);
            Assert.AreEqual(("os-1", true), (decision.GenerationId, decision.IsRollback));
            StringAssert.Contains(boot.LoadBootRecord(out _).LastFailureReason, "'deployed'");
            Assert.AreEqual("os-1", Start().SelectGenerationToLaunch(RequiredFiles).GenerationId);

            // It is as any other one when somebody asks for it again, and after it was confirmed.
            Assert.IsTrue(boot.TryStartNext("deployed", RequiredFiles));
            Assert.AreEqual("deployed", boot.SelectGenerationToLaunch(RequiredFiles).GenerationId);
            boot.ConfirmActiveGeneration("deployed");
            Assert.AreEqual("deployed", Start().SelectGenerationToLaunch(RequiredFiles).GenerationId);

            // One that the machine has built does not wait for a PC.
            Assert.IsTrue(boot.TryStartNext("built", RequiredFiles));
            Assert.AreEqual("built", Start().SelectGenerationToLaunch(RequiredFiles).GenerationId);

            // Each boot reads what the one before has stored.
            GenerationStore Start()
            {
                var store = new GenerationStore(Path.Combine(root, "bin"));
                store.UseImage(root);
                return store;
            }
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
    public void KillAndRemoveAllCgroups_KillsEveryComponentCgroup()
    {
        string root = Directory.CreateTempSubdirectory("melody-cgroup-test-").FullName;
        try
        {
            string[] components = [Path.Combine(root, "melody.demo-1"), Path.Combine(root, "build-worker-2")];
            foreach (string path in components)
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "cgroup.kill"), "");
                File.WriteAllText(Path.Combine(path, "cgroup.events"), "populated 0\nfrozen 0\n");
            }

            // Unlike cgroupfs, an ordinary directory containing these files cannot be removed.
            var failure = Assert.ThrowsExactly<AggregateException>(() => new CgroupManager(root).KillAndRemoveAllCgroups());
            Assert.AreEqual(components.Length, failure.InnerExceptions.Count);
            foreach (string path in components) Assert.AreEqual("1", File.ReadAllText(Path.Combine(path, "cgroup.kill")));

            new CgroupManager(Path.Combine(root, "missing")).KillAndRemoveAllCgroups();
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void CgroupCleanup_ReportsFailuresAndSharesOneDrainDeadline()
    {
        string root = Directory.CreateTempSubdirectory("melody-cgroup-test-").FullName;
        try
        {
            for (int i = 0; i < 6; i++) Directory.CreateDirectory(Path.Combine(root, $"app-{i}"));
            string[] groups = Directory.GetDirectories(root);
            // The first group has no kill file. All the others stay populated after SIGKILL.
            foreach (string path in groups.Skip(1))
            {
                File.WriteAllText(Path.Combine(path, "cgroup.kill"), "");
                File.WriteAllText(Path.Combine(path, "cgroup.events"), "populated 1\n");
            }

            var manager = new CgroupManager(root);
            long start = Stopwatch.GetTimestamp();
            var failure = Assert.ThrowsExactly<AggregateException>(() => manager.KillAndRemoveAllCgroups(TimeSpan.FromMilliseconds(300)));
            Assert.IsTrue(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(1), "Each group must not get a fresh timeout.");
            Assert.AreEqual(1, failure.InnerExceptions.OfType<FileNotFoundException>().Count());
            Assert.AreEqual(5, failure.InnerExceptions.OfType<TimeoutException>().Count());
            foreach (string path in groups.Skip(1)) Assert.AreEqual("1", File.ReadAllText(Path.Combine(path, "cgroup.kill")));

            Assert.ThrowsExactly<TimeoutException>(() => manager.KillAndRemoveCgroup(groups[1], TimeSpan.Zero));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => manager.KillAndRemoveCgroup(root + Path.DirectorySeparatorChar));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => manager.KillAndRemoveAllCgroups(TimeSpan.MinValue));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void WaitUntilEmpty_WaitsForTheProcessesWithoutKillingThem()
    {
        string root = Directory.CreateTempSubdirectory("melody-cgroup-test-").FullName;
        try
        {
            string events = Path.Combine(root, "cgroup.events");
            File.WriteAllText(events, "populated 1\nfrozen 0\n");
            var manager = new CgroupManager(root);
            Assert.IsFalse(manager.WaitUntilEmpty(TimeSpan.Zero));
            Assert.IsFalse(manager.WaitUntilEmpty(TimeSpan.FromMilliseconds(100)));

            Task<bool> wait = Task.Run(() => manager.WaitUntilEmpty(TimeSpan.FromSeconds(30)));
            // As the kernel does, the change is there at once.
            string next = Path.Combine(root, "next");
            File.WriteAllText(next, "populated 0\nfrozen 0\n");
            while (true)
            {
                try
                {
                    File.Move(next, events, overwrite: true);
                    break;
                }
                catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
                {
                    // The other thread reads the file.
                }
            }

            Assert.IsTrue(wait.Result);
            Assert.HasCount(1, Directory.GetFileSystemEntries(root), "No group was killed or removed.");
            Assert.IsTrue(new CgroupManager(Path.Combine(root, "missing")).WaitUntilEmpty(TimeSpan.Zero), "Nothing ever started there.");
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => manager.WaitUntilEmpty(TimeSpan.FromSeconds(-1)));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void AComponentThatOutlivesItsParentIsNotKilledWithTheHandle()
    {
        var spec = new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant("melody.log", "os", "melody-log", IsolationProfile.System, NetworkIsolationMode.None, ResourceQuota.DefaultApp, false,
                new Dictionary<string, ResolvedDirectoryGrant>(), new Dictionary<string, ResolvedDeviceGrant>(), new HashSet<string>()),
            ExecutablePath = "/usr/lib/melody/melody-log",
            Arguments = ["melody-log"],
            OutlivesParent = true,
        };
        SpawnOptions options = new ComponentSupervisor().BuildSpawnOptions(spec, LinuxArchitecture.X64);
        Assert.AreEqual(ComponentSupervisor.SupervisedCloneFlags & ~CloneFlags.PidFdAutoKill, options.CloneFlags, "Only the kill is left out.");
    }

    [TestMethod]
    public void SupervisedProcess_ReportsExitStatusesAndStops()
    {
        RequireAutoKill();
        using (SupervisedProcess exits = StartShell("exit 75"))
        {
            ProcessExitStatus status;
            Assert.IsTrue(SpinWait.SpinUntil(() => exits.TryPollExit(out status), 10_000));
            Assert.IsTrue(exits.TryPollExit(out status), "The status stays available.");
            Assert.AreEqual(75, status.ExitCode);
            exits.StopAndReap();
        }

        using SupervisedProcess ignoresTerm = StartShell("trap '' TERM; while :; do sleep 0.1; done");
        Assert.IsFalse(ignoresTerm.TryPollExit(out _));
        Thread.Sleep(200);
        ignoresTerm.StopAndReap(TimeSpan.FromMilliseconds(200));
        Assert.IsTrue(ignoresTerm.TryPollExit(out ProcessExitStatus killed));
        Assert.AreEqual(9, killed.Signal);
    }

    [TestMethod]
    public void SupervisedProcess_DisposalAndFinalizationCloseTheLifetimeHandle()
    {
        RequireAutoKill();
        using var process = StartShell("exec sleep 30");
        using var observer = PidFd.Open(process.Pid).ThrowIfError();
        using var pid = observer.Borrow();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.IsFalse(process.TryPollExit(out _), "A live process handle must keep the pidfd open.");
        process.Dispose();
        Assert.AreEqual(9, PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(5)).ThrowIfError()!.Value.Signal);

        using var abandoned = ObserveAbandonedProcess();
        using var other = abandoned.Borrow();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.AreEqual(9, PidFd.WaitForExit(other.Fd, TimeSpan.FromSeconds(5)).ThrowIfError()!.Value.Signal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static OwnedFd ObserveAbandonedProcess()
    {
        var process = StartShell("exec sleep 30");
        var observer = PidFd.Open(process.Pid).ThrowIfError();
        GC.KeepAlive(process);
        return observer;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [DoNotParallelize] // Counts the namespace descriptors held by the runner.
    public async Task ConfinedBuildRunner_TerminatesWorkerAndDescendants(bool cancel)
    {
        RequireAutoKill();
        // Enabling controllers is only appropriate on an explicitly delegated test hierarchy.
        string? parent = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT");
        if (string.IsNullOrEmpty(parent) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");

        string root = Path.Combine(parent, $"worker-test-{Guid.NewGuid():N}");
        string work = Directory.CreateTempSubdirectory("melody-worker-").FullName;
        var manager = new CgroupManager(root);
        try
        {
            var invocation = new BuildProcessInvocation(
                "/bin/sh", ["-c", "sleep 30 & echo $$ > worker; wait"], new Dictionary<string, string> { ["PATH"] = "/bin:/usr/bin" },
                work, 65534, 65534, ResourceQuota.DefaultBuildWorker, TimeSpan.FromSeconds(cancel ? 15 : 1), 4096)
            {
                ReadOnlyPaths = ["/bin", "/usr/bin"], // The default paths have the libraries of the shell.
                WritablePaths = [work],
            };
            using var cancellation = new CancellationTokenSource();
            var run = new LinuxConfinedBuildProcessRunner(manager).RunAsync(invocation, cancellation.Token);
            string marker = Path.Combine(work, "worker");
            if (cancel)
            {
                Assert.IsTrue(SpinWait.SpinUntil(() => run.IsCompleted || (File.Exists(marker) && new FileInfo(marker).Length > 0), 10_000));
                // The worker can write the marker before its parent returns from spawn.
                bool released = SpinWait.SpinUntil(() => ComponentFileViewTests.NamespaceDescriptors().Length == 0, 2_000);
                cancellation.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => run);
                Assert.IsTrue(released, "Only the running worker should keep its mount namespace.");
            }
            else
            {
                var result = await run;
                Assert.IsTrue(result.TimedOut, result.Output);
            }

            int pid = int.Parse(File.ReadAllText(marker));
            Assert.IsFalse(Directory.Exists($"/proc/{pid}"));
            Assert.IsEmpty(Directory.GetDirectories(root), "The descendant must be gone for rmdir to succeed.");

            Directory.CreateDirectory(Path.Combine(root, "abandoned", "nested"));
            manager.KillAndRemoveAllCgroups();
            Assert.IsEmpty(Directory.GetDirectories(root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                manager.KillAndRemoveAllCgroups();
                Directory.Delete(root);
            }
            Directory.Delete(work, true);
        }
    }

    private static void RequireAutoKill()
    {
        if (!OperatingSystem.IsLinux() || !KernelFeatureProbe.Probe().PidFdAutoKillSupported) Assert.Inconclusive("Requires Linux 7.1.");
    }

    private static SupervisedProcess StartShell(string script)
    {
        SpawnResult child = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["/bin/sh", "-c", script],
            Environment = ["PATH=/usr/bin:/bin"],
            CloneFlags = ComponentSupervisor.SupervisedCloneFlags,
        });
        Assert.IsTrue(child.IsSuccess, ComponentSupervisor.DescribeSpawnFailure(child));
        return new SupervisedProcess("test", "test", child.Pid, child.PidFd, null, null);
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

        // Default config uses Standard mode (prebuilt OS assemblies, no boot-time build) and dev_channel disabled.
        BootConfig defaults = BootConfig.Parse("console=ttyAMA0 rdinit=/init");
        Assert.AreEqual(MelodyBootMode.Standard, defaults.Mode);
        Assert.IsTrue(defaults.Prebuilt);
        Assert.IsFalse(defaults.DevChannelEnabled);
        Assert.AreEqual("ttyAMA0", defaults.ConsoleDevice);
        Assert.AreEqual(BootConfig.DefaultGraceSeconds, defaults.GraceSeconds);

        // Opt-in self-hosting mode enables boot-time build unless melody.prebuilt=1 is also set.
        BootConfig selfHost = BootConfig.Parse("melody.mode=selfhost");
        Assert.AreEqual(MelodyBootMode.SelfHost, selfHost.Mode);
        Assert.IsFalse(selfHost.Prebuilt);
    }

    [TestMethod]
    [DataRow("", 90, 30)]
    [DataRow("melody.confirm_sec=1", 90, 1)]
    [DataRow("melody.confirm_sec=0", 90, 0)]
    [DataRow("melody.confirm_sec=-5", 90, 0)]
    [DataRow("melody.confirm_sec=soon", 90, 30)]
    [DataRow("melody.grace_sec=10", 10, 5)] // The rest is for the start.
    [DataRow("melody.confirm_sec=20 melody.grace_sec=50", 50, 20)]
    public void ConfirmPeriod_IsPartOfTheGracePeriod(string commandLine, int grace, int confirm)
    {
        BootConfig config = BootConfig.Parse(commandLine);
        Assert.AreEqual(grace, config.GraceSeconds);
        Assert.AreEqual(TimeSpan.FromSeconds(confirm), config.ConfirmPeriod);
    }

    [TestMethod]
    public void MelodyAppManifest_RoundTripAndRejectsTraversal()
    {
        var manifest = new MelodyAppManifest
        {
            Id = "melody.demo",
            Version = "0.1.0",
            EntryAssembly = "XenoAtom.Melody.DemoApp.dll",
            Description = "Confined demo app",
        };

        string json = manifest.ToJson();
        MelodyAppManifest parsed = MelodyAppManifest.Parse(json);
        Assert.AreEqual("melody.demo", parsed.Id);
        Assert.AreEqual("XenoAtom.Melody.DemoApp.dll", parsed.EntryAssembly);
        Assert.AreEqual(MelodySharedFrameworkInfo.DefaultFrameworkName, parsed.FrameworkName);
        Assert.AreEqual(MelodySharedFrameworkInfo.DefaultFrameworkVersion, parsed.FrameworkVersion);

        string tempDir = Directory.CreateTempSubdirectory("melody-app-manifest-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(tempDir, MelodySharedFrameworkInfo.ManifestFileName), json);
            Assert.IsTrue(MelodyAppManifest.TryLoadFromDirectory(tempDir, out MelodyAppManifest? loaded));
            Assert.IsNotNull(loaded);
            Assert.AreEqual(Path.Combine(tempDir, "XenoAtom.Melody.DemoApp.dll"), loaded.ResolveEntryAssemblyPath(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(
            """{"schemaVersion":1,"id":"melody.bad","version":"1.0.0","entryAssembly":"../escape.dll"}"""));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(
            """{"schemaVersion":1,"id":"../bad","version":"1.0.0","entryAssembly":"App.dll"}"""));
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

            var store = new GenerationStore(binDir, maxAttempts: 2);

            // Empty store -> enter recovery.
            GenerationLaunchDecision emptyDecision = store.SelectGenerationToLaunch(["XenoAtom.Melody.System.dll"]);
            Assert.IsTrue(emptyDecision.EnterRecovery);

            // Cold first boot: stage & install gen1, mark pending, launch, confirm.
            string stage1 = Path.Combine(binDir, ".stage-1");
            Directory.CreateDirectory(stage1);
            File.WriteAllText(Path.Combine(stage1, "XenoAtom.Melody.System.dll"), "fake-dll-v1");
            store.StageAndInstallGeneration(gen1, stage1, ["XenoAtom.Melody.System.dll"]);
            Assert.IsTrue(store.TryStartNext(gen1));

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
            Assert.IsTrue(store.TryStartNext(gen2));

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
    [DataRow(1, true)]
    [DataRow(2, false)]
    [DataRow(5, false)]
    public void The_limit_of_attempts_is_that_of_this_boot(int maxAttempts, bool entersRecovery)
    {
        string bin = Directory.CreateTempSubdirectory("melody-attempts-").FullName;
        try
        {
            var store = new GenerationStore(bin, maxAttempts);
            CreateGeneration(bin, "dev-1");
            // As an earlier boot with the default limit left it.
            File.WriteAllText(store.BootRecordPath, """{ "schemaVersion": 1, "confirmedGenerationId": "dev-1", "confirmedFailures": 1, "maxAttempts": 3 }""");

            Assert.AreEqual(entersRecovery, store.SelectGenerationToLaunch(RequiredFiles).EnterRecovery);

            CreateGeneration(bin, "dev-2");
            Assert.IsTrue(store.TryStartNext("dev-2"));
            for (int attempt = 0; attempt < maxAttempts; attempt++) Assert.IsTrue(store.SelectGenerationToLaunch(RequiredFiles).IsPending);
            Assert.IsFalse(store.SelectGenerationToLaunch(RequiredFiles).IsPending);
        }
        finally
        {
            Directory.Delete(bin, recursive: true);
        }
    }

    [TestMethod]
    public void The_generation_inside_the_image_starts_from_there_and_remains_when_all_others_fail()
    {
        string root = Directory.CreateTempSubdirectory("melody-image-").FullName;
        try
        {
            string image = Path.Combine(root, "image"), bin = Path.Combine(root, "bin");
            string inside = CreateGeneration(image, "os-1");
            var store = new GenerationStore(bin, maxAttempts: 1);
            store.UseImage(image);

            GenerationLaunchDecision first = store.SelectGenerationToLaunch(RequiredFiles);
            Assert.AreEqual("os-1", first.GenerationId);
            Assert.AreEqual(inside, first.GenerationDirectory);
            store.ConfirmActiveGeneration("os-1");
            Assert.IsFalse(Directory.Exists(Path.Combine(bin, "gen-os-1")), "Nothing is copied.");

            // Two generations are added to this image, and both work at first.
            foreach (string id in new[] { "added-1", "added-2" })
            {
                CreateGeneration(bin, id);
                Assert.IsTrue(store.TryStartNext(id));
                Assert.AreEqual(id, store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
                store.ConfirmActiveGeneration(id);
            }

            foreach (string expected in new[] { "added-1", "os-1" })
            {
                string crashed = store.LoadBootRecord(out _).ConfirmedGenerationId!;
                store.RecordLaunchFailure(crashed, "crashed");
                GenerationLaunchDecision decision = store.SelectGenerationToLaunch(RequiredFiles);
                Assert.IsTrue(decision.IsRollback);
                Assert.AreEqual(expected, decision.GenerationId);
                Assert.AreEqual(crashed, store.LoadBootRecord(out _).RejectedGenerationId);
            }

            store.RecordLaunchFailure("os-1", "The last one crashed too.");
            GenerationLaunchDecision last = store.SelectGenerationToLaunch(RequiredFiles);
            Assert.IsTrue(last.EnterRecovery);
            Assert.AreEqual("The last one crashed too.", last.Reason);

            // A damaged record must not keep a machine from starting.
            File.WriteAllText(store.BootRecordPath, "{ not valid json !!!");
            Assert.AreEqual("os-1", store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void A_rollback_ends_at_the_generation_inside_the_image()
    {
        string root = Directory.CreateTempSubdirectory("melody-rollback-").FullName;
        try
        {
            string image = Path.Combine(root, "image"), bin = Path.Combine(root, "bin");
            CreateGeneration(image, "os-1");
            CreateGeneration(bin, "added-1");
            var store = new GenerationStore(bin);
            store.UseImage(image);
            // The record names no generation before this one.
            store.SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = "added-1" });

            Assert.IsTrue(store.TryForceRollback(RequiredFiles));
            Assert.AreEqual("os-1", store.SelectGenerationToLaunch(RequiredFiles).GenerationId);
            Assert.IsFalse(store.TryForceRollback(RequiredFiles));
            Assert.AreEqual("added-1", store.LoadBootRecord(out _).RejectedGenerationId);

            // One that waits is left in the same way.
            CreateGeneration(bin, "added-2");
            Assert.IsTrue(store.TryStartNext("added-2", RequiredFiles));
            Assert.IsTrue(store.TryForceRollback(RequiredFiles));
            Assert.AreEqual("added-2", store.LoadBootRecord(out _).RejectedGenerationId);

            // Somebody asks for it, and now it works.
            Assert.IsTrue(store.TryStartNext("added-2", RequiredFiles));
            store.ConfirmActiveGeneration("added-2");
            Assert.IsNull(store.LoadBootRecord(out _).RejectedGenerationId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Each_image_has_its_own_record_until_it_is_gone()
    {
        string root = Directory.CreateTempSubdirectory("melody-records-").FullName;
        try
        {
            string bin = Path.Combine(root, "bin");
            GenerationStore[] stores = [.. new[] { "os-1", "os-2", "os-3" }.Select(id =>
            {
                string image = Path.Combine(root, "image-" + id);
                CreateGeneration(image, id);
                var store = new GenerationStore(bin, maxAttempts: 1);
                store.UseImage(image);
                return store;
            })];
            CreateGeneration(bin, "added-to-1");
            CreateGeneration(bin, "added-to-1-and-2");
            CreateGeneration(bin, "of-nobody");
            stores[0].SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = "added-to-1", PreviousGenerationId = "added-to-1-and-2" });
            stores[1].SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = "os-2", PendingGenerationId = "added-to-1-and-2" });

            // The failure of one image says nothing about another one, and an image never starts what was added to another one.
            stores[2].RecordLaunchFailure("os-3", "crashed");
            Assert.IsTrue(stores[2].SelectGenerationToLaunch(RequiredFiles).EnterRecovery);
            Assert.AreEqual("added-to-1", stores[0].SelectGenerationToLaunch(RequiredFiles).GenerationId);

            stores[2].ForgetOtherImages(["os-2"]);

            CollectionAssert.AreEquivalent(
                new[] { "boot-record.os-2.json", "boot-record.os-3.json", "gen-added-to-1-and-2", "gen-of-nobody" },
                Directory.GetFileSystemEntries(bin).Select(Path.GetFileName).ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void An_image_has_at_most_one_generation()
    {
        string image = Directory.CreateTempSubdirectory("melody-image-").FullName;
        try
        {
            var store = new GenerationStore(Path.Combine(image, "bin"));
            store.UseImage(Path.Combine(image, "missing"));
            store.UseImage(image);
            Assert.IsNull(store.ImageGenerationId);
            Assert.AreEqual("boot-record.json", Path.GetFileName(store.BootRecordPath));

            CreateGeneration(image, "os-1");
            CreateGeneration(image, "os-2");
            Assert.ThrowsExactly<InvalidDataException>(() => store.UseImage(image));
        }
        finally
        {
            Directory.Delete(image, recursive: true);
        }
    }

    private static readonly string[] RequiredFiles = ["XenoAtom.Melody.System.dll"];

    private static string CreateGeneration(string root, string id)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "gen-" + id)).FullName;
        File.WriteAllText(Path.Combine(directory, RequiredFiles[0]), id);
        return directory;
    }

    [TestMethod]
    public void ComponentSupervisor_EnforcesEnvAllowlist_LandlockFailClosed_AndSeccomp()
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
            requireLandlock: true,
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

        // Fail closed when the kernel lacks a right that the ruleset of a confined app restricts.
        var oldKernelSupervisor = new ComponentSupervisor(landlockAbiProber: () => ComponentSupervisor.RequiredLandlockAbi - 1);
        var error = Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
            oldKernelSupervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64));
        StringAssert.Contains(error.Message, "melody.demo");
        StringAssert.Contains(error.Message, "requires Landlock ABI v10");
        StringAssert.Contains(error.Message, "reported ABI 9");
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            // The ABI error should be reported even without a writable cgroup subtree.
            var supervisorWithoutCgroups = new ComponentSupervisor(new CgroupManager("/dev/null/cgroup"), () => 9);
            Assert.AreEqual(error.Message, Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                supervisorWithoutCgroups.Launch(spec)).Message);
        }

        // Succeeds with full confinement otherwise.
        var supervisor = new ComponentSupervisor(landlockAbiProber: () => ComponentSupervisor.RequiredLandlockAbi);
        Assert.ThrowsExactly<InvalidOperationException>(() => supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64));
        Assert.ThrowsExactly<InvalidOperationException>(() => supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64,
            cgroupFd: BorrowedFd.FromRaw(5), landlockRulesetFd: BorrowedFd.FromRaw(6)), "The system view must never be the default.");
        SpawnOptions spawn = supervisor.BuildSpawnOptions(spec, LinuxArchitecture.X64, cgroupFd: BorrowedFd.FromRaw(5),
            landlockRulesetFd: BorrowedFd.FromRaw(6), mountNamespaceFd: BorrowedFd.FromRaw(8));
        Assert.AreEqual(8, spawn.MountNamespaceFd.RawFd);
        Assert.IsTrue(spawn.Flags.HasFlag(SpawnFlags.CloseOtherFds));
        Assert.IsTrue(spawn.CloneFlags.HasFlag(CloneFlags.PidFdAutoKill | CloneFlags.AutoReap));
        Assert.IsTrue(spawn.CloneFlags.HasFlag(CloneFlags.NoNewPrivs));
        Assert.IsTrue(spawn.Flags.HasFlag(SpawnFlags.DropCapabilities));
        Assert.IsTrue(spawn.CloneFlags.HasFlag(CloneFlags.NewNet));
        Assert.IsNotNull(spawn.SeccompFilter);
        Assert.IsTrue(spawn.SeccompFilter.Count > 10);
    }

    [TestMethod]
    public void IsolatedBuildWorker_GenerationIdDependsOnTheSourcesAndTheSdks()
    {
        string root = Directory.CreateTempSubdirectory("melody-sdk-identity-").FullName;
        try
        {
            string sources = Path.Combine(root, "src"), dotnet = Path.Combine(root, "dotnet");
            var worker = new IsolatedBuildWorker(new BuildWorkerOptions { SourceDirectory = sources, DotnetRoot = dotnet }, new GenerationStore(Path.Combine(root, "bin")));
            Assert.IsNull(worker.ComputeGenerationId());

            Directory.CreateDirectory(sources);
            Assert.ThrowsExactly<DirectoryNotFoundException>(() => worker.ComputeGenerationId());
            Directory.CreateDirectory(Path.Combine(dotnet, "sdk"));
            Assert.ThrowsExactly<InvalidDataException>(() => worker.ComputeGenerationId());

            var ids = new HashSet<string?>();
            foreach (string change in new[] { "dotnet/sdk/11.0.200", "dotnet/sdk/11.0.100", "src/A" })
            {
                Directory.CreateDirectory(Path.Combine(root, change));
                File.WriteAllText(Path.Combine(root, change, "file"), "");
                Assert.IsTrue(ids.Add(worker.ComputeGenerationId()), change);
                Assert.IsFalse(ids.Add(worker.ComputeGenerationId()), change);
            }

            Assert.AreEqual("11.0.100;11.0.200", IsolatedBuildWorker.GetInstalledSdks(dotnet));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IsolatedBuildWorker_OfflineArgs_EnvironmentIsolation_AndInstallation(bool changesSources)
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-worker-test-").FullName;
        try
        {
            string srcDir = Path.Combine(tempRoot, "src");
            string binDir = Path.Combine(tempRoot, "bin");
            string objDir = Path.Combine(tempRoot, "obj");
            Directory.CreateDirectory(Path.Combine(srcDir, "XenoAtom.Melody.System"));
            File.WriteAllText(Path.Combine(srcDir, "NuGet.Config"), "<configuration/>");
            string sdkDir = Path.Combine(tempRoot, "dotnet");
            Directory.CreateDirectory(Path.Combine(sdkDir, "sdk", "11.0.101"));
            string left = Path.Combine(objDir, "build-0");
            Directory.CreateDirectory(Path.Combine(left, "tmp"));

            var store = new GenerationStore(binDir);
            var options = new BuildWorkerOptions
            {
                SourceDirectory = srcDir,
                WorkRootDirectory = objDir,
                PackagesFeedDirectory = "/melody/packages",
                DotnetRoot = sdkDir,
                DotnetExecutable = Path.Combine(sdkDir, "dotnet"),
                NuGetConfigPath = Path.Combine(tempRoot, "offline.config"),
            };

            var invocations = new List<BuildProcessInvocation>();
            var fakeRunner = new DelegateBuildProcessRunner((inv, _) =>
            {
                invocations.Add(inv);
                Assert.IsFalse(Directory.Exists(left), "A build that was killed leaves nothing for ever.");
                if (inv.Arguments[0] == "build")
                {
                    int outIdx = inv.Arguments.ToList().IndexOf("-o");
                    string stageDir = inv.Arguments[outIdx + 1];
                    foreach (string file in GenerationStore.SystemFiles) File.WriteAllText(Path.Combine(stageDir, file), "compiled");
                    if (changesSources) File.WriteAllText(Path.Combine(srcDir, "New.cs"), "");
                }

                return Task.FromResult(new BuildProcessResult(0, $"ok:{inv.Arguments[0]}", TimedOut: false));
            });

            var worker = new IsolatedBuildWorker(options, store, fakeRunner);
            string id = worker.ComputeGenerationId()!;
            BuildWorkerResult result = await worker.BuildAndInstallAsync(id);

            // What was compiled is not what the id says when the sources change meanwhile.
            Assert.AreEqual(!changesSources, result.Succeeded, result.Diagnostics);
            Assert.AreEqual(!changesSources, store.IsGenerationDirectoryValid(id, GenerationStore.SystemFiles));
            Assert.IsEmpty(Directory.GetFileSystemEntries(objDir));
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
            Assert.AreEqual(options.DotnetRoot, invocations[0].Environment["DOTNET_ROOT"]);
            Assert.AreEqual("1", invocations[0].Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.IsFalse(invocations[0].Environment.ContainsKey("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));
            foreach (var invocation in invocations)
            {
                CollectionAssert.Contains(invocation.Arguments.ToList(), "--artifacts-path");
                var confinement = LinuxConfinedBuildProcessRunner.CreateConfinementSpec(invocation);
                Assert.IsTrue(confinement.Grant.RequireLandlock);
                Assert.AreEqual(NetworkIsolationMode.None, confinement.Grant.Network);
                Assert.IsFalse(confinement.Grant.Directories.Values.Any(d => d.HostPath == srcDir));
                var inputs = confinement.ReadOnlyRuntimePaths.ToList();
                CollectionAssert.Contains(inputs, srcDir);
                CollectionAssert.Contains(inputs, options.DotnetRoot);
                CollectionAssert.DoesNotContain(inputs, "/usr/dotnet");
                CollectionAssert.Contains(inputs, options.NuGetConfigPath);
                Assert.AreEqual(srcDir, confinement.WorkingDirectory);
                Assert.AreEqual(1, confinement.Grant.Directories.Count);
            }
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

    [TestMethod]
    [DataRow("quiet", null, null, RecoveryRequest.None)]
    [DataRow("melody.recovery=1", null, null, RecoveryRequest.Rescue)]
    [DataRow("melody.recovery=0", null, null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=native", "native", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=native,dev-1a2b3c4d", null, null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=hang", "hang", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=hang,dev-1a2b3c4d", null, null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=kernel,dev-1a2b3c4d", "kernel", "dev-1a2b3c4d", RecoveryRequest.None)]
    [DataRow("melody.test_crash=kernel-start", "kernel-start", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-start", "system-start", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-start,dev-1a2b3c4d", "system-start", "dev-1a2b3c4d", RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-ready,", "system-ready", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-ready,dev-1a2b3c4d melody.recovery=1", "system-ready", "dev-1a2b3c4d", RecoveryRequest.Rescue)]
    [DataRow("melody.test_crash=system-ready-always,dev-1a2b3c4d", "system-ready-always", "dev-1a2b3c4d", RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-start-normal melody.recovery=console", "system-start-normal", null, RecoveryRequest.Console)]
    [DataRow("melody.test_crash=services", "services", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=service-signals", "service-signals", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-hang", "system-hang", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-freeze,dev-1a2b3c4d", "system-freeze", "dev-1a2b3c4d", RecoveryRequest.None)]
    [DataRow("melody.test_crash=system-other", null, null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=managed", "managed", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=update-6", "update-6", null, RecoveryRequest.None)]
    [DataRow("melody.test_crash=update-7", null, null, RecoveryRequest.None)]
    public void BootConfig_ReadsTheSwitchesForTests(string commandLine, string? testCrash, string? generation, RecoveryRequest recovery)
    {
        BootConfig config = BootConfig.Parse(commandLine);
        Assert.AreEqual(testCrash, config.TestCrash);
        Assert.AreEqual(generation, config.TestCrashGeneration);
        Assert.AreEqual(recovery, config.Recovery);
    }

    [TestMethod]
    [DataRow("quiet", true)]
    [DataRow("efi_pstore.pstore_disable=0", true)]
    [DataRow("efi_pstore.pstore_disable=1", false)]
    [DataRow("efi-pstore.pstore_disable=Y", false)]
    [DataRow("efi_pstore.pstore_disable", false)]
    public void BootConfig_ReadsWhetherTheFirmwareKeepsTheLogOfAPanic(string commandLine, bool isEnabled) => Assert.AreEqual(isEnabled, BootConfig.Parse(commandLine).EfiCrashLogEnabled);

    [TestMethod]
    [DataRow("quiet", 20)]
    [DataRow("melody.watchdog_sec=0", 0)]
    [DataRow("melody.watchdog_sec=-1", 0)]
    [DataRow("melody.watchdog_sec=1", BootConfig.MinWatchdogSeconds)]
    [DataRow("melody.watchdog_sec=5", 5)]
    [DataRow("melody.watchdog_sec=100000", BootConfig.MaxWatchdogSeconds)]
    [DataRow("melody.watchdog_sec=soon", 20)]
    public void BootConfig_ReadsTheTimeOfTheWatchdog(string commandLine, int seconds) =>
        Assert.AreEqual(TimeSpan.FromSeconds(seconds), BootConfig.Parse(commandLine).WatchdogTimeout);

    [TestMethod]
    [DataRow("A", 'A', BootCopyReason.Default)]
    [DataRow("B,trial", 'B', BootCopyReason.Trial)]
    [DataRow("A,fallback", 'A', BootCopyReason.Fallback)]
    [DataRow("B,only", 'B', BootCopyReason.Only)]
    [DataRow("B,of a later boot loader", 'B', BootCopyReason.Default)]
    public void BootConfig_ReadsWhichCopyTheBootLoaderStarted(string value, char letter, BootCopyReason reason)
    {
        // The boot loader adds its parameters at the end, so those of an image or of a machine never win.
        BootCopy? copy = BootConfig.Parse($"melody.copy=C melody.esp=1 quiet melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10 melody.copy=\"{value}\"").Copy;
        Assert.AreEqual(new BootCopy(letter, reason, new Guid("01020304-0506-0708-090a-0b0c0d0e0f10")), copy);
    }

    [TestMethod]
    [DataRow("quiet", "melody")]
    [DataRow("melody.name=kitchen", "kitchen")]
    [DataRow("melody.name=melody-vm quiet melody.name=PC-2", "PC-2")]
    [DataRow("melody.name=\"kitchen\"", "kitchen")]
    [DataRow("melody.name=a23456789012345678901234567890123456789012345678901234567890123", "a23456789012345678901234567890123456789012345678901234567890123")]
    public void BootConfig_ReadsTheNameOfTheMachine(string commandLine, string name)
    {
        BootConfig config = BootConfig.Parse(commandLine);
        Assert.AreEqual(name, config.MachineName);
        Assert.IsEmpty(config.IgnoredParameters);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("-kitchen")]
    [DataRow("kitchen-")]
    [DataRow("my.kitchen")]
    [DataRow("my_kitchen")]
    [DataRow("k\u00fcche")]
    [DataRow("localhost")]
    [DataRow("(none)")]
    [DataRow("a234567890123456789012345678901234567890123456789012345678901234")]
    public void BootConfig_IgnoresANameThatNoNetworkAccepts(string name)
    {
        BootConfig config = BootConfig.Parse($"melody.name=melody-vm melody.name={name}");
        Assert.AreEqual("melody-vm", config.MachineName);
        CollectionAssert.AreEqual(new[] { $"melody.name={name}" }, config.IgnoredParameters.ToArray());
    }

    [TestMethod]
    [DataRow("melody.set=melody.time:servers=10.0.2.2:10123", "melody.time", "servers", "10.0.2.2:10123")]
    [DataRow("melody.set=melody.time:servers=", "melody.time", "servers", "")]
    [DataRow("melody.set=sample.clock:text=a=b", "sample.clock", "text", "a=b")]
    [DataRow("melody.set=\"sample.clock:text=good morning\"", "sample.clock", "text", "good morning")]
    [DataRow("melody.set=sample.clock:text=\"good  morning\"", "sample.clock", "text", "good  morning")]
    public void BootConfig_ReadsASetting(string commandLine, string service, string name, string value)
    {
        BootConfig config = BootConfig.Parse($"quiet {commandLine} loglevel=3");
        CollectionAssert.AreEqual(new[] { new BootSetting(service, name, value) }, config.Settings.ToArray());
        Assert.IsEmpty(config.IgnoredParameters);
        Assert.AreEqual("3", config.RawParameters["loglevel"]);
    }

    [TestMethod]
    public void BootConfig_KeepsAllSettingsInTheirOrder()
    {
        BootConfig config = BootConfig.Parse("melody.set=melody.time:servers=a melody.set=melody.network:address=10.0.2.50/24 melody.set=melody.time:servers=b");
        BootSetting[] expected = [new("melody.time", "servers", "a"), new("melody.network", "address", "10.0.2.50/24"), new("melody.time", "servers", "b")];
        CollectionAssert.AreEqual(expected, config.Settings.ToArray());
    }

    [TestMethod]
    [DataRow("melody.set")]
    [DataRow("melody.set=")]
    [DataRow("melody.set=melody.time")]
    [DataRow("melody.set=servers=a")]
    [DataRow("melody.set=melody.time:servers")]
    [DataRow("melody.set=time:servers=a")]
    [DataRow("melody.set=../time:servers=a")]
    [DataRow("melody.set=melody.time:=a")]
    [DataRow("melody.set=melody.time:Servers=a")]
    [DataRow("melody.set=melody.time:servers=\"a\tb\"")]
    public void BootConfig_NamesASettingThatCannotBeOne(string parameter)
    {
        BootConfig config = BootConfig.Parse($"quiet {parameter} melody.set=melody.time:servers=b");
        CollectionAssert.AreEqual(new[] { new BootSetting("melody.time", "servers", "b") }, config.Settings.ToArray());
        CollectionAssert.AreEqual(new[] { parameter }, config.IgnoredParameters.ToArray());
    }

    [TestMethod]
    [DataRow("quiet")]
    [DataRow("melody.copy=A")]
    [DataRow("melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10")]
    [DataRow("melody.copy=C melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10")]
    [DataRow("melody.copy=AB melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10")]
    [DataRow("melody.copy=A melody.esp=0102030405060708090a0b0c0d0e0f10")]
    public void BootConfig_KnowsNoCopyWithoutTheBootLoader(string commandLine) => Assert.IsNull(BootConfig.Parse(commandLine).Copy);

    [TestMethod]
    public void BootConfig_ConstructorAndParse_MatchDefaultsAndCanSelfHostRebuild()
    {
        var ctorStd = new BootConfig(MelodyBootMode.Standard);
        var parseStd = BootConfig.Parse("melody.mode=standard");
        Assert.IsTrue(ctorStd.Prebuilt);
        Assert.AreEqual(parseStd.Prebuilt, ctorStd.Prebuilt);
        Assert.IsFalse(ctorStd.CanSelfHostRebuild);

        var ctorDev = new BootConfig(MelodyBootMode.Dev);
        var parseDev = BootConfig.Parse("melody.mode=dev");
        Assert.IsTrue(ctorDev.Prebuilt);
        Assert.AreEqual(parseDev.Prebuilt, ctorDev.Prebuilt);
        Assert.IsFalse(ctorDev.CanSelfHostRebuild);

        var ctorSelf = new BootConfig(MelodyBootMode.SelfHost);
        var parseSelf = BootConfig.Parse("melody.mode=selfhost");
        Assert.IsFalse(ctorSelf.Prebuilt);
        Assert.AreEqual(parseSelf.Prebuilt, ctorSelf.Prebuilt);
        Assert.IsTrue(ctorSelf.CanSelfHostRebuild);

        var selfPrebuilt = new BootConfig(MelodyBootMode.SelfHost, prebuilt: true);
        Assert.IsFalse(selfPrebuilt.CanSelfHostRebuild);

        var osCfg = BootConfig.Parse("console=ttyS0 melody.os=auto melody.mode=dev");
        Assert.AreEqual("auto", osCfg.OsImageDevice);
        var osExplicit = BootConfig.Parse("melody.os=/dev/vda");
        Assert.AreEqual("/dev/vda", osExplicit.OsImageDevice);
    }

    [TestMethod]
    public void MelodyAppManifest_RejectsEmptyNullMalformedAndTraversal()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(null));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(""));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse("   "));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse("{bad"));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(
            """{"schemaVersion":1,"id":"ok","version":"0.1.0","entryAssembly":"../evil.dll","frameworkName":"XenoAtom.Melody.App","frameworkVersion":"0.1.0"}"""));
        Assert.ThrowsExactly<InvalidDataException>(() => MelodyAppManifest.Parse(
            """{"schemaVersion":1,"id":"ok","version":"0.1.0","entryAssembly":"App.dll","frameworkName":"../evil","frameworkVersion":"0.1.0"}"""));
    }

    [TestMethod]
    public void MelodyGenerationManifest_VerifiesIntegrityAndDetectsTampering()
    {
        string root = Directory.CreateTempSubdirectory("melody-gen-manifest-").FullName;
        try
        {
            string genDir = Path.Combine(root, "gen-abc");
            string fwRoot = Path.Combine(root, "shared");
            string fwDir = Path.Combine(fwRoot, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-gdeadbeef");
            Directory.CreateDirectory(genDir);
            Directory.CreateDirectory(fwDir);

            byte[] sysBytes = "system-payload"u8.ToArray();
            byte[] fwBytes = "framework-payload"u8.ToArray();
            File.WriteAllBytes(Path.Combine(genDir, "XenoAtom.Melody.System.dll"), sysBytes);
            File.WriteAllBytes(Path.Combine(fwDir, "XenoAtom.Melody.dll"), fwBytes);

            var manifest = new MelodyGenerationManifest
            {
                GenerationId = "abc",
                EntryAssembly = "XenoAtom.Melody.System.dll",
                FrameworkName = MelodySharedFrameworkInfo.DefaultFrameworkName,
                FrameworkVersion = "0.1.0-gdeadbeef",
                Files = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["XenoAtom.Melody.System.dll"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sysBytes)),
                },
                FrameworkAssemblies = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["XenoAtom.Melody.dll"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fwBytes)),
                },
            };

            string json = System.Text.Json.JsonSerializer.Serialize(manifest, MelodyAppManifestJsonContext.Default.MelodyGenerationManifest);
            var parsed = MelodyGenerationManifest.Parse(json);
            parsed.VerifyIntegrity(genDir, fwRoot);

            // Tampering with a shared framework assembly must fail verification!
            File.WriteAllBytes(Path.Combine(fwDir, "XenoAtom.Melody.dll"), "tampered"u8.ToArray());
            Assert.ThrowsExactly<InvalidDataException>(() => parsed.VerifyIntegrity(genDir, fwRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class DelegateBuildProcessRunner(Func<BuildProcessInvocation, CancellationToken, Task<BuildProcessResult>> callback)
        : IBuildProcessRunner
    {
        public Task<BuildProcessResult> RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken = default) =>
            callback(invocation, cancellationToken);
    }
}
