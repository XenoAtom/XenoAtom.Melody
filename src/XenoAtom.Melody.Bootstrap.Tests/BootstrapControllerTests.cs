// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

[TestClass]
public sealed class BootstrapControllerTests
{
    [TestMethod]
    public void UnhandledExceptionStillHasACauseWhenFormattingFails()
    {
        StringAssert.Contains(Program.FormatUnhandledException(new BrokenException()), nameof(BrokenException));
        StringAssert.Contains(Program.FormatUnhandledException(new InvalidOperationException("test")), "System.InvalidOperationException: test");
        StringAssert.Contains(Program.FormatUnhandledException(new Exception("outer", new Exception("inner"))), "System.Exception: inner");
        string text = Program.FormatUnhandledException(new Exception(new string('x', 100_000)));
        Assert.IsLessThanOrEqualTo(5 * 1024, text.Length);
    }

    private sealed class BrokenException : Exception
    {
        public override string Message => throw new InvalidOperationException();
    }

    [TestMethod]
    public void AutoInstall_PinsStandaloneDiskAndRefusesAmbiguousOrReadOnlyTargets()
    {
        var blank = new GptInspectionResult(DiskPartitionTableKind.Blank, null, [], false, false);
        var other = new BlockDeviceInfo("vda", "/dev/vda", 256L << 20, false, false, "", "", blank, []);
        var standalone = new GptInspectionResult(DiskPartitionTableKind.Gpt, Guid.NewGuid(),
        [
            new(1, GptDiskFormatter.EfiSystemPartitionTypeGuid, Guid.NewGuid(), 2048, 9999, 0, "MelodyEFI"),
            new(2, GptDiskFormatter.LinuxRootX64TypeGuid, Guid.NewGuid(), 10000, 19999, 0, "MelodyOS-A"),
            new(3, GptDiskFormatter.LinuxRootX64TypeGuid, Guid.NewGuid(), 20000, 29999, 0, "MelodyOS-B"),
            new(4, GptDiskFormatter.LinuxFilesystemDataTypeGuid, Guid.NewGuid(), 30000, 99999, 0, "MelodyData"),
        ], true, true);
        var boot = other with { Name = "vdb", DevicePath = "/dev/vdb", Inspection = standalone };
        Assert.AreEqual(boot, LinuxBootstrapPlatform.SelectInstallDisk([other, boot], "auto", "/dev/vdb2"));
        Assert.IsNull(LinuxBootstrapPlatform.SelectInstallDisk([other, boot with { IsReadOnly = true }], "auto", "/dev/vdb2"));
        Assert.IsNull(LinuxBootstrapPlatform.SelectInstallDisk([other], "auto", "/dev/vdb2"));
        Assert.IsNull(LinuxBootstrapPlatform.SelectInstallDisk([other, boot], "auto", null));
        Assert.IsNull(LinuxBootstrapPlatform.SelectInstallDisk([boot], "/dev/vdb2", null));
        Assert.IsNull(LinuxBootstrapPlatform.SelectInstallDisk([boot with { IsReadOnly = true }], "/dev/vdb", null));
        Assert.AreEqual(other, LinuxBootstrapPlatform.SelectInstallDisk(
            [boot with { Inspection = blank, IsReadOnly = true }, other], "auto", "/dev/vdb"));
        StringAssert.Contains(BlockDeviceDiscovery.FormatDiskTable([boot]), "MelodyOS");
        StringAssert.Contains(BlockDeviceDiscovery.FormatDiskTable([boot]), "/dev/vdb4");
    }

