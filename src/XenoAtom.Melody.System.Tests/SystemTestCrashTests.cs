// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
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
    public async Task AHangEndsWhenPid1StopsTheProcess()
    {
        using var stop = new CancellationTokenSource();
        Assert.IsTrue(SystemTestCrash.HangAtStartAsync(BootConfig.Parse("melody.test_crash=system-start"), "dev-1", stop.Token).IsCompletedSuccessfully);
        Task hang = SystemTestCrash.HangAtStartAsync(BootConfig.Parse("melody.test_crash=system-hang"), "dev-1", stop.Token);
        Assert.IsFalse(hang.IsCompleted);
        await stop.CancelAsync();
        await hang.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestMethod]
    public async Task AFileIsASignalOnlyWhenAsked()
    {
        string directory = Directory.CreateTempSubdirectory("melody-signals-").FullName;
        using var stop = new CancellationTokenSource();
        var signals = new List<string>();
        try
        {
            foreach (string name in (string[])["melody.time.kill", "melody.network.stop", "file"]) File.WriteAllText(Path.Combine(directory, name), "");
            await SystemTestCrash.SendSignalsAsync(BootConfig.Parse("melody.test_crash=services"), "dev-1", directory, static (_, _) => Assert.Fail("Nobody asked."), CancellationToken.None);

            var all = new TaskCompletionSource();
            Task sending = SystemTestCrash.SendSignalsAsync(BootConfig.Parse("melody.test_crash=service-signals"), "dev-1", directory, (service, signal) =>
            {
                signals.Add($"{signal} {service}");
                if (signals.Count == 2) all.SetResult();
            }, stop.Token);
            await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stop.CancelAsync();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
            CollectionAssert.AreEquivalent(new[] { "9 melody.time", "19 melody.network" }, signals);
            CollectionAssert.AreEqual(new[] { "file" }, Directory.GetFiles(directory).Select(Path.GetFileName).ToArray());
        }
        finally { Directory.Delete(directory, recursive: true); }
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
    public async Task ASystemWithoutBootLoaderHasNoOtherCopyToUpdate()
    {
        var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => SystemUpdate.RunAsync(BootConfig.Parse("quiet"), "dev-1", "/dev/vdb", extraArguments: null, CancellationToken.None));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, failure.Code);
        Assert.Contains("no other copy", failure.Message);
    }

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
