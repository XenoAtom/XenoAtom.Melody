// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Another System. Each <see cref="DeploymentMachine"/> is one process of System, and they share the folders of the machine.</summary>
[TestClass]
public sealed class DeploymentGenerationTests
{
    private readonly DeploymentFolders _folders = new();

    [TestInitialize]
    public void Initialize() => _folders.AddImageGeneration("image", "0.1.0-g1");

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task NewSystem_GoesOnUntilTheConfirmation()
    {
        int number = await StartNewAsync();
        await using DeploymentMachine system = await StartAsync(_folders, "new", uptime: 20);
        DeploymentState state = await system.UntilAsync(number, "waiting for the PC");
        Assert.AreEqual((DeploymentKind.Generation, "new"), (state.Kind, state.Target));
        Assert.AreEqual(TimeSpan.FromSeconds(14), state.ReadyAfter, "The System from before has asked for it 6 s after the start of the machine.");
        await system.Harness.AdvanceAsync(29.9);
        Assert.IsFalse(system.Deployments.CanBeReady.IsCompleted, "PID 1 must not learn yet that it works.");
        StringAssert.Contains(await ManagerHarness.GetFailureAsync(system.Developer.StartAsync(system.CreateRequest(Clock)), DeployErrorCodes.Busy), $"Deployment {number} of new by the test runs.");
        system.AddMessage("melody.system", "It works.");

        await system.Developer.ConfirmAsync(number);
        state = await system.GetResultAsync(number);
        Assert.AreEqual((DeploymentResult.Done, null, "It works."), (state.Result, state.Error, state.Messages.Single().Text));
        await system.Deployments.CanBeReady.WaitAsync(DeploymentMachine.Timeout);
        await system.Harness.AdvanceAsync(100);
        Assert.IsEmpty(system.Started);
        Assert.AreEqual(number + 1, await system.DeployAsync(Clock));
    }

    [TestMethod]
    public async Task NoConfirmation_BringsThePreviousSystemBack()
    {
        int number = await StartNewAsync();
        await using (DeploymentMachine system = await StartAsync(_folders, "new"))
        {
            await system.UntilAsync(number, "waiting for the PC");
            await system.Harness.AdvanceAsync(30);
            await system.UntilAsync(number, "undoing");
            CollectionAssert.AreEqual(new[] { "image" }, system.Started);
            await ManagerHarness.GetFailureAsync(system.Developer.ConfirmAsync(number), DeployErrorCodes.Undone);
            await system.Harness.AdvanceAsync(100);
            Assert.IsFalse(system.Deployments.CanBeReady.IsCompleted);
        }

        await using DeploymentMachine previous = await StartAsync(_folders, uptime: 100);
        Assert.IsTrue(previous.Deployments.CanBeReady.IsCompleted);
        Assert.AreEqual("The PC has not confirmed within 30 seconds that it still reaches the machine.", (await previous.AssertUndoneAsync(number, "")).Error);
        await ManagerHarness.GetFailureAsync(previous.Developer.ConfirmAsync(number), DeployErrorCodes.Undone);
        Assert.AreEqual(number + 1, await previous.DeployAsync(Clock));
    }

    [TestMethod]
    public async Task RescueMode_KnowsTheResult_AndTakesNothingNew()
    {
        int number = await StartNewAsync();
        await using DeploymentMachine rescue = await StartAsync(_folders, "rescue", uptime: 100, refusal: "Not in the rescue mode.");
        DeploymentState state = await rescue.AssertUndoneAsync(number, "The generation 'new' has crashed, or was not ready in time.");
        StringAssert.Contains(state.Error, "PID 1 has started 'rescue', and not 'image' from before.");
        Assert.IsTrue(rescue.Deployments.CanBeReady.IsCompleted);
        Assert.AreEqual("Not in the rescue mode.", await ManagerHarness.GetFailureAsync(rescue.Developer.StartAsync(rescue.CreateRequest(Clock)), JsonRpc.JsonRpcErrorCodes.WrongState));
        Assert.AreEqual("Not in the rescue mode.", await ManagerHarness.GetFailureAsync(rescue.Developer.UpdateFromDiskAsync("/dev/vdb", null), JsonRpc.JsonRpcErrorCodes.WrongState));
        Assert.AreEqual(0, rescue.RebootCount);
    }