    [TestMethod]
    public void OsDiscovery_RequiresErofsAndUniqueCompatiblePartition()
    {
        string root = Directory.CreateTempSubdirectory("melody-os-probe-").FullName;
        try
        {
            var inspection = new GptInspectionResult(DiskPartitionTableKind.Gpt, Guid.NewGuid(),
            [
                new(1, GptDiskFormatter.EfiSystemPartitionTypeGuid, Guid.NewGuid(), 2048, 9999, 0, "MelodyEFI"),
                new(2, GptDiskFormatter.LinuxRootArm64TypeGuid, Guid.NewGuid(), 10000, 19999, 0, "MelodyOS-A"),
                new(3, GptDiskFormatter.LinuxRootArm64TypeGuid, Guid.NewGuid(), 20000, 29999, 0, "MelodyOS-B"),
            ], true, true);
            var disk = new BlockDeviceInfo("nvme0n1", Path.Combine(root, "nvme0n1"), 256L << 20, true, false, "", "", inspection, []);
            string part = disk.DevicePath + "p2";
            File.WriteAllBytes(part, new byte[4096]);
            Assert.IsNull(LinuxBootstrapPlatform.SelectOsImageDevice([disk], arm64: true));
            using (var file = File.OpenWrite(part))
            {
                file.Position = 1024;
                file.Write([0xe2, 0xe1, 0xf5, 0xe0]);
            }
            Assert.AreEqual(part, LinuxBootstrapPlatform.SelectOsImageDevice([disk], arm64: true));
            Assert.IsNull(LinuxBootstrapPlatform.SelectOsImageDevice([disk], arm64: false));
            Assert.IsNull(LinuxBootstrapPlatform.SelectOsImageDevice(
                [disk, disk with { DevicePath = Path.Combine(root, "vda") }], arm64: true));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void SourceIdentityUsesInstalledSdkVersionsRatherThanBootstrapRuntimeVersion()
    {
        string root = Directory.CreateTempSubdirectory("melody-sdk-identity-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sdk", "11.0.200"));
            Directory.CreateDirectory(Path.Combine(root, "sdk", "11.0.100"));
            Assert.AreEqual("11.0.100;11.0.200", LinuxBootstrapPlatform.GetInstalledSdkIdentity(root));
            Directory.CreateDirectory(Path.Combine(root, "sdk", "11.0.300"));
            Assert.AreEqual("11.0.100;11.0.200;11.0.300", LinuxBootstrapPlatform.GetInstalledSdkIdentity(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task FailedPersistentMountNeverLaunchesFromUnderlyingDirectory()
    {
        string root = Directory.CreateTempSubdirectory("melody-mount-failure-").FullName;
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "old");
            store.ConfirmActiveGeneration("old");
            var platform = new FakeBootstrapPlatform(store) { MountSucceeded = false };
            var controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1"), store, platform,
                new StringReader("poweroff\n"), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, platform.LaunchedGenerations.Count);
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReadErrorWhileMountingTheSystemOpensRecovery(bool failsOnRoot)
    {
        using var logs = new TestLog();
        string root = Directory.CreateTempSubdirectory("melody-damaged-image-").FullName;
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "old");
            store.ConfirmActiveGeneration("old");
            Func<bool> damaged = static () => throw new IOException("damaged image");
            var platform = new FakeBootstrapPlatform(store)
            {
                OnEnterSystemRoot = failsOnRoot ? damaged : null,
                OnMountPersistentStorage = failsOnRoot ? null : damaged,
            };
            var output = new StringWriter();
            var controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1"), store, platform,
                new StringReader("logs\npoweroff\n"), output);
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, platform.LaunchedGenerations.Count);
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);
            StringAssert.Contains(output.ToString(), "damaged image");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task EarlyMountAndColdplugFailuresRecoverBeforeEnteringTheRoot()
    {
        string root = Directory.CreateTempSubdirectory("melody-early-retry-").FullName;
        try
        {
            var steps = new List<string>();
            var store = new GenerationStore(root);
            var platform = new FakeBootstrapPlatform(store)
            {
                OnEarlyMounts = () =>
                {
                    steps.Add("early");
                    return steps.Count == 1 ? [new MountStepResult("/run", "tmpfs", false, LinuxError.NoSpaceLeft)] : [];
                },
                OnColdplug = () =>
                {
                    steps.Add("coldplug");
                    if (steps.Count == 3) throw new IOException("unreadable module database");
                },
                OnEnterSystemRoot = () => { steps.Add("root"); return true; },
                OnMountPersistentStorage = () => { steps.Add("storage"); return false; },
            };
            var controller = new BootstrapController(new BootConfig(), store, platform, new StringReader("retry\nretry\npoweroff\n"), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new[] { "early", "early", "coldplug", "coldplug", "root", "storage" }, steps);
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void ModuleComparison_RequiresBothDatabasesAndDetectsExtraModules()
    {
        string dir = Directory.CreateTempSubdirectory("melody-modules-").FullName;
        try
        {
            string boot = Path.Combine(dir, "boot.dep");
            string image = Path.Combine(dir, "image.dep");
            File.WriteAllText(boot, "a.ko:\n");
            Assert.ThrowsExactly<FileNotFoundException>(() => LinuxBootstrapPlatform.HaveSameContent(boot, image));
            File.Copy(boot, image);
            Assert.IsTrue(LinuxBootstrapPlatform.HaveSameContent(boot, image));
            File.AppendAllText(image, "b.ko: a.ko\n");
            Assert.IsFalse(LinuxBootstrapPlatform.HaveSameContent(boot, image));
        }
        finally { Directory.Delete(dir, true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RetryFromRecoveryResumesAtTheFailedMountAndRunsSelfHost(bool failsOnRoot)
    {
        string root = Directory.CreateTempSubdirectory("melody-root-retry-").FullName;
        try
        {
            var store = new GenerationStore(root);
            int roots = 0, mounts = 0;
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                SourceIdentity = "new",
                OnEnterSystemRoot = () => ++roots > 1 || !failsOnRoot,
                OnMountPersistentStorage = () => ++mounts > 1 || failsOnRoot,
                OnLaunchSystem = (id, _) =>
                {
                    controller!.RequestShutdown();
                    return new FakeSystemHandle(99, id, becomesReady: true);
                },
            };
            controller = new BootstrapController(BootConfig.Parse("melody.mode=selfhost"), store, platform,
                new StringReader("retry\n"), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(failsOnRoot ? 2 : 1, roots);
            Assert.AreEqual(failsOnRoot ? 1 : 2, mounts);
            CollectionAssert.AreEqual(new[] { "new" }, platform.BuildCalls);
            CollectionAssert.AreEqual(new[] { "new" }, platform.LaunchedGenerations);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    // An oops did not end its boot, so it does not count.
    [DataRow(1, 0, true, 1)]
    [DataRow(2, 1, true, 1)]
    [DataRow(3, 1, false, 0)]
    public async Task BootsThatFailInARowStopInTheRecoveryConsole(int panics, int consoles, bool devicesFirst, int mountsBeforeConsole)
    {
        string root = Directory.CreateTempSubdirectory("melody-crash-loop-").FullName;
        try
        {
            using var logs = new TestLog();
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "gen");
            store.ConfirmActiveGeneration("gen");
            var steps = new List<string>();
            KernelCrash[] crashes = [new("Oops", DateTimeOffset.UnixEpoch, ""), .. Enumerable.Repeat(new KernelCrash("Panic", DateTimeOffset.UnixEpoch, "<10>[ 1.0] melody-init: the reason\n"), panics)];
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                PreviousCrashes = crashes,
                OnColdplug = () => steps.Add("devices"),
                OnMountPersistentStorage = () => { steps.Add("mount"); return true; },
                OnLaunchSystem = (id, _) =>
                {
                    steps.Add("launch");
                    return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => controller!.RequestShutdown());
                },
            };
            var output = new StringWriter();
            controller = new BootstrapController(new BootConfig(), store, platform,
                new CallbackReader(() => { steps.Add("console"); return "retry"; }), output);
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

            string[] normal = ["devices", "mount", "launch"];
            CollectionAssert.AreEqual(normal, steps.Where(static s => s != "console").ToArray(), "Each step runs once.");
            Assert.AreEqual(consoles, steps.Count(static s => s == "console"));
            if (consoles > 0)
            {
                string[] before = steps.TakeWhile(static s => s != "console").ToArray();
                Assert.AreEqual(devicesFirst, before.Contains("devices"));
                Assert.AreEqual(mountsBeforeConsole, before.Count(static s => s == "mount"));
                StringAssert.Contains(output.ToString(), $"The last {panics} boots failed: melody-init: the reason");
            }

            Assert.AreEqual(1, platform.ConfirmedBoots);
            Assert.IsTrue(logs.Entries.Any(static e => e.EventId == BootEvents.SystemReady.Id));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class CallbackReader(Func<string?> read) : TextReader
    {
        public override string? ReadLine() => read();
    }

    [TestMethod]
    [DataRow(false, "retry", 0, "new")]
    [DataRow(true, "retry", 1, "new")]
    [DataRow(true, "rollback", 0, "old")]
    public async Task CrashRecoveryPrecedesBuildAndDoesNotSpendALaunchAttempt(bool selfHost, string command, int builds, string generation)
    {
        string root = Directory.CreateTempSubdirectory("melody-crash-retry-").FullName;
        try
        {
            var store = new GenerationStore(root, defaultMaxAttempts: 1);
            if (!selfHost || command == "rollback")
            {
                InstallFakeGeneration(store, "old");
                store.ConfirmActiveGeneration("old");
                InstallFakeGeneration(store, "new");
                store.RecordPendingGeneration("new");
            }

            var panic = new KernelCrash("Panic", DateTimeOffset.UnixEpoch, "");
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                PreviousCrashes = [panic, panic],
                SourceIdentity = "new",
                OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => controller!.RequestShutdown()),
            };
            int prompts = 0;
            var input = new CallbackReader(() =>
            {
                Assert.IsEmpty(platform.BuildCalls);
                Assert.AreEqual(0, store.LoadBootRecord(out _).PendingAttempts);
                return ++prompts == 1 ? command : "poweroff";
            });
            controller = new BootstrapController(selfHost ? BootConfig.Parse("melody.mode=selfhost") : new BootConfig(),
                store, platform, input, new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, prompts);
            Assert.AreEqual(builds, platform.BuildCalls.Count);
            CollectionAssert.AreEqual(new[] { generation }, platform.LaunchedGenerations);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ABootThatNeverGetsReadyIsNotConfirmed()
    {
        string root = Directory.CreateTempSubdirectory("melody-not-ready-").FullName;
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "gen");
            store.ConfirmActiveGeneration("gen");
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                OnLaunchSystem = (_, _) => { controller!.RequestShutdown(); throw new IOException("no memory"); },
            };
            using var logs = new TestLog();
            controller = new BootstrapController(new BootConfig(), store, platform, new StringReader(""), TextWriter.Null);
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, platform.ConfirmedBoots);
            StringAssert.Contains(SystemLog.FormatRecent(), "System.IO.IOException: no memory");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RecoveryInstallLaunchesFromTheFreshMountWithoutRemountingTheFailedDevice()
    {
        string root = Directory.CreateTempSubdirectory("melody-recovery-mount-").FullName;
        try
        {
            var store = new GenerationStore(root);
            int mounts = 0;
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                OnMountPersistentStorage = () => { mounts++; return false; },
                OnInstall = () =>
                {
                    InstallFakeGeneration(store, "installed");
                    store.ConfirmActiveGeneration("installed");
                },
                OnLaunchSystem = (id, _) =>
                {
                    controller!.RequestShutdown();
                    return new FakeSystemHandle(99, id, becomesReady: true);
                },
            };
            controller = new BootstrapController(BootConfig.Parse("melody.root=/dev/missing"), store, platform,
                new StringReader("install /dev/vdb\nYES\n"), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, mounts);
            CollectionAssert.AreEqual(new[] { "installed" }, platform.LaunchedGenerations);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RelaunchFromRecoveryEntersTheSystemRootBeforeItMountsStorage()
    {
        string root = Directory.CreateTempSubdirectory("melody-root-retry-").FullName;
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "old");
            store.ConfirmActiveGeneration("old");
            InstallFakeGeneration(store, "new");
            store.ConfirmActiveGeneration("new");
            var steps = new List<string>();
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                OnEnterSystemRoot = () => { steps.Add("root"); return steps.Count > 1; },
                OnMountPersistentStorage = () => { steps.Add("storage"); return true; },
                OnLaunchSystem = (id, _) =>
                {
                    controller!.RequestShutdown();
                    return new FakeSystemHandle(99, id, becomesReady: true);
                },
            };
            controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1"), store, platform,
                new StringReader("rollback\n"), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new[] { "root", "root", "storage" }, steps);
            CollectionAssert.AreEqual(new[] { "old" }, platform.LaunchedGenerations);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    [DataRow("retry\nretry\n", false)]
    [DataRow("retry\nretry\n", true)]
    public async Task RecoveryAskedOnTheCommandLineOpensOnceAndRetryBoots(string input, bool storageFailsFirst)
    {
        string root = Directory.CreateTempSubdirectory("melody-asked-recovery-").FullName;
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "gen");
            store.RecordPendingGeneration("gen");
            var output = new StringWriter();
            int mounts = 0, promptsAtLaunch = 0;
            BootstrapController? controller = null;
            var platform = new FakeBootstrapPlatform(store)
            {
                OnMountPersistentStorage = () => ++mounts > 1 || !storageFailsFirst,
                OnLaunchSystem = (id, _) =>
                {
                    promptsAtLaunch = output.ToString().Split("melody-recovery> ").Length - 1;
                    return new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => controller!.RequestShutdown());
                },
            };
            controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1 melody.recovery=1"), store, platform, new StringReader(input), output);

            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, promptsAtLaunch);
            Assert.AreEqual(storageFailsFirst, !output.ToString().Contains("Asked on the kernel command line.", StringComparison.Ordinal));
            CollectionAssert.AreEqual(new[] { "gen" }, platform.LaunchedGenerations);
            Assert.AreEqual(1, platform.ConfirmedBoots);
            Assert.AreEqual("gen", store.LoadBootRecord(out _).ConfirmedGenerationId);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RecoveryCommandFailureDoesNotTerminateRecovery()
    {
        var output = new StringWriter();
        var console = new RecoveryConsole(new StringReader("rebuild\npoweroff\n"), output,
            () => "status",
            _ => throw new IOException("build unavailable"), () => (false, "none"));
        Assert.AreEqual(RecoveryAction.PowerOff, await console.RunAsync("test"));
        StringAssert.Contains(output.ToString(), "build unavailable");
    }

    [TestMethod]
    public void RecoveryCanReadReportsWithoutAProcessDumpListener()
    {
        if (Directory.Exists(CrashReporter.PersistentDirectory) || Directory.Exists(CrashReporter.VolatileDirectory))
            Assert.Inconclusive("Do not read crash reports from the host.");
        var platform = new LinuxBootstrapPlatform(new GenerationStore(Path.GetTempPath()), new BuildWorkerOptions());
        Assert.AreEqual("No crash reports.", platform.DescribeCrashes());
    }

    [TestMethod]
    public async Task RecoveryShowsTheCrashReports()
    {
        var output = new StringWriter();
        var console = new RecoveryConsole(new StringReader("crashes\npoweroff\n"), output,
            () => "status",
            _ => throw new IOException("build unavailable"), () => (false, "none"), crashesProvider: () => "component   melody.system");
        Assert.AreEqual(RecoveryAction.PowerOff, await console.RunAsync("test"));
        StringAssert.Contains(output.ToString(), "component   melody.system");
    }

    [TestMethod]
    [DataRow("logs", "warningsOnly=False")]
    [DataRow("logs warnings", "warningsOnly=True")]
    [DataRow("logs 0 WARNINGS", "warningsOnly=True")]
    [DataRow("logs -1", "This console only shows the log of this boot.")]
    [DataRow("logs -1 warnings", "This console only shows the log of this boot.")]
    [DataRow("logs 1", "Usage: logs")]
    [DataRow("logs errors", "Usage: logs")]
    [DataRow("logs 0 0 warnings", "Usage: logs")]
    public async Task RecoveryShowsTheKernelLog(string command, string expected)
    {
        var output = new StringWriter();
        var console = new RecoveryConsole(new StringReader(command + "\npoweroff\n"), output,
            () => "status",
            _ => throw new IOException("build unavailable"), () => (false, "none"), logProvider: static warningsOnly => $"warningsOnly={warningsOnly}");
        Assert.AreEqual(RecoveryAction.PowerOff, await console.RunAsync("test"));
        StringAssert.Contains(output.ToString(), expected);
    }

    [TestMethod]
    public async Task TheKernelLogIsCopiedWhenNoOtherProcessStoresIt()
    {
        string root = Directory.CreateTempSubdirectory("melody-kernel-copy-").FullName;
        try
        {
            var store = new GenerationStore(root, defaultMaxAttempts: 1);
            InstallFakeGeneration(store, "gen-1");
            store.RecordPendingGeneration("gen-1");
            var events = new List<string>();
            var platform = new FakeBootstrapPlatform(store)
            {
                OnMountPersistentStorage = () => { events.Add("mount"); return true; },
                OnCopyKernelLog = () => events.Add("copy"),
                OnLaunchSystem = (id, _) =>
                {
                    events.Add("launch");
                    return new FakeSystemHandle(100, id, becomesReady: false, onStop: () =>
                    {
                        events.Add("stop");
                        throw new IOException("A group is still populated.");
                    });
                },
            };
            var input = new Queue<string>(["status", "poweroff"]);
            var controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1"), store, platform,
                new CallbackReader(() => { events.Add("read"); return input.Dequeue(); }), new StringWriter());
            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // The power can be cut while the console waits. The platform makes the last copy, just before the reboot.
            CollectionAssert.AreEqual(new[] { "mount", "copy", "launch", "stop", "copy", "copy", "read", "copy", "read" }, events, string.Join(' ', events));
        }
        finally { Directory.Delete(root, true); }
    }

