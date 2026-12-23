// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What the PC does to replace the system of a machine, and to get it back. The machine is a fake whose connections break when it restarts.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class ImagesTests
{
    private readonly FakeUpdate _update = new() { System = FakeUpdate.FirstImage };

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [Timeout(20_000)]
    public async Task AnImage_IsSent_Tried_AndConfirmed(bool tellsRestart)
    {
        await using PairedMachine machine = await StartAsync();
        string folder = FakeUpdate.CreateImage(machine.Folder);
        await File.WriteAllTextAsync(Path.Combine(folder, ImageSignature.FileName), "c2lnbmF0dXJl\n");
        JsonRpcConnection? watching = null;
        _update.Watch = (operation, token) =>
        {
            watching = JsonRpcConnection.Current;
            return _update.WatchImage(operation, tellsRestart, token);
        };
        var steps = new List<string>();
        ImageUpdate result = await machine.Device.InstallImageAsync(folder, OnProgress);
        await _update.Restarted;

        Assert.AreEqual("B", result.System.Running);
        Assert.IsFalse(result.System.LastTrial!.WaitsForPc);
        Assert.AreSequenceEqual(["sending", "checking", "writing", "verifying", .. tellsRestart ? ["restarting"] : (string[])[], "confirming"], steps);
        Assert.AreEqual(await File.ReadAllTextAsync(Path.Combine(folder, SystemDiskLayout.ImageInfoFileName)), _update.Image!.ImageJson);
        Assert.AreEqual("c2lnbmF0dXJl\n", _update.Image.Signature);
        Assert.AreNotSame(watching, _update.Confirming);
        Assert.AreEqual(3, result.SentFiles);
        SystemImageInfo info = SystemImageInfo.Parse(Encoding.UTF8.GetBytes(_update.Image.ImageJson));
        Assert.IsEmpty(await machine.Device.Open<IDevlink>().GetMissingFilesAsync([info.Os.Sha256, info.Kernel.Sha256, info.Initramfs.Sha256]));
        foreach (TimeSpan time in (TimeSpan[])[result.Send, result.Write, result.Verify, result.Restart, result.Confirm]) Assert.IsGreaterThanOrEqualTo(TimeSpan.Zero, time);
        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (result.Total - result.Send - result.Write - result.Verify - result.Restart - result.Confirm).Duration(), "The parts are all of it.");

        // Back to A. The machine has the files already, and nobody has signed the image.
        File.Delete(Path.Combine(folder, ImageSignature.FileName));
        result = await machine.Device.InstallImageAsync(folder, OnProgress);
        await _update.Restarted;
        Assert.AreEqual(("A", 0), (result.System.Running, result.SentFiles));
        Assert.IsNull(_update.Image.Signature);

        void OnProgress(UpdateProgress progress)
        {
            steps.Add(progress.Step);
            if (!tellsRestart && progress.Step == UpdateSteps.Verifying) _update.Seen.TrySetResult();
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task ARollback_StartsTheOtherCopy_AndConfirmsIt()
    {
        await using PairedMachine machine = await StartAsync();
        SystemVersions system = await machine.Device.RollBackImageAsync();
        await _update.Restarted;
        Assert.AreEqual("B", system.Running);
        Assert.IsFalse(system.LastTrial!.WaitsForPc);
        Assert.AreSequenceEqual(["roll back"], _update.Calls);
    }

    /// <summary>The new copy answers before it waits for the PC, so the first confirmation is lost.</summary>
    [TestMethod]
    [Timeout(20_000)]
    public async Task AConfirmation_IsRepeated_UntilTheCopyHasIt()
    {
        await using PairedMachine machine = await StartAsync();
        _update.EarlyConfirmations = 2;
        SystemVersions system = await machine.Device.RollBackImageAsync();
        await _update.Restarted;
        Assert.IsFalse(system.LastTrial!.WaitsForPc);
        Assert.AreEqual(3, _update.Confirmations);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task ACopyThatDoesNotWork_IsAnError_AfterTheMachineHasGoneBack()
    {
        // The failed trial of an earlier update says nothing about this one.
        _update.System = FakeUpdate.FirstImage with { LastTrial = new SystemVersionTrial("B", "os-0", DateTimeOffset.UnixEpoch, true, false) };
        _update.AfterRestart = static system => system with { LastTrial = system.LastTrial! with { HasFailed = true } };
        await using PairedMachine machine = await StartAsync();
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.InstallImageAsync(FakeUpdate.CreateImage(machine.Folder)));
        await _update.Restarted;
        Assert.AreEqual("The copy B does not work, or could not be reached in time. test-vm has gone back to the copy A by itself.", exception.Message);
        Assert.Contains("melody logs --boot -1 --device test-vm", exception.NextStep);
        Assert.AreEqual(0, _update.Confirmations);
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task AnImageThatIsNotWritten_ChangesNothing()
    {
        await using PairedMachine machine = await StartAsync();
        string folder = FakeUpdate.CreateImage(machine.Folder);
        _update.Watch = static (operation, _) => new[] { FakeUpdate.Create(operation, DeploymentResult.Undone, UpdateSteps.Done) with { Error = "The disk is broken." } }.ToAsyncEnumerable();
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.InstallImageAsync(folder));
        Assert.AreEqual("The image was not installed: The disk is broken.", exception.Message);
        Assert.AreEqual("test-vm runs the copy A as before.", exception.NextStep);

        // Only the service has started again, and not the machine.
        _update.Watch = WatchAndForget;
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.InstallImageAsync(folder));
        Assert.AreEqual("melody.update has started again before the image was written completely. test-vm runs the copy A as before.", exception.Message);

        _update.Refusal = new JsonRpcException(UpdateErrorCodes.Refused, "This machine does not accept the image: it is not signed.");
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.InstallImageAsync(folder));
        Assert.StartsWith("This machine does not accept the image", exception.Message);
        Assert.AreEqual(0, _update.Confirmations);

        async IAsyncEnumerable<UpdateState> WatchAndForget(int operation, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return FakeUpdate.Create(operation, DeploymentResult.Running, UpdateSteps.Writing, 10);
            await Task.Yield();
            _update.Forget();
            throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The service has ended.");
        }
    }

    [TestMethod]
    [Timeout(20_000)]
    public async Task AMachineThatDoesNotRestart_IsAnError()
    {
        await using PairedMachine machine = await StartAsync();
        _update.AfterRestart = static system => system;
        await using var device = new MelodyDevice(machine.Known, machine.Key) { MaxTrial = TimeSpan.FromSeconds(0.5) };
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.InstallImageAsync(FakeUpdate.CreateImage(machine.Folder)));
        await _update.Restarted;
        Assert.StartsWith("test-vm has not come back with the other copy of the system within ", exception.Message);
        Assert.Contains("melody status --device test-vm", exception.NextStep);
    }

    [TestMethod]
    public async Task AnImageThatIsNotComplete_IsNotSent()
    {
        await using PairedMachine machine = await StartAsync();
        string folder = FakeUpdate.CreateImage(machine.Folder), kernel = Path.Combine(folder, SystemDiskLayout.KernelFileName), json = Path.Combine(folder, SystemDiskLayout.ImageInfoFileName);
        byte[] content = await File.ReadAllBytesAsync(kernel);
        content[10]++;
        await File.WriteAllBytesAsync(kernel, content);
        await FailAsync("vmlinuz is not the file that image.json describes.");
        File.Delete(kernel);
        await FailAsync("vmlinuz");
        await File.WriteAllTextAsync(json, "{");
        await FailAsync("image.json is not valid JSON");
        File.Delete(json);
        await FailAsync("has no image.json, so it is not an image.");
        Assert.IsEmpty(_update.Calls);

        _update.System = null;
        await FailAsync("The machine was not started from a disk with two copies of the system.");

        async Task FailAsync(string message) => Assert.Contains(message, (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.InstallImageAsync(folder))).Message);
    }

    [TestMethod]
    public async Task TheStatus_HasTheCopies_OrTellsWhyNot()
    {
        await using (PairedMachine machine = await StartAsync(new FakeServices(new FakeLog())))
        {
            DeviceStatus status = await machine.Device.GetFullStatusAsync();
            Assert.AreEqual(("A", null), (status.System?.Running, status.SystemProblem));
            Assert.IsNull((await machine.Device.GetStatusAsync()).System, "A list of all machines does not start this service on each one.");
            _update.System = null;
            status = await machine.Device.GetFullStatusAsync();
            Assert.IsTrue(status.IsOnline);
            Assert.IsNull(status.System);
            Assert.AreEqual("The machine was not started from a disk with two copies of the system.", status.SystemProblem);
        }
        await using (PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeServices(new FakeLog())))
        {
            Assert.StartsWith("test-vm has no melody.update", (await machine.Device.GetFullStatusAsync()).SystemProblem);
        }
    }

    private async Task<PairedMachine> StartAsync(params object[] others)
    {
        PairedMachine machine = await PairedMachine.StartAsync(provide: [_update, .. others]);
        _update.Restart = machine.RestartAsync;
        return machine;
    }
}