    [TestMethod]
    public async Task UpdateFromADisk_RestartsTheMachine_AndNothingElseChangesMeanwhile()
    {
        await using DeploymentMachine system = await StartAsync(_folders);
        var written = new TaskCompletionSource<DiskUpdate>();
        (string, string?) asked = default;
        system.OnUpdate = (disk, extraArguments, _) =>
        {
            asked = (disk, extraArguments);
            return written.Task;
        };
        Task<DiskUpdate> update = system.Developer.UpdateFromDiskAsync("/dev/vdb", "quiet");
        StringAssert.Contains(await ManagerHarness.GetFailureAsync(system.Developer.StartAsync(system.CreateRequest(Clock)), DeployErrorCodes.Busy), "/dev/vdb");
        await ManagerHarness.GetFailureAsync(system.Developer.UpdateFromDiskAsync("/dev/vdc", null), DeployErrorCodes.Busy);
        Assert.AreEqual(("/dev/vdb", "quiet"), asked);
        Assert.AreEqual(0, system.RebootCount);

        var expected = new DiskUpdate("B", "2.0.0", "next");
        written.SetResult(expected);
        Assert.AreEqual(expected, await update.WaitAsync(DeploymentMachine.Timeout));
        Assert.AreEqual(1, system.RebootCount);
    }

    [TestMethod]
    public async Task UpdateFromADisk_ThatFails_ChangesNothing()
    {
        await using DeploymentMachine system = await StartAsync(_folders);
        system.OnUpdate = static (disk, _, _) => throw new JsonRpc.JsonRpcException(JsonRpc.JsonRpcErrorCodes.WrongState, $"There is no disk {disk}.");
        Assert.AreEqual("There is no disk /dev/vdb.", await ManagerHarness.GetFailureAsync(system.Developer.UpdateFromDiskAsync("/dev/vdb", null), JsonRpc.JsonRpcErrorCodes.WrongState));
        await ManagerHarness.GetFailureAsync(system.Developer.UpdateFromDiskAsync(" ", null), JsonRpc.JsonRpcErrorCodes.InvalidParams);
        Assert.AreEqual(0, system.RebootCount);
        await system.DeployAsync(Clock);
    }

    [TestMethod]
    public async Task SystemThatEnds_IsTriedAgain_AndCanGoBackAgain()
    {
        // PID 1 starts a new generation several times. Nothing is confirmed in between.
        int number = await StartNewAsync();
        await using (DeploymentMachine system = await StartAsync(_folders, "new")) await system.UntilAsync(number, "waiting for the PC");
        await using (DeploymentMachine system = await StartAsync(_folders, "new", uptime: 10))
        {
            await system.UntilAsync(number, "waiting for the PC");
            await system.Harness.AdvanceAsync(30);
            await system.UntilAsync(number, "undoing");
        }

        // It has ended before PID 1 read the message.
        await using (DeploymentMachine system = await StartAsync(_folders, "new", uptime: 50))
        {
            await system.UntilAsync(number, "undoing");
            CollectionAssert.AreEqual(new[] { "image" }, system.Started);
            Assert.IsFalse(system.Deployments.CanBeReady.IsCompleted);
        }
        await using DeploymentMachine previous = await StartAsync(_folders, uptime: 60);
        await previous.AssertUndoneAsync(number, "The PC has not confirmed");
    }

    [TestMethod]
    public async Task SystemThatCrashes_IsUndoneByThePreviousOne()
    {
        int number = await StartNewAsync();
        await using DeploymentMachine previous = await StartAsync(_folders, uptime: 30, prepare: null);
        Assert.IsTrue(previous.Deployments.CanBeReady.IsCompleted);
        Assert.AreEqual("The generation 'new' has crashed, or was not ready in time.", (await previous.AssertUndoneAsync(number, "")).Error);

        // It knows it for the rest of the boot.
        await using DeploymentMachine later = await StartAsync(_folders, "third", uptime: 40);
        await later.AssertUndoneAsync(number, "has crashed");
    }