    // The power can be cut at any time while PID 1 waits: for a build, for Stage 2, and for a command.
    [TestMethod]
    public async Task TheKernelLogIsCopiedAgainWhilePid1Waits()
    {
        string root = Directory.CreateTempSubdirectory("melody-kernel-wait-").FullName;
        try
        {
            var store = new GenerationStore(root, defaultMaxAttempts: 1);
            int copies = 0;
            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-1", OnCopyKernelLog = () => Interlocked.Increment(ref copies) };
            platform.CustomBuildHandler = async (id, _) =>
            {
                await WaitForCopiesAsync();
                InstallFakeGeneration(store, id);
                store.RecordPendingGeneration(id);
                return new BuildWorkerResult(true, id, store.GetGenerationDirectory(id), 20, "build ok");
            };
            platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(100, id, becomesReady: false, readinessGate: WaitForCopiesAsync());
            var controller = new BootstrapController(BootConfig.Parse("melody.mode=selfhost"), store, platform, new CallbackReader(() =>
            {
                WaitForCopiesAsync().Wait();
                return "poweroff";
            }), new StringWriter(), new BootstrapControllerOptions { KernelLogCopyInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(1, platform.LaunchedGenerations.Count);

            // More than the single copies before and after a wait.
            async Task WaitForCopiesAsync()
            {
                int start = Volatile.Read(ref copies);
                while (Volatile.Read(ref copies) < start + 3) await Task.Delay(1);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ShutdownCancelsPendingRecoveryReadAndStillSyncs()
    {
        string root = Directory.CreateTempSubdirectory("melody-shutdown-").FullName;
        var reader = new BlockingReader();
        try
        {
            var store = new GenerationStore(root);
            var platform = new FakeBootstrapPlatform(store);
            var controller = new BootstrapController(BootConfig.Parse("melody.prebuilt=1"), store, platform,
                reader, new StringWriter());
            Task run = controller.RunAsync();
            await reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            controller.RequestShutdown();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(platform.SyncedFilesystems);
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);
        }
        finally { reader.Release.Set(); Directory.Delete(root, true); }
    }

    private sealed class BlockingReader : TextReader
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();
        public override string? ReadLine() { Started.SetResult(); Release.Wait(); return null; }
    }

    [TestMethod]
    public async Task FirstBoot_BuildsPendingGeneration_ConfirmsOnReadiness_ReapsOrphans_AndCleanlyShutsDown()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-first-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 2);
            var platform = new FakeBootstrapPlatform(store)
            {
                SourceIdentity = "gen-v1",
                PendingOrphansToReap = 3,
                PendingHotplugEvents = 2,
            };

            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) => new FakeSystemHandle(
                pid: 42,
                generationId: genId,
                becomesReady: true,
                onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));

