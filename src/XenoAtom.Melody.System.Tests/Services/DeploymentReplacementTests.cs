// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What <c>dotnet watch</c> needs: the next version replaces the last one at once, and the installed one comes back when no other version comes.</summary>
[TestClass]
public sealed class DeploymentReplacementTests
{
    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task NextVersion_EndsTheWatching()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int first = await machine.DeployAsync(Clock, "watching");
        int second = await machine.DeployAsync(Clock, "watching", static manifest => manifest with { Version = "3.0.0" });
        Assert.AreEqual(first + 1, second);

        // The clock has not moved.
        DeploymentState state = await machine.GetResultAsync(first);
        Assert.AreEqual((DeploymentResult.Done, null), (state.Result, state.Error));

        // When the next one fails, the one before is back, and not the one of the image.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
        await machine.AssertUndoneAsync(second, "It was ready, and then failed");
        Assert.AreEqual("2.0.0", await GetVersionAsync(machine));
    }

    [TestMethod]
    [DataRow("another service")]
    [DataRow("another owner")]
    [DataRow("a mistake")]
    [DataRow("not ready")]
    public async Task OtherRequest_DoesNotEndTheWatching(string difference)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        if (difference == "not ready") machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        int number = await machine.DeployAsync(Clock, difference == "not ready" ? "starting" : "watching");
        DeploymentRequest request = machine.CreateRequest(Clock);
        request = difference switch
        {
            "another service" => machine.CreateRequest(LogId),
            "another owner" => request with { Owner = "somebody else" },
            "a mistake" => request with { Files = [] },
            _ => request,
        };
        JsonRpcException failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.StartAsync(request));
        Assert.AreEqual(difference == "a mistake" ? JsonRpcErrorCodes.InvalidParams : DeployErrorCodes.Busy, failure.Code);
        Assert.AreEqual(DeploymentResult.Running, (await machine.GetStateAsync(number)).Result);
    }

    [TestMethod]
    [DataRow(Network)]
    [DataRow(Devlink)]
    public async Task Door_IsAlwaysWatchedAndConfirmed(string service)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(service, "watching");
        JsonRpcException failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.StartAsync(machine.CreateRequest(service)));
        Assert.AreEqual(DeployErrorCodes.Busy, failure.Code);
        await machine.Harness.AdvanceAsync(3);
        await machine.UntilAsync(number, "waiting for the PC");
        await machine.Developer.ConfirmAsync(number);
        await machine.GetResultAsync(number);

        // It carries the connection over which these things would come.
        failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RemoveLaterAsync(number, 5));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, failure.Code);
        var launch = new DevelopmentLaunch(HotReload: new HotReloadSettings("Test.dll", "MIIB"));
        failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.StartAsync(machine.CreateRequest(service) with { Launch = launch }));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, failure.Code);
        StringAssert.Contains(failure.Message, "carries the connection of the PC");
    }

    [TestMethod]
    public async Task InstalledVersion_ComesBackAfterTheTime()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock);
        await machine.Developer.RemoveLaterAsync(number, 5);

        // A later call replaces the time.
        await machine.Harness.AdvanceAsync(4);
        await machine.Developer.RemoveLaterAsync(number, 15);
        await machine.Harness.AdvanceAsync(14);
        Assert.HasCount(1, await machine.Developer.ListAsync());
        Assert.AreEqual("2.0.0", await GetVersionAsync(machine));

        await machine.Harness.AdvanceAsync(1);
        await UntilBegunAsync(machine, number + 1);
        await machine.UntilAsync(number + 1, "watching");
        await machine.Harness.AdvanceAsync(3);
        DeploymentState state = await machine.GetResultAsync(number + 1);
        Assert.AreEqual((DeploymentResult.Done, Clock), (state.Result, state.Target));
        Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));
    }

    [TestMethod]
    public async Task InstalledVersion_StaysAway_WhenAnotherVersionComes()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int first = await machine.DeployAsync(Clock);
        await machine.Developer.RemoveLaterAsync(first, 15);
        int second = await machine.DeployAsync(Clock, change: static manifest => manifest with { Version = "3.0.0" });
        await machine.Harness.AdvanceAsync(60);
        Assert.HasCount(2, await machine.Developer.ListAsync());
        Assert.AreEqual("3.0.0", await GetVersionAsync(machine));

        // Nothing is left of it when somebody removes the version by hand.
        await machine.Developer.RemoveLaterAsync(second, 15);
        int removal = await machine.Developer.RemoveAsync(Clock);
        await machine.UntilAsync(removal, "watching");
        await machine.Harness.AdvanceAsync(60);
        await machine.GetResultAsync(removal);
        Assert.HasCount(3, await machine.Developer.ListAsync());
    }

    /// <summary>A tool can see late that its version is gone, because another one has deployed the next.</summary>
    [TestMethod]
    [DataRow("starting")]
    [DataRow(null)]
    public async Task RemoveLater_DoesNotTouchTheVersionOfALaterDeployment(string? step)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int first = await machine.DeployAsync(Clock);
        var start = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => start.Task;
        if (step is null) start.SetResult();
        int second = await machine.DeployAsync(Clock, step, static manifest => manifest with { Version = "3.0.0" });
        JsonRpcException failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RemoveLaterAsync(first, 1));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, failure.Code);
        StringAssert.Contains(failure.Message, $"after deployment {first}");
        if (step is not null)
        {
            await machine.Harness.RunAsync(_ => start.SetResult());
            await machine.UntilAsync(second, "watching");
            await machine.Harness.AdvanceAsync(3);
            await machine.GetResultAsync(second);
        }

        await machine.Harness.AdvanceAsync(60);
        Assert.HasCount(2, await machine.Developer.ListAsync());
        Assert.AreEqual("3.0.0", await GetVersionAsync(machine));
    }

    /// <summary>Two tools have deployed the same service, and the first one ends last.</summary>
    [TestMethod]
    public async Task RemoveDeployment_RemovesOnlyItsOwnVersion()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int first = await machine.DeployAsync(Clock);
        int second = await machine.DeployAsync(Clock, "watching", static manifest => manifest with { Version = "3.0.0" });
        await AssertRefusedAsync(first); // While the other one is not done.
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(second);
        await AssertRefusedAsync(first);
        Assert.AreEqual("3.0.0", await GetVersionAsync(machine));

        int removal = await machine.Developer.RemoveDeploymentAsync(second);
        await machine.UntilAsync(removal, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(removal);
        Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
        foreach (int number in new[] { int.MinValue, 0, first, second, removal, removal + 1 }) await AssertRefusedAsync(number);

        async Task AssertRefusedAsync(int number)
        {
            int count = (await machine.Developer.ListAsync()).Length;
            JsonRpcException failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RemoveDeploymentAsync(number));
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, failure.Code);
            Assert.HasCount(count, await machine.Developer.ListAsync());
        }
    }

    /// <summary>A tool can stay open for days. Its version is still its own after a failed one, and after more deployments than System lists.</summary>
    [TestMethod]
    public async Task RemoveDeployment_StillFindsAnOldVersionThatRuns()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = process.Id == Clock ? static () => throw new InvalidOperationException("It is broken.") : process.OnStart;
        int failed = await machine.DeployAsync(Clock, "starting", static manifest => manifest with { Version = "3.0.0" });
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(10);
        Assert.AreEqual(DeploymentResult.Undone, (await machine.GetResultAsync(failed)).Result);
        Assert.AreEqual("2.0.0", await GetVersionAsync(machine));
        for (int i = 0; i < SystemHost.DeploymentManager.MaxDeployments; i++) await machine.DeployAsync(LogId);
        Assert.IsFalse((await machine.Developer.ListAsync()).Any(state => state.Id == number));

        int removal = await machine.Developer.RemoveDeploymentAsync(number);
        await machine.UntilAsync(removal, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.GetResultAsync(removal);
        Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
    }

    [TestMethod]
    public async Task InstalledVersion_WaitsForAnotherDeployment()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = process.Id == LogId ? FakeProcess.Never : process.OnStart;
        await machine.Developer.RemoveLaterAsync(number, 1);
        int other = await machine.DeployAsync(LogId, "starting");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Running, (await machine.GetStateAsync(other)).Result);
        Assert.HasCount(2, await machine.Developer.ListAsync());

        // The removal tries again each second. It can begin in this one or in the next, and is watched for 3 s then.
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(7);
        await machine.AssertUndoneAsync(other, "was not ready");
        await machine.Harness.AdvanceAsync(1);
        await UntilBegunAsync(machine, other + 1);
        await machine.UntilAsync(other + 1, "watching");
        Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InstalledVersion_ComesBack_AlsoWhenNobodyHasSeenTheEndOfTheDeployment(bool isReady)
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        var start = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => start.Task;
        int number = await machine.DeployAsync(Clock, "starting");
        await machine.Developer.RemoveLaterAsync(number, 1);
        machine.Harness.Launcher.Prepare = null;
        if (!isReady)
        {
            await machine.Harness.AdvanceAsync(10);
            await machine.AssertUndoneAsync(number, "was not ready");
            await machine.Harness.AdvanceAsync(60);
            Assert.HasCount(1, await machine.Developer.ListAsync());
            Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
            return;
        }

        await machine.Harness.RunAsync(_ => start.SetResult());
        await machine.UntilAsync(number, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(DeploymentResult.Done, (await machine.GetResultAsync(number)).Result);
        await machine.Harness.AdvanceAsync(1);
        await UntilBegunAsync(machine, number + 1);
        await machine.UntilAsync(number + 1, "watching");
        Assert.AreEqual("1.0.0", await GetVersionAsync(machine));
    }

    [TestMethod]
    public async Task RemoveLater_ChecksItsArguments()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        int number = await machine.DeployAsync(Clock);
        foreach (int deployment in new[] { int.MinValue, 0, number + 1, int.MaxValue }) await AssertFailsAsync(deployment, 15, JsonRpcErrorCodes.NotFound);
        foreach (int seconds in new[] { int.MinValue, -1, 0, 3601, int.MaxValue }) await AssertFailsAsync(number, seconds, JsonRpcErrorCodes.InvalidParams);

        async Task AssertFailsAsync(int deployment, int seconds, int code) =>
            Assert.AreEqual(code, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.RemoveLaterAsync(deployment, seconds))).Code, $"{deployment} {seconds}");
    }

    private static Task<string> GetVersionAsync(DeploymentMachine machine) => machine.Harness.RunAsync(static manager => manager.Plan.Services.Single(static service => service.Id == Clock).Manifest.Version);

    /// <summary>Waits until System has begun a deployment by itself.</summary>
    private static async Task UntilBegunAsync(DeploymentMachine machine, int number)
    {
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        while (!(await machine.Developer.ListAsync(timeout.Token)).Any(state => state.Id == number)) await Task.Delay(1, timeout.Token);
    }
}