    [TestMethod]
    public async Task AnotherGenerationThanBefore_IsInTheError()
    {
        int number = await StartNewAsync();
        await using DeploymentMachine system = await StartAsync(_folders, "third");
        system.OnCrashReport = static component => Task.FromResult<string?>(component);
        await system.AssertUndoneAsync(number, "PID 1 has started 'third', and not 'image' from before.");
    }

    [TestMethod]
    public async Task RequiredServiceThatFails_GivesTheReason_BeforeSystemEnds()
    {
        int number = await StartNewAsync();
        await using (DeploymentMachine system = await StartAsync(_folders, "new", static process => process.OnStart = process.Id != Network ? process.OnStart : () =>
        {
            process.End(exitCode: 1);
            return FakeProcess.Fail("no cable");
        }))
        {
            string? recorded = null;
            system.Harness.Manager.Changed += () =>
            {
                if (system.Harness.Manager.GetTargetStatus().FailedService is not null) recorded ??= DeploymentRecord.Read(_folders.Run, default).Generation!.Error;
            };
            await system.Harness.AdvanceAsync(20);
            StringAssert.Contains(recorded, "Its target needs melody.network, which does not start:", "Whoever else sees the failure ends System at once.");
            CollectionAssert.AreEqual(new[] { "image" }, system.Started);
        }
        await using DeploymentMachine previous = await StartAsync(_folders);
        await previous.AssertUndoneAsync(number, "no cable");
    }

    [TestMethod]
    public async Task RequiredServiceThatIsNeverReady_HasALimit()
    {
        await StartNewAsync();
        await using DeploymentMachine system = await StartAsync(_folders, "new", static process => process.OnStart = process.Id == Network ? FakeProcess.Never : process.OnStart);
        await system.Harness.AdvanceAsync(29);
        Assert.IsEmpty(system.Started);
        await system.Harness.AdvanceAsync(1);
        CollectionAssert.AreEqual(new[] { "image" }, system.Started);
    }

    [TestMethod]
    public async Task ConfirmedSystem_StaysConfirmedAfterACrash()
    {
        int number = await StartNewAsync();
        await using (DeploymentMachine system = await StartAsync(_folders, "new"))
        {
            await system.UntilAsync(number, "waiting for the PC");
            await system.Developer.ConfirmAsync(number);
            await system.GetResultAsync(number);
        }
        await using DeploymentMachine again = await StartAsync(_folders, "new", uptime: 60);
        Assert.IsTrue(again.Deployments.CanBeReady.IsCompleted);
        Assert.AreEqual(DeploymentResult.Done, (await again.GetResultAsync(number)).Result);
        await again.Developer.ConfirmAsync(number);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InitThatDoesNotStartIt_LeavesTheOldSystem(bool isRefused)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        if (isRefused) machine.OnStartGeneration = static () => Task.FromException(new IOException("PID 1 does not read."));
        int number = await machine.Developer.StartAsync(_folders.CreateGeneration("new", "0.1.0-g2"));
        if (!isRefused)
        {
            await machine.UntilAsync(number, "starting");
            await machine.Harness.AdvanceAsync(60);
        }
        await machine.AssertUndoneAsync(number, isRefused ? "PID 1 does not read." : "PID 1 has not ended this System within 60 seconds");
        await machine.DeployAsync(Clock);
    }