            var config = BootConfig.Parse("melody.mode=selfhost melody.grace_sec=5");
            controller = new BootstrapController(
                config,
                store,
                platform,
                new StringReader(string.Empty),
                new StringWriter(),
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            int exitCode = await controller.RunAsync();
            Assert.AreEqual(0, exitCode);
            Assert.AreEqual(1, platform.BuildCalls.Count);
            Assert.AreEqual("gen-v1", platform.BuildCalls[0]);
            Assert.AreEqual(1, platform.LaunchedGenerations.Count);
            Assert.AreEqual(3L, controller.TotalReapedChildren);
            Assert.AreEqual(2L, controller.TotalHotplugEvents);
            Assert.IsGreaterThan(0, platform.HotplugPollCalls);
            Assert.IsTrue(platform.SyncedFilesystems);
            Assert.AreEqual(RebootCommand.PowerOff, platform.ExecutedReboot);

            BootRecord record = store.LoadBootRecord(out bool corrupted);
            Assert.IsFalse(corrupted);
            Assert.AreEqual("gen-v1", record.ConfirmedGenerationId);
            Assert.IsNull(record.PendingGenerationId);
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    [TestMethod]
    public async Task WarmBoot_SkipsBuildWhenConfirmedGenerationMatchesSourceHash()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-warm-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 2);
            InstallFakeGeneration(store, "gen-warm");
            store.ConfirmActiveGeneration("gen-warm");

            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-warm" };

            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) => new FakeSystemHandle(
                pid: 100,
                generationId: genId,
                becomesReady: true,
                onAfterReady: () => controller!.RequestShutdown(RebootCommand.Restart));

            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost"),
                store,
                platform,
                new StringReader(string.Empty),
                new StringWriter(),
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync();
            Assert.AreEqual(0, platform.BuildCalls.Count, "Warm boot must skip redundant build.");
            CollectionAssert.AreEqual(new[] { "gen-warm" }, platform.LaunchedGenerations);
            Assert.AreEqual(RebootCommand.Restart, platform.ExecutedReboot);
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    [TestMethod]
    public async Task FailedBuild_FallsBackToExistingConfirmedGeneration()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-buildfail-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 2);
            InstallFakeGeneration(store, "gen-good");
            store.ConfirmActiveGeneration("gen-good");

            var platform = new FakeBootstrapPlatform(store)
            {
                SourceIdentity = "gen-broken-src",
                FailBuild = true,
            };

            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) => new FakeSystemHandle(
                pid: 101,
                generationId: genId,
                becomesReady: true,
                onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));

            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost"),
                store,
                platform,
                new StringReader(string.Empty),
                new StringWriter(),
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync();
            Assert.AreEqual(1, platform.BuildCalls.Count);
            CollectionAssert.AreEqual(new[] { "gen-good" }, platform.LaunchedGenerations);
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    [TestMethod]
    public async Task PendingCrashBeforeReady_RollsBackToConfirmedGenerationAfterBoundedRetries()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-rollback-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 2);
            InstallFakeGeneration(store, "gen-v1");
            store.ConfirmActiveGeneration("gen-v1");

            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-v2-bad" };

            int cleanupCount = 0;
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) =>
            {
                bool ok = genId == "gen-v1";
                return new FakeSystemHandle(
                    pid: ok ? 200 : 199,
                    generationId: genId,
                    becomesReady: ok,
                    onAfterReady: ok ? () => controller!.RequestShutdown(RebootCommand.PowerOff) : null,
                    onStop: () =>
                    {
                        cleanupCount++;
                        if (!ok) throw new TimeoutException("stage 2 did not drain");
                    });
            };

            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost melody.max_attempts=2"),
                store,
                platform,
                new StringReader(string.Empty),
                new StringWriter(),
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync();

            // gen-v2-bad tried twice (max_attempts=2), then rolled back cleanly to gen-v1!
            CollectionAssert.AreEqual(new[] { "gen-v2-bad", "gen-v2-bad", "gen-v1" }, platform.LaunchedGenerations);
            Assert.AreEqual(3, cleanupCount, "Every launched generation must clean up its cgroup on stop/crash.");

            BootRecord finalRecord = store.LoadBootRecord(out _);
            Assert.AreEqual("gen-v1", finalRecord.ConfirmedGenerationId);
            Assert.IsNull(finalRecord.PendingGenerationId);
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    [TestMethod]
    public async Task RecoveryConsole_StatusLogsRebuildAndRebootCommands()
    {
        using var logs = new TestLog();
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-recovery-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 1);
            var platform = new FakeBootstrapPlatform(store)
            {
                SourceIdentity = "gen-fixed",
                FailBuild = true, // First boot build fails -> no predecessor -> enters recovery!
            };

            // Script serial recovery commands: status -> logs -> rebuild (now succeeds!) -> Stage 2 starts & triggers shutdown!
            // Also test a second run with explicit `reboot` command.
            int buildAttempt = 0;
            platform.CustomBuildHandler = (genId, _) =>
            {
                buildAttempt++;
                if (buildAttempt == 1)
                {
                    return Task.FromResult(new BuildWorkerResult(false, genId, null, 10, "compile error CS1002"));
                }

                InstallFakeGeneration(store, genId);
                return Task.FromResult(new BuildWorkerResult(true, genId, store.GetGenerationDirectory(genId), 20, "build ok"));
            };

            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) => new FakeSystemHandle(
                pid: 300,
                generationId: genId,
                becomesReady: true,
                onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));

            var output = new StringWriter();
            var input = new StringReader("status\nlogs\nrebuild\n");
            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost"),
                store,
                platform,
                input,
                output,
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync();

            string consoleText = output.ToString();
            StringAssert.Contains(consoleText, "MELODY OS STAGE 1 RECOVERY CONSOLE");
            StringAssert.Contains(consoleText, "Confirmed generation: (none)");
            StringAssert.Contains(consoleText, "compile error CS1002");
            StringAssert.Contains(consoleText, "Rebuild succeeded; returning to supervision loop.");
            CollectionAssert.AreEqual(new[] { "gen-fixed" }, platform.LaunchedGenerations);

            // Second test: recovery console `reboot` command triggers clean RebootCommand.Restart.
            string emptyBin = Path.Combine(tempBin, "empty-bin");
            Directory.CreateDirectory(emptyBin);
            var emptyStore = new GenerationStore(emptyBin, defaultMaxAttempts: 1);
            var rebootPlatform = new FakeBootstrapPlatform(emptyStore) { SourceIdentity = null };
            var rebootOut = new StringWriter();
            var rebootController = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost"),
                emptyStore,
                rebootPlatform,
                new StringReader("help\nreboot\n"),
                rebootOut);

            await rebootController.RunAsync();
            Assert.IsTrue(rebootPlatform.SyncedFilesystems);
            Assert.AreEqual(RebootCommand.Restart, rebootPlatform.ExecutedReboot);
            StringAssert.Contains(rebootOut.ToString(), "Available commands:");
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    private static void InstallFakeGeneration(GenerationStore store, string genId)
    {
        string stage = Path.Combine(store.RootDirectory, ".fake-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, "XenoAtom.Melody.System.dll"), "fake-system-assembly-" + genId);
        File.WriteAllText(Path.Combine(stage, "XenoAtom.Melody.System.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(stage, "XenoAtom.Melody.System.deps.json"), "{}");
        store.StageAndInstallGeneration(genId, stage, [
            "XenoAtom.Melody.System.dll",
            "XenoAtom.Melody.System.runtimeconfig.json",
            "XenoAtom.Melody.System.deps.json",
        ]);
    }

    private sealed class FakeBootstrapPlatform : IBootstrapPlatform
    {
        private readonly GenerationStore _store;

        public FakeBootstrapPlatform(GenerationStore store)
        {
            _store = store;
        }

        public string? SourceIdentity { get; set; }
        public bool FailBuild { get; set; }
        public bool MountSucceeded { get; set; } = true;
        public int PendingOrphansToReap { get; set; }
        public int PendingHotplugEvents { get; set; }
        public int HotplugPollCalls { get; private set; }
        public bool SyncedFilesystems { get; private set; }
        public RebootCommand? ExecutedReboot { get; private set; }
        public List<string> BuildCalls { get; } = [];
        public List<string> LaunchedGenerations { get; } = [];
        public Func<string, CancellationToken, Task<BuildWorkerResult>>? CustomBuildHandler { get; set; }
        public Func<string, string, ISystemProcessHandle>? OnLaunchSystem { get; set; }

        public Func<IReadOnlyList<MountStepResult>>? OnEarlyMounts { get; set; }
        public Action? OnColdplug { get; set; }

        public EarlySystemInitReport InitializeEarlySystem(BootConfig config) => new()
        {
            Mounts = OnEarlyMounts?.Invoke() ?? [],
            KernelFeatures = new KernelFeatures
            {
                KernelRelease = "6.12.21-melody-test",
                PageSize = 4096,
                LandlockAbiVersion = ComponentSupervisor.RequiredLandlockAbi,
                SeccompSupported = true,
                OpenAt2Supported = true,
                PidFdSupported = true,
                PidFdAutoKillSupported = true,
                OpenTreeNamespaceSupported = true,
            },
            ClockPlausible = true,
            ObservedUtcTime = DateTimeOffset.UtcNow,
            EntropyReady = true,
            LoopbackUp = true,
        };

        public DeviceManagerReport InitializeDeviceManager(string moduleListPath)
        {
            OnColdplug?.Invoke();
            return new(ColdplugWaves: 1, ModaliasScanned: 0, ModulesLoaded: 0, ModulesFailed: 0, NodesConfigured: 0, SymlinksEnsured: 0, UeventSubscribed: true, Warnings: []);
        }

        public int PollHotplugEvents()
        {
            HotplugPollCalls++;
            int n = PendingHotplugEvents;
            PendingHotplugEvents = 0;
            return n;
        }

        public IReadOnlyList<KernelCrash> PreviousCrashes { get; set; } = [];
        public int ConfirmedBoots { get; private set; }

        public void ConfirmBoot()
        {
            ConfirmedBoots++;
            PreviousCrashes = [];
        }

        public Func<bool>? OnEnterSystemRoot { get; set; }
        public Func<bool>? OnMountPersistentStorage { get; set; }
        public Action? OnCopyKernelLog { get; set; }

        public void CopyKernelLog() => OnCopyKernelLog?.Invoke();

        public Action? OnInstall { get; set; }

        public Task<(bool Succeeded, string Message)> InstallToDiskAsync(string targetDiskPath, bool allowOverwrite, CancellationToken cancellationToken)
        {
            OnInstall?.Invoke();
            return Task.FromResult((OnInstall is not null, "install"));
        }

        public bool EnterSystemRoot(BootConfig config) => OnEnterSystemRoot?.Invoke() ?? true;

        public bool MountPersistentStorage(BootConfig config) => OnMountPersistentStorage?.Invoke() ?? MountSucceeded;

        public string? ComputeSourceIdentity(BootConfig config) => SourceIdentity;

        public Task<BuildWorkerResult> RunBuildAsync(string generationId, CancellationToken cancellationToken)
        {
            BuildCalls.Add(generationId);
            if (CustomBuildHandler is not null)
            {
                return CustomBuildHandler(generationId, cancellationToken);
            }

            if (FailBuild)
            {
                return Task.FromResult(new BuildWorkerResult(false, generationId, null, 15, "simulated build failure"));
            }

            InstallFakeGeneration(_store, generationId);
            return Task.FromResult(new BuildWorkerResult(true, generationId, _store.GetGenerationDirectory(generationId), 25, "ok"));
        }

        public ISystemProcessHandle LaunchSystem(string generationId, string generationDirectory, BootConfig config)
        {
            LaunchedGenerations.Add(generationId);
            return OnLaunchSystem?.Invoke(generationId, generationDirectory)
                ?? new FakeSystemHandle(99, generationId, becomesReady: true);
        }

        public int ReapOrphanedChildren()
        {
            int n = PendingOrphansToReap;
            PendingOrphansToReap = 0;
            return n;
        }

        public void SyncFilesystems() => SyncedFilesystems = true;

        public void ExecuteReboot(RebootCommand command) => ExecutedReboot = command;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stage2RebuildExitCode75_TriggersRebuildWithoutCrashRollback(bool cleanupFails)
    {
        string root = Path.Combine(Path.GetTempPath(), $"melody-boot-rebuild75-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = new GenerationStore(root);
            InstallFakeGeneration(store, "gen-v1");
            store.RecordPendingGeneration("gen-v1");
            store.ConfirmActiveGeneration("gen-v1");

            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-v1" };
            int launchCount = 0;

            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) =>
            {
                launchCount++;
                if (launchCount == 1)
                {
                    platform.SourceIdentity = "gen-v2";
                    return new FakeSystemHandle(100, genId, becomesReady: true,
                        onStop: cleanupFails ? () => throw new IOException("cgroup.kill failed") : null,
                        exitAfterReadyCode: BootstrapController.RebuildRequestedExitCode);
                }

                return new FakeSystemHandle(101, genId, becomesReady: true, onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));
            };

            using var logs = new TestLog();
            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=selfhost"),
                store,
                platform,
                new StringReader(""),
                TextWriter.Null,
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(1) });

            int exitCode = await controller.RunAsync();
            Assert.AreEqual(0, exitCode);
            Assert.AreEqual(1, platform.BuildCalls.Count);
            Assert.AreEqual("gen-v2", platform.BuildCalls[0]);
            Assert.AreEqual(2, launchCount);
            Assert.AreEqual(cleanupFails ? 1 : 0, logs.Entries.Count(e => e.Message.Contains("cgroup.kill failed", StringComparison.Ordinal)));

            BootRecord record = store.LoadBootRecord(out bool corrupted);
            Assert.IsFalse(corrupted);
            Assert.AreEqual("gen-v2", record.ConfirmedGenerationId);
            Assert.AreEqual("gen-v1", record.PreviousGenerationId);
            Assert.IsNull(record.LastFailureReason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task StandardMode_BootsPrebuiltGenerationDirectlyWithoutCallingBuild()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-std-").FullName;
        try
        {
            var store = new GenerationStore(tempBin);
            InstallFakeGeneration(store, "gen-prebuilt");
            store.ConfirmActiveGeneration("gen-prebuilt");

            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-different-source" };
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) => new FakeSystemHandle(
                pid: 77,
                generationId: genId,
                becomesReady: true,
                onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));

            controller = new BootstrapController(
                BootConfig.Parse("console=ttyS0 rdinit=/init"),
                store,
                platform,
                new StringReader(string.Empty),
                TextWriter.Null,
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            int exitCode = await controller.RunAsync();
            Assert.AreEqual(0, exitCode);
            Assert.AreEqual(0, platform.BuildCalls.Count, "Default Standard mode must boot prebuilt OS assemblies without compiling.");
            CollectionAssert.AreEqual(new[] { "gen-prebuilt" }, platform.LaunchedGenerations);
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    [TestMethod]
    public async Task PersistentUpgrade_AndRollback_PreservesPriorImmutableSharedFrameworkAndManifestIntegrity()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-c1-upgrade-").FullName;
        try
        {
            string persistentBin = Path.Combine(tempRoot, "melody", "bin");
            string persistentShared = Path.Combine(tempRoot, "melody", "shared");
            string bootAShared = Path.Combine(tempRoot, "bootA-runtime-shared");
            string bootBShared = Path.Combine(tempRoot, "bootB-runtime-shared");
            Directory.CreateDirectory(persistentBin);
            Directory.CreateDirectory(persistentShared);

            // Boot A: immutable framework 0.1.0-g11111111 + confirmed generation gen-a with SHA-256 manifest.
            string fwA = Path.Combine(bootAShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-g11111111");
            Directory.CreateDirectory(fwA);
            byte[] melodyDllA = "melody-v1-bytes"u8.ToArray();
            File.WriteAllBytes(Path.Combine(fwA, "XenoAtom.Melody.dll"), melodyDllA);
            string melodyShaA = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(melodyDllA));

            // Persist Boot A's framework to /melody/shared.
            XenoAtom.Melody.Storage.MelodyInstaller.SyncPersistentSharedFrameworks(persistentShared, bootAShared);
            Assert.IsTrue(File.Exists(Path.Combine(persistentShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-g11111111", "XenoAtom.Melody.dll")));

            // The frameworks are those of this test, and not those that the host may have in /usr/dotnet/shared.
            var storeOfBootA = new GenerationStore(persistentBin, defaultMaxAttempts: 1) { SharedFrameworksRoot = bootAShared };
            string genAStage = Path.Combine(tempRoot, "stage-a");
            CreateVerifiedGenerationTree(genAStage, "gen-a", "0.1.0-g11111111", "XenoAtom.Melody.dll", melodyShaA);
            storeOfBootA.StageAndInstallGeneration("gen-a", genAStage, [
                "XenoAtom.Melody.System.dll",
                "XenoAtom.Melody.System.runtimeconfig.json",
                "XenoAtom.Melody.System.deps.json",
            ]);
            storeOfBootA.ConfirmActiveGeneration("gen-a");

            // Boot B: newer image ships 0.1.0-g22222222 + gen-b. Sync mirrors 0.1.0-g22222222 to /melody/shared
            // AND exposes 0.1.0-g11111111 back into Boot B's runtime shared root!
            string fwB = Path.Combine(bootBShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-g22222222");
            Directory.CreateDirectory(fwB);
            byte[] melodyDllB = "melody-v2-bytes"u8.ToArray();
            File.WriteAllBytes(Path.Combine(fwB, "XenoAtom.Melody.dll"), melodyDllB);
            string melodyShaB = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(melodyDllB));

            XenoAtom.Melody.Storage.MelodyInstaller.SyncPersistentSharedFrameworks(persistentShared, bootBShared);
            Assert.IsTrue(Directory.Exists(Path.Combine(bootBShared, MelodySharedFrameworkInfo.DefaultFrameworkName, "0.1.0-g11111111")),
                "Previous immutable framework must remain reachable in Boot B runtime shared root for rollback.");

            string genBStage = Path.Combine(tempRoot, "stage-b");
            CreateVerifiedGenerationTree(genBStage, "gen-b", "0.1.0-g22222222", "XenoAtom.Melody.dll", melodyShaB);

            // Stage Boot B as pending upgrade against existing persistent disk.
            var store = new GenerationStore(persistentBin, defaultMaxAttempts: 1) { SharedFrameworksRoot = bootBShared };
            Assert.IsTrue(LinuxBootstrapPlatform.StageBootImageUpgradeIfNewer(store, "gen-b", genBStage));

            // Re-calling with gen-b does not duplicate or overwrite; Boot B fails to become ready -> rollback launches gen-a!
            var platform = new FakeBootstrapPlatform(store);
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, genDir) =>
            {
                if (genId == "gen-b")
                {
                    return new FakeSystemHandle(201, genId, becomesReady: false);
                }

                // Rolled-back gen-a MUST pass full SHA-256 verification against Boot B's shared frameworks root!
                string manifestJson = File.ReadAllText(Path.Combine(genDir, MelodySharedFrameworkInfo.GenerationManifestFileName));
                MelodyGenerationManifest.Parse(manifestJson).VerifyIntegrity(genDir, bootBShared);
                return new FakeSystemHandle(202, genId, becomesReady: true, onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));
            };

            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=standard melody.max_attempts=1"),
                store,
                platform,
                new StringReader(string.Empty),
                TextWriter.Null,
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            int exitCode = await controller.RunAsync();
            Assert.AreEqual(0, exitCode);
            CollectionAssert.AreEqual(new[] { "gen-b", "gen-a" }, platform.LaunchedGenerations);
            Assert.AreEqual("gen-a", store.LoadBootRecord(out _).ConfirmedGenerationId);

            // On a subsequent reboot with the same failed Boot B image, StageBootImageUpgradeIfNewer must NOT re-arm gen-b!
            Assert.IsFalse(LinuxBootstrapPlatform.StageBootImageUpgradeIfNewer(store, "gen-b", genBStage));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task Stage2Exit75_InPrebuiltMode_DoesNotTriggerSourceBuild()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-boot-no-rebuild-").FullName;
        try
        {
            var store = new GenerationStore(tempBin, defaultMaxAttempts: 1);
            InstallFakeGeneration(store, "gen-dev");
            store.ConfirmActiveGeneration("gen-dev");

            var platform = new FakeBootstrapPlatform(store) { SourceIdentity = "gen-other" };
            int launches = 0;
            BootstrapController? controller = null;
            platform.OnLaunchSystem = (genId, _) =>
            {
                launches++;
                if (launches == 1)
                {
                    return new FakeSystemHandle(90, genId, becomesReady: true, exitAfterReadyCode: BootstrapController.RebuildRequestedExitCode);
                }

                return new FakeSystemHandle(91, genId, becomesReady: true, onAfterReady: () => controller!.RequestShutdown(RebootCommand.PowerOff));
            };

            controller = new BootstrapController(
                BootConfig.Parse("melody.mode=dev"),
                store,
                platform,
                new StringReader(string.Empty),
                TextWriter.Null,
                new BootstrapControllerOptions { SupervisionPollInterval = TimeSpan.FromMilliseconds(5) });

            await controller.RunAsync();
            Assert.AreEqual(0, platform.BuildCalls.Count, "Prebuilt Dev mode must never invoke source build on exit 75.");
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    private static void CreateVerifiedGenerationTree(string dir, string genId, string fwVersion, string fwAsmName, string fwAsmSha)
    {
        Directory.CreateDirectory(dir);
        byte[] dll = System.Text.Encoding.UTF8.GetBytes("sys-" + genId);
        byte[] rc = System.Text.Encoding.UTF8.GetBytes($"{{\"runtimeOptions\":{{\"framework\":{{\"name\":\"XenoAtom.Melody.App\",\"version\":\"{fwVersion}\"}}}}}}");
        byte[] deps = "{}"u8.ToArray();
        File.WriteAllBytes(Path.Combine(dir, "XenoAtom.Melody.System.dll"), dll);
        File.WriteAllBytes(Path.Combine(dir, "XenoAtom.Melody.System.runtimeconfig.json"), rc);
        File.WriteAllBytes(Path.Combine(dir, "XenoAtom.Melody.System.deps.json"), deps);

        var manifest = new MelodyGenerationManifest
        {
            GenerationId = genId,
            EntryAssembly = "XenoAtom.Melody.System.dll",
            FrameworkName = MelodySharedFrameworkInfo.DefaultFrameworkName,
            FrameworkVersion = fwVersion,
            Files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["XenoAtom.Melody.System.dll"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(dll)),
                ["XenoAtom.Melody.System.runtimeconfig.json"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rc)),
                ["XenoAtom.Melody.System.deps.json"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(deps)),
            },
            FrameworkAssemblies = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [fwAsmName] = fwAsmSha,
            },
        };
        string json = System.Text.Json.JsonSerializer.Serialize(manifest, MelodyAppManifestJsonContext.Default.MelodyGenerationManifest);
        File.WriteAllText(Path.Combine(dir, MelodySharedFrameworkInfo.GenerationManifestFileName), json);
    }

    [TestMethod]
    public async Task RecoveryConsole_DisksAndInstallCommands_RequireYesConfirmationAndRetryLaunch()
    {
        string tempBin = Directory.CreateTempSubdirectory("melody-recovery-install-").FullName;
        try
        {
            var store = new GenerationStore(tempBin);
            string? installedDevice = null;

            var input = new StringReader("disks\ninstall /dev/vda\nno\ninstall /dev/vda\nYES\n");
            var output = new StringWriter();
            var console = new RecoveryConsole(
                input,
                output,
                statusProvider: () => "status-ok",
                rebuildHandler: _ => Task.FromResult((false, "unused")),
                rollbackHandler: () => (false, "unused"),
                disksProvider: () => "DEVICE  SIZE\n/dev/vda  1024 MiB  Blank\n",
                installHandler: (dev, overwrite, _) =>
                {
                    installedDevice = dev;
                    Assert.IsTrue(overwrite);
                    return Task.FromResult((true, $"Installed Melody OS onto '{dev}'."));
                });

            RecoveryAction action = await console.RunAsync("Simulated disk prompt");
            Assert.AreEqual(RecoveryAction.Installed, action);
            Assert.AreEqual("/dev/vda", installedDevice);

            string text = output.ToString();
            StringAssert.Contains(text, "/dev/vda  1024 MiB  Blank");
            StringAssert.Contains(text, "Installation cancelled.");
            StringAssert.Contains(text, "Installed Melody OS onto '/dev/vda'.");
        }
        finally
        {
            Directory.Delete(tempBin, recursive: true);
        }
    }

    private sealed class FakeSystemHandle : ISystemProcessHandle
    {
        private readonly bool _becomesReady;
        private readonly Action? _onAfterReady;
        private readonly Action? _onStop;
        private readonly int? _exitAfterReadyCode;
        private bool _exited;
        private int _exitCode;
        private readonly Task _readinessGate;
        private int _postReadyPollCount;

        public FakeSystemHandle(int pid, string generationId, bool becomesReady, Action? onAfterReady = null, Action? onStop = null, int? exitAfterReadyCode = null, Task? readinessGate = null)
        {
            _readinessGate = readinessGate ?? Task.CompletedTask;
            Pid = pid;
            GenerationId = generationId;
            _becomesReady = becomesReady;
            _onAfterReady = onAfterReady;
            _onStop = onStop;
            _exitAfterReadyCode = exitAfterReadyCode;
            _exited = !becomesReady;
            _exitCode = _exited ? 1 : 0;
        }

        public int Pid { get; }
        public string GenerationId { get; }

        public async Task<bool> WaitForReadinessAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
        {
            await _readinessGate;
            if (_becomesReady)
            {
                _onAfterReady?.Invoke();
            }

            return _becomesReady;
        }

        public bool TryPollExit(out int exitCode)
        {
            if (_becomesReady && _exitAfterReadyCode is { } code && !_exited)
            {
                _postReadyPollCount++;
                // First poll happens right after WaitForReadinessAsync before ConfirmActiveGeneration;
                // exit with code 75 on the subsequent supervision-loop poll.
                if (_postReadyPollCount >= 2)
                {
                    _exited = true;
                    _exitCode = code;
                }
            }

            exitCode = _exitCode;
            return _exited;
        }

        public void StopAndCleanup()
        {
            _exited = true;
            _onStop?.Invoke();
        }

        public void Dispose()
        {
        }
    }
}
