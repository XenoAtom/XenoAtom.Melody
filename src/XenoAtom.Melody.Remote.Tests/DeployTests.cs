// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What the PC does for a deployment. System is a fake here: its own part has tests in <c>XenoAtom.Melody.System.Tests</c>.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class DeployTests
{
    private readonly FakeDeploy _deploy = new();

    [TestMethod]
    public async Task AFolder_IsSent_WithoutWhatTheMachineHas()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        string folder = FakeDeploy.CreateService(machine);
        File.Copy(Path.Combine(machine.FrameworkFolder, "Library.dll"), Path.Combine(folder, "Library.dll"));
        File.WriteAllText(Path.Combine(folder, "text.txt"), "a text");

        var states = new List<string>();
        DeploymentState state = await machine.Device.DeployAsync(folder, state => states.Add(state.Step));
        Assert.AreEqual(DeploymentResult.Done, state.Result);
        Assert.AreSequenceEqual(["starting", "done"], states);
        DeploymentRequest request = _deploy.Requests.Single();
        Assert.AreEqual(DeploymentKind.Service, request.Kind);
        Assert.AreEqual("test.sample", request.Id);
        Assert.AreEqual($"{Environment.UserName} on {Environment.MachineName}", request.Owner);
        Assert.AreSequenceEqual(["Sample.deps.json", "Sample.dll", "Sample.runtimeconfig.json", "service.json", "text.txt"], request.Files.Select(static file => file.Path).Order(StringComparer.Ordinal));
        Assert.AreEqual(new DeployedFile("text.txt", Convert.ToHexStringLower(SHA256.HashData("a text"u8)), 6), request.Files.Single(static file => file.Path == "text.txt"));
        Assert.IsEmpty(await machine.Device.Open<IDevlink>().GetMissingFilesAsync([.. request.Files.Select(static file => file.Sha256)]));

        state = await machine.Device.UndeployAsync("test.sample");
        Assert.AreEqual(DeploymentResult.Done, state.Result);
        Assert.AreEqual("test.sample", _deploy.Removed.Single());
    }

    [TestMethod]
    public async Task AConfirmation_ComesOverANewConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        JsonRpcConnection? watching = null;
        _deploy.Watch = Watch;
        DeploymentState state = await machine.Device.DeployAsync(FakeDeploy.CreateService(machine));
        Assert.AreEqual(DeploymentResult.Done, state.Result);
        Assert.IsNotNull(_deploy.Confirming);
        Assert.AreNotSame(watching, _deploy.Confirming);

        async IAsyncEnumerable<DeploymentState> Watch([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            watching = JsonRpcConnection.Current;
            yield return FakeDeploy.Create(DeploymentResult.Running, "waiting for the PC") with { NeedsConfirmation = true };
            await _deploy.Confirmed.Task.WaitAsync(cancellationToken);
            yield return FakeDeploy.Create(DeploymentResult.Done, "done");
        }
    }

    [TestMethod]
    public async Task ADeployment_SurvivesItsConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        int count = 0;
        _deploy.Watch = Watch;
        DeploymentState state = await machine.Device.DeployAsync(FakeDeploy.CreateService(machine));
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.AreEqual("It does not work.", state.Error);
        Assert.HasCount(1, _deploy.Requests);
        Assert.AreEqual(2, count);

        async IAsyncEnumerable<DeploymentState> Watch([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            count++;
            yield return FakeDeploy.Create(DeploymentResult.Running, "starting");
            if (count == 1)
            {
                _ = Task.Run(machine.RestartAsync, CancellationToken.None);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            yield return FakeDeploy.Create(DeploymentResult.Undone, "undoing") with { Error = "It does not work." };
        }
    }

    [TestMethod]
    public async Task AMachineThatHasStartedAgain_DoesNotKnowTheDeployment()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        _deploy.Watch = static _ => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "This boot has no deployment 1.");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(FakeDeploy.CreateService(machine)));
        Assert.StartsWith("test-vm does not know the deployment 1 anymore, because it has started again.", exception.Message);
        Assert.Contains("melody boot --device test-vm", exception.NextStep);
    }

    [TestMethod]
    public async Task AMachineThatSomebodyElseUses_IsNotChanged()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 10);
        string folder = FakeDeploy.CreateService(machine);
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(folder));
        Assert.AreEqual("test-vm is used by an agent, who has claimed it for 10 more minutes. Nothing was changed.", exception.Message);
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.UndeployAsync("test.sample"));
        Assert.IsEmpty(_deploy.Requests);
        Assert.IsEmpty(_deploy.Removed);

        await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { IgnoresClaims = true, Owner = "a person" });
        await device.DeployAsync(folder);
        Assert.AreEqual("a person", _deploy.Requests.Single().Owner);
    }

    [TestMethod]
    public async Task AFolderThatCannotBeDeployed_IsAnErrorThatTellsWhatToDo()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _deploy);
        string folder = FakeDeploy.CreateService(machine);
        for (int i = 0; i < 500; i++) File.WriteAllText(Path.Combine(folder, $"a-file-with-some-text-{i}.txt"), $"{i}");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(folder));
        Assert.StartsWith("test.sample has 504 files, and their list is too long: ", exception.Message);

        File.Delete(Path.Combine(folder, "Sample.dll"));
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(folder));
        Assert.Contains("'Sample.dll' is missing", exception.Message);
        File.WriteAllText(Path.Combine(folder, "service.json"), "{");
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(folder));
        Assert.Contains("service.json cannot be read", exception.Message);
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.DeployAsync(machine.FrameworkFolder));
        Assert.EndsWith("has no service.json, so it is not the output of a service.", exception.Message);
        Assert.IsEmpty(_deploy.Requests);
    }
}
