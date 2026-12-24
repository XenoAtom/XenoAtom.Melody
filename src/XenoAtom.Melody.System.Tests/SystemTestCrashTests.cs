// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemTestCrashTests
{
    [TestMethod]
    [DataRow("melody.test_crash=system-ready", true)]
    [DataRow("melody.test_crash=system-ready,dev-1", true)]
    [DataRow("melody.test_crash=system-ready,dev-2", false)]
    [DataRow("melody.test_crash=system-start", false)]
    [DataRow("melody.test_crash=managed", false)]
    [DataRow("quiet", false)]
    public void OnlyTheNamedGenerationCrashes(string commandLine, bool expected)
    {
        Assert.AreEqual(expected, SystemTestCrash.IsAsked(BootConfig.Parse(commandLine), "system-ready", "dev-1"));
    }

    [TestMethod]
    [DataRow("melody.test_crash=services,dev-2")]
    [DataRow("melody.test_crash=kernel,dev-2")]
    [DataRow("melody.test_crash=system-freeze,dev-2")]
    [DataRow("melody.test_crash=system-start")]
    [DataRow("quiet")]
    public async Task TheLogServiceIsOnlyKilledWhenAsked(string commandLine)
    {
        // The other generation never becomes ready here, so a wait for it would not end.
        await SystemTestCrash.CrashWhenReadyAsync(BootConfig.Parse(commandLine), "dev-1", static () => false, static () => Assert.Fail("Nobody asked."), static () => Assert.Fail("Nobody asked."), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public void TheRescueModeStartsWhenOnlyTheNormalSystemCrashes() =>
        SystemTestCrash.CrashAtStart(BootConfig.Parse("melody.test_crash=system-start-normal"), "dev-1", isNormal: false); // The process of the tests is still there.

    [TestMethod]
    [DataRow("melody.test_crash=system-hang", true)]
    [DataRow("melody.test_crash=system-hang,dev-1", true)]
    [DataRow("melody.test_crash=system-hang,dev-2", false)]
    [DataRow("melody.test_crash=system-start", false)]
    public void OnlyAHangKeepsTheGenerationFromBeingReady(string commandLine, bool isHanging) =>
        Assert.AreEqual(isHanging, SystemTestCrash.NeverGetsReady(BootConfig.Parse(commandLine), "dev-1"));

    [TestMethod]
    public async Task AFileIsASignalOnlyWhenAsked()
    {
        string directory = Directory.CreateTempSubdirectory("melody-signals-").FullName;
        using var stop = new CancellationTokenSource();
        var signals = new List<string>();
        try
        {
            foreach (string name in (string[])["melody.time.kill", "melody.network.stop", "melody.input.usage", "file"]) File.WriteAllText(Path.Combine(directory, name), "");
            await SystemTestCrash.SendSignalsAsync(BootConfig.Parse("melody.test_crash=services"), "dev-1", directory, static (_, _) => Assert.Fail("Nobody asked."), static _ => Assert.Fail("Nobody asked."), CancellationToken.None);

            var all = new TaskCompletionSource();
            Task sending = SystemTestCrash.SendSignalsAsync(BootConfig.Parse("melody.test_crash=service-signals"), "dev-1", directory, (service, signal) => Add($"{signal} {service}"), service => Add($"usage {service}"), stop.Token);
            await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
            all = new TaskCompletionSource();
            File.WriteAllText(Path.Combine(directory, "melody.log.kill"), "");
            await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stop.CancelAsync();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
            CollectionAssert.AreEquivalent(new[] { "9 melody.time", "19 melody.network", "usage melody.input", "9 melody.log" }, signals);
            CollectionAssert.AreEqual(new[] { "file" }, Directory.GetFiles(directory).Select(Path.GetFileName).ToArray());

            void Add(string signal)
            {
                signals.Add(signal);
                if (signals.Count >= 3) all.SetResult();
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void AProcessHasItsOwnMemoryAndAPartOfTheSharedOne()
    {
        const string Memory = "00400000-7ffc9f3fe000 ---p 00000000 00:00 0    [rollup]\nRss:              9000 kB\nPss:              3072 kB\nPss_Dirty:        1200 kB\n" +
            "Shared_Clean:     7000 kB\nPrivate_Clean:     512 kB\nPrivate_Dirty:    1536 kB\n";
        ProcessUsage usage = ProcessUsage.Parse(TimeSpan.FromMilliseconds(1230), Memory);
        Assert.AreEqual(new ProcessUsage(TimeSpan.FromMilliseconds(1230), 2 << 20, 3 << 20), usage);
        Assert.AreEqual("1230 ms of processor time, 2.0 MiB of private memory, 3.0 MiB with its part of the shared memory", usage.ToString());
        Assert.EndsWith("of the shared memory, and at most 4.5 MiB in its group", (usage with { GroupPeakBytes = 9 << 19 }).ToString());

        if (OperatingSystem.IsLinux()) Assert.IsGreaterThan(1 << 20, ProcessUsage.Read(Environment.ProcessId).PrivateBytes);
    }

    [TestMethod]
    public async Task AnUpdateStopsAfterTheStepThatIsAsked()
    {
        using var stop = new CancellationTokenSource();
        BootConfig config = BootConfig.Parse("melody.test_crash=update-3");
        Assert.IsTrue(SystemTestCrash.StopUpdateAsync(config, "dev-1", step: 2, stop.Token).IsCompletedSuccessfully);
        Task stopped = SystemTestCrash.StopUpdateAsync(config, "dev-1", step: 3, stop.Token);
        Assert.IsFalse(stopped.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => stopped);
    }

    [TestMethod]
    [DataRow("melody.test_crash=package-stored", "stored")]
    [DataRow("melody.test_crash=package-named,dev-1", "named")]
    [DataRow("melody.test_crash=package-named,dev-2", null)]
    [DataRow("melody.test_crash=update-3", null)]
    [DataRow("quiet", null)]
    public void AChangeOfThePackagesStopsAfterTheStepThatIsAsked(string commandLine, string? step) =>
        Assert.AreEqual(step, SystemTestCrash.FindPackageStep(BootConfig.Parse(commandLine), "dev-1"));

    [TestMethod]
    public void OnlyTheFirstProcessOfABootCrashes()
    {
        string marker = Path.Combine(Path.GetTempPath(), $"melody-test-crash-{Guid.NewGuid():N}");
        try
        {
            Assert.IsTrue(SystemTestCrash.TryClaim(marker));
            Assert.IsFalse(SystemTestCrash.TryClaim(marker));
        }
        finally { File.Delete(marker); }
    }
}