    [TestMethod]
    public async Task WrongGeneration_IsRefusedBeforePid1IsAsked()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        StringAssert.Contains(await ManagerHarness.GetFailureAsync(machine.Developer.StartAsync(_folders.CreateGeneration("image", "0.1.0-g1")), JsonRpc.JsonRpcErrorCodes.WrongState), "runs already");
        int number = await machine.Developer.StartAsync(_folders.CreateGeneration("new", "0.1.0-g2", change: static manifest => manifest.Files["b.dll"] = new string('0', 64)));
        Assert.AreEqual("checking", (await machine.AssertUndoneAsync(number, "'b.dll'")).Step);
        Assert.IsEmpty(machine.Started);
        await using DeploymentMachine again = await StartAsync(_folders);
        Assert.IsEmpty(await again.Developer.ListAsync());
        Assert.AreEqual(number + 1, await again.DeployAsync(Clock), "A number is never used twice.");
    }

    [TestMethod]
    [DataRow("{\"format\":1}", false)]
    [DataRow("{\"format\":1,\"development\":false}", false)]
    [DataRow("[]", false)]
    [DataRow("{", false)]
    [DataRow("{\"format\":2,\"development\":true,\"unknown\":1}", true)]
    public async Task GenerationWithoutTheAccessOfThePc_IsRefused(string plan, bool isForDevelopment)
    {
        // It would have nobody who asks the PC, and so it would stay for ever.
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.Developer.StartAsync(_folders.CreateGeneration("new", "0.1.0-g2", plan: plan));
        if (isForDevelopment)
        {
            await machine.UntilAsync(number, "starting");
            CollectionAssert.AreEqual(new[] { "new" }, machine.Started, "Only the new System has to know the rest of the file.");
            return;
        }
        await machine.AssertUndoneAsync(number, "[assembly: DevelopmentImage]");
        Assert.IsEmpty(machine.Started);
        Assert.IsFalse(Directory.Exists($"{_folders.Melody}/bin/gen-new"));
    }

    [TestMethod]
    public async Task RecordThatCannotBeWritten_KeepsTheOldSystem()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);

        // A folder in the place of the file.
        Directory.CreateDirectory(_folders.Record + ".tmp");
        await machine.DeployAsync(Clock);
        int number = await machine.Developer.StartAsync(_folders.CreateGeneration("new", "0.1.0-g2"));
        await machine.GetResultAsync(number);
        Assert.IsEmpty(machine.Started, "The new System could not go on with the deployment.");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("{\"format\":2,\"lastNumber\":1}")]
    [DataRow("{\"format\":1,\"lastNumber\":-1}")]
    [DataRow("{\"format\":1,\"lastNumber\":1,\"generation\":{}}")]
    [DataRow("{\"format\":1,\"lastNumber\":1,\"generation\":{\"number\":2,\"owner\":\"a\",\"id\":\"b\",\"previous\":\"c\",\"since\":\"00:00:01\",\"stage\":\"Trial\",\"error\":null}}")]
    [DataRow("{\"format\":1,\"lastNumber\":1,\"generation\":{\"number\":1,\"owner\":\"a\",\"id\":null,\"previous\":\"c\",\"since\":\"00:00:01\",\"stage\":\"Trial\",\"error\":null}}")]
    [DataRow("{\"format\":1,\"lastNumber\":1,\"generation\":{\"number\":1,\"owner\":\"a\",\"id\":\"b\",\"previous\":\"c\",\"since\":\"00:00:01\",\"stage\":\"Other\",\"error\":null}}")]
    public async Task DamagedRecord_KeepsNoSystemFromStarting(string content)
    {
        Directory.CreateDirectory(_folders.Run);
        File.WriteAllText(_folders.Record, content);
        await using DeploymentMachine machine = await StartAsync(_folders, uptime: 100);
        Assert.IsTrue(machine.Deployments.CanBeReady.IsCompleted);
        Assert.IsEmpty(await machine.Developer.ListAsync());
        Assert.AreEqual(1001, await machine.DeployAsync(Clock), "A number that no deployment of this boot can have.");
    }

    [TestMethod]
    public async Task NewSystemThatCannotReadTheRecord_GoesBack()
    {
        // It has another format there, for example. So it does not know that the PC has to confirm it.
        int number = await StartNewAsync();
        string record = File.ReadAllText(_folders.Record);
        File.WriteAllText(_folders.Record, record.Replace("\"format\": 1", "\"format\": 2"));
        Assert.IsTrue(_folders.OpenGenerations().TryStartNext("new"));
        await using (DeploymentMachine system = await StartAsync(_folders, "new"))
        {
            CollectionAssert.AreEqual(new[] { "image" }, system.Started);
            await system.Harness.AdvanceAsync(100);
            Assert.IsFalse(system.Deployments.CanBeReady.IsCompleted, "PID 1 must not learn that it works.");
        }

        // The previous System can read it.
        File.WriteAllText(_folders.Record, record);
        await using DeploymentMachine previous = await StartAsync(_folders, uptime: 100);
        await previous.AssertUndoneAsync(number, "has crashed, or was not ready in time");

        // Once it is confirmed, it needs nobody any more.
        _folders.OpenGenerations().ConfirmActiveGeneration("new");
        File.WriteAllText(_folders.Record, "");
        await using DeploymentMachine confirmed = await StartAsync(_folders, "new", uptime: 200);
        Assert.IsTrue(confirmed.Deployments.CanBeReady.IsCompleted);
        Assert.IsEmpty(confirmed.Started);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NewSystemWithoutItsRecord_GoesBack(bool hasEarlierOne)
    {
        // No deployment has started it, so no PC would confirm it.
        await StartNewAsync();
        Assert.IsTrue(_folders.OpenGenerations().TryStartNext("new"));
        if (hasEarlierOne) WriteRecord("earlier", "image", GenerationStage.Done);
        else File.Delete(_folders.Record);
        await using (DeploymentMachine system = await StartAsync(_folders, "new", uptime: 20))
        {
            CollectionAssert.AreEqual(new[] { "image" }, system.Started);
            await system.Harness.AdvanceAsync(100);
            Assert.IsFalse(system.Deployments.CanBeReady.IsCompleted, "PID 1 must not learn that it works.");
        }

        // A PC has confirmed it before another one, so somebody can go back to it.
        _folders.OpenGenerations().ConfirmActiveGeneration("new");
        _folders.OpenGenerations().ConfirmActiveGeneration("image");
        Assert.IsTrue(_folders.OpenGenerations().TryStartNext("new"));
        await using DeploymentMachine previous = await StartAsync(_folders, "new", uptime: 200);
        Assert.IsTrue(previous.Deployments.CanBeReady.IsCompleted);
        Assert.IsEmpty(previous.Started);
    }

    [TestMethod]
    public async Task PreviousSystemThatDoesNotStartEither_LeavesTheNewOne()
    {
        int number = await StartNewAsync();
        await using (DeploymentMachine system = await StartAsync(_folders, "new"))
        {
            await system.UntilAsync(number, "waiting for the PC");
            await system.Harness.AdvanceAsync(30);
            await system.UntilAsync(number, "undoing");
        }

        // PID 1 has tried the previous one several times, and has then gone back to the only one that starts. To ask for the previous one again would never end.
        _folders.OpenGenerations().ConfirmActiveGeneration("new");
        await using DeploymentMachine again = await StartAsync(_folders, "new", uptime: 100);
        DeploymentState state = await again.AssertUndoneAsync(number, "The PC has not confirmed");
        StringAssert.Contains(state.Error, "PID 1 has started 'new', and not 'image' from before.");
        Assert.IsEmpty(again.Started);
        Assert.IsTrue(again.Deployments.CanBeReady.IsCompleted);
        Assert.AreEqual(number + 1, await again.DeployAsync(Clock));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RescueMode_LeavesItselfForNoGeneration(bool isGoingBack)
    {
        // The generation of the image was deployed, and has not worked. The rescue mode runs it too.
        WriteRecord("image", "before", isGoingBack ? GenerationStage.GoingBack : GenerationStage.Trial);
        await using DeploymentMachine rescue = await StartAsync(_folders, uptime: 100, refusal: "Not in the rescue mode.");
        await rescue.AssertUndoneAsync(1, "PID 1 has started 'image', and not 'before' from before.");
        await rescue.Harness.AdvanceAsync(100);
        Assert.IsEmpty(rescue.Started);
        Assert.IsTrue(rescue.Deployments.CanBeReady.IsCompleted);
    }

    private void WriteRecord(string id, string previous, GenerationStage stage) =>
        new DeploymentRecord { LastNumber = 1, Generation = new RecordedGeneration(1, "the test", id, previous, TimeSpan.FromSeconds(1), stage, null) }.Write(_folders.Run);

    /// <summary>Deploys the generation <c>new</c>, and ends the System that has done it.</summary>
    private async Task<int> StartNewAsync()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.IsTrue(machine.Deployments.CanBeReady.IsCompleted);
        await machine.DeployAsync(Clock);
        int number = await machine.Developer.StartAsync(_folders.CreateGeneration("new", "0.1.0-g2"));
        await machine.UntilAsync(number, "starting");
        CollectionAssert.AreEqual(new[] { "new" }, machine.Started);
        Assert.IsTrue(Directory.Exists($"{_folders.Melody}/bin/gen-new"));
        return number;
    }
}
