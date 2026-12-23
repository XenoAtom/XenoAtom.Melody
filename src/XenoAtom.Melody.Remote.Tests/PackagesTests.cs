// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What the PC does to install, remove and take back a package. The service <c>melody.update</c> is a fake here: it has tests in <c>XenoAtom.Melody.UpdateService.Tests</c>.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class PackagesTests
{
    private readonly FakeUpdate _update = new();

    [TestMethod]
    public async Task APackage_IsSent_Checked_AndInstalled()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        string path = Path.Combine(machine.Folder, "Sample.Clock.1.2.0.nupkg"), hash = Convert.ToHexStringLower(SHA256.HashData("a package"u8));
        await File.WriteAllTextAsync(path, "a package");
        _update.Check = _update.Check with { Rights = [FakeUpdate.Network, FakeUpdate.Listen] };

        PackageCandidate candidate = await machine.Device.CheckPackageAsync(path);
        Assert.AreEqual(hash, candidate.Sha256);
        Assert.AreSequenceEqual([FakeUpdate.Network, FakeUpdate.Listen], candidate.Check.Rights);
        Assert.IsEmpty(await machine.Device.Open<IDevlink>().GetMissingFilesAsync([hash]));
        Assert.IsEmpty(_update.Calls, "A check changes nothing.");

        var progress = new List<UpdateProgress>();
        UpdateState state = await machine.Device.InstallPackageAsync(candidate.Sha256, ["listen:7000"], progress.Add);
        Assert.AreEqual(DeploymentResult.Done, state.Result);
        Assert.AreSequenceEqual([new("checking", 0), new("extracting", 40), new UpdateProgress("done", 100)], progress);
        await machine.Device.RemovePackageAsync("sample.clock");
        await machine.Device.RemovePackageAsync("sample.clock", deleteState: true);
        await machine.Device.UndoPackagesAsync();
        Assert.AreSequenceEqual([$"install {hash} [listen:7000]", "remove sample.clock", "remove sample.clock with its data", "undo"], _update.Calls);
    }

    [TestMethod]
    public async Task AConfirmation_ComesOverANewConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        JsonRpcConnection? watching = null;
        _update.Watch = Watch;
        Assert.AreEqual(DeploymentResult.Done, (await machine.Device.UndoPackagesAsync()).Result);
        Assert.IsNotNull(_update.Confirming);
        Assert.AreNotSame(watching, _update.Confirming);

        async IAsyncEnumerable<UpdateState> Watch(int operation, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            watching = JsonRpcConnection.Current;
            yield return FakeUpdate.Create(operation, DeploymentResult.Running, UpdateSteps.Applying) with { NeedsConfirmation = true };
            await _update.Confirmed.Task.WaitAsync(cancellationToken);
            yield return FakeUpdate.Create(operation, DeploymentResult.Done, UpdateSteps.Done, 100);
        }
    }

    [TestMethod]
    public async Task AnOperation_SurvivesItsConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        int count = 0;
        _update.Watch = Watch;
        UpdateState state = await machine.Device.UndoPackagesAsync();
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.AreEqual("It does not work.", state.Error);
        Assert.AreEqual(2, count);
        Assert.HasCount(1, _update.Calls);

        async IAsyncEnumerable<UpdateState> Watch(int operation, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            count++;
            yield return FakeUpdate.Create(operation, DeploymentResult.Running, UpdateSteps.Applying);
            if (count == 1)
            {
                _ = Task.Run(machine.RestartAsync, CancellationToken.None);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            yield return FakeUpdate.Create(operation, DeploymentResult.Undone, UpdateSteps.Done) with { Error = "It does not work." };
        }
    }

    [TestMethod]
    public async Task AnOperationThatTheServiceHasForgotten_TellsWhatIsInstalled()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        _update.Watch = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The service does not know the operation 1.");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.UndoPackagesAsync());
        Assert.AreEqual("test-vm no longer knows the operation 1, because melody.update has started again. No package is installed now.", exception.Message);
        _update.Packages = [new("sample.clock", "1.1.0", "pc", [], null)];
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.UndoPackagesAsync());
        Assert.EndsWith("Installed are now: sample.clock 1.1.0.", exception.Message);
        Assert.Contains("melody packages --device test-vm", exception.NextStep);
    }

    /// <summary>The messages of the service tell what to do, so they stay as they are.</summary>
    [TestMethod]
    [DataRow(UpdateErrorCodes.Busy)]
    [DataRow(UpdateErrorCodes.Refused)]
    [DataRow(UpdateErrorCodes.NoDisk)]
    [DataRow(JsonRpcErrorCodes.WrongState)]
    public async Task ARefusal_KeepsItsMessage(int code)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        _update.Refusal = new JsonRpcException(code, "Try again when it has ended.");
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.UndoPackagesAsync());
        Assert.AreEqual("Try again when it has ended.", exception.Message);
        Assert.StartsWith("Nothing was changed.", exception.NextStep);
    }

    [TestMethod]
    public async Task SomethingThatIsNotThere_IsDifferentFromAMachineWithoutTheService()
    {
        var services = new FakeServices(new FakeLog()) { Contracts = [new(FakeServices.UpdateContract, "1.0", FakeServices.UpdateContract, ["install"])] };
        await using (PairedMachine machine = await PairedMachine.StartAsync(provide: [_update, services]))
        {
            _update.Refusal = new JsonRpcException(JsonRpcErrorCodes.NotFound, "The package sample.other is not installed.");
            MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.RemovePackageAsync("sample.other"));
            Assert.AreEqual("The package sample.other is not installed.", exception.Message);
            Assert.AreEqual("'melody packages --device test-vm' lists the installed packages.", exception.NextStep);
        }
        await using (PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeServices(new FakeLog())))
        {
            MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.ListPackagesAsync());
            Assert.StartsWith("test-vm has no melody.update", exception.Message);
        }
    }

    [TestMethod]
    public async Task AMachineThatSomebodyElseUses_IsNotChanged()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _update);
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 10);
        string path = Path.Combine(machine.Folder, "a.nupkg");
        await File.WriteAllTextAsync(path, "a package");
        foreach (Func<Task> change in (Func<Task>[])[() => machine.Device.CheckPackageAsync(path), () => machine.Device.InstallPackageAsync("00", []), () => machine.Device.RemovePackageAsync("a.b"), () => machine.Device.UndoPackagesAsync()])
            Assert.StartsWith("test-vm is used by an agent", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(change)).Message);
        Assert.IsEmpty(_update.Calls);
        Assert.IsEmpty(await machine.Device.ListPackagesAsync(), "To look is always possible.");
    }
}
