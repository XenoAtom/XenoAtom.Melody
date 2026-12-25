// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.DeploymentMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The side of System for <c>melody.update</c>, which believes nothing that it can check itself.</summary>
[TestClass]
public sealed class PackagesServiceTests
{
    private const string Zone = "sample.zone";

    private static readonly ECDsa s_key = ECDsa.Create(ECCurve.NamedCurves.nistP256), s_other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string s_image = Encoding.UTF8.GetString(new SystemImageInfo(SystemImageInfo.CurrentFormat, "1.1.0", "g2", "x64", "console=ttyS0 melody.install=auto",
        new SystemImageFile(6, Hash("the OS")), new SystemImageFile(10, Hash("the kernel")), new SystemImageFile(13, Hash("the initramfs"))).ToJson());

    private readonly DeploymentFolders _folders = new();
    private readonly FakePackagesMachine _machine = new();
    private readonly List<string> _deletedSettings = [];
    private readonly TransferredSettings _settings = new("the settings"u8.ToArray(), "the passwords"u8.ToArray());
    private bool _isConfirmed;

    private Func<Task<bool>> OnDeleteSettings { get; set; } = static () => Task.FromResult(true);

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task Apply_ChangesTheServices_AndADeploymentOrARestartWaits()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));

        var states = new List<DeploymentState>();
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        await foreach (DeploymentState state in packages.ApplyAsync(Set(2, Package(Zone)), timeout.Token))
        {
            states.Add(state);
            if (state.Step != "watching" || states.Count(static other => other.Step == "watching") > 1) continue;
            JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Developer.StartAsync(machine.CreateRequest(Clock)));
            Assert.AreEqual(DeployErrorCodes.Busy, busy.Code);
            StringAssert.StartsWith(busy.Message, "The change to the set 2 of installed packages by melody.update runs.");
            JsonRpcException restart = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => packages.TryOtherCopyAsync(true));
            Assert.AreEqual(PackagesErrorCodes.Busy, restart.Code);
            StringAssert.StartsWith(restart.Message, "The change to the set 2 of installed packages by melody.update runs.");
            Assert.AreEqual(0, _machine.RebootCount);
            await machine.Harness.AdvanceAsync(3);
        }

        Assert.AreEqual((2, DeploymentResult.Done, Zone), (states[^1].Id, states[^1].Result, states[^1].Target));
        Assert.AreEqual(2, machine.Deployments.Packages.Set.Number);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Zone));

        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyAsync(packages, new PackageSet(PackageSet.KnownFormat, 3, 3, DateTimeOffset.UnixEpoch, "test", [])));
        Assert.AreEqual(PackagesErrorCodes.Refused, refused.Code);
        StringAssert.StartsWith(refused.Message, "The set is not valid: ");
    }

    [TestMethod]
    public async Task OutsideOfTheNormalSystem_NoPackageRuns_AndTheInfoSaysWhy()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesInfo info = await (await ConnectAsync(machine, Create(machine))).GetInfoAsync();
        Assert.AreEqual((true, true, true), (info.IsDevelopment, info.RunsPackages, info.IsStored));

        PackagesService service = Create(machine, refusal: "In the rescue mode, only the services of the image run.");
        Assert.IsFalse((await RunAsync(machine, () => service.GetInfoAsync())).RunsPackages);
        JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyOnLoopAsync(machine, service, Set(2, Package(Zone))));
        Assert.AreEqual((JsonRpcErrorCodes.WrongState, "In the rescue mode, only the services of the image run."), (refused.Code, refused.Message));

        _machine.IsStored = false;
        service = Create(machine);
        info = await RunAsync(machine, () => service.GetInfoAsync());
        Assert.AreEqual((false, false), (info.RunsPackages, info.IsStored));
        refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ApplyOnLoopAsync(machine, service, Set(2, Package(Zone))));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, refused.Code);
        StringAssert.StartsWith(refused.Message, "The machine runs without its disk, so the packages are not there.");
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Zone));
    }

    [TestMethod]
    public async Task Check_GivesTheRightsToAccept_AndThePackagesThatWouldStop()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));
        string replace = $"replace:{Clock}";

        PackageSetCheck check = await packages.CheckAsync(Set(2, Package(Clock, "2.0.0", accepted: [])), Clock);
        Assert.AreEqual(("1.0.0", 0), (check.ImageVersion, check.Errors.Length), "The rights of the package that is asked about count as accepted.");
        RequestedRight right = check.Rights.Single(right => right.Name == replace);
        Assert.AreEqual((PermissionLevel.Restricted, true), (right.Level, right.NeedsAcceptance));

        PackageSet accepted = Set(2, Package(Clock, "2.0.0", accepted: [replace]));
        Assert.IsFalse((await packages.CheckAsync(accepted, Clock)).Rights.Single(right => right.Name == replace).NeedsAcceptance);
        await ApplyAsync(packages, accepted, machine);
        Assert.AreEqual("2.0.0", (await machine.Harness.GetStatusAsync(Clock)).Version);

        // Without the acceptance, the package that runs now would stop.
        check = await packages.CheckAsync(Set(3, Package(Clock, "2.0.0", accepted: [])), null);
        StringAssert.Contains(Assert.ContainsSingle(check.Errors), "PLAN010");
        Assert.IsEmpty(check.Rights);

        JsonRpcException unknown = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => packages.CheckAsync(accepted, "sample.none"));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, "The set has no package 'sample.none'."), (unknown.Code, unknown.Message));
    }

    [TestMethod]
    public async Task SameSet_ChangesAgain_WhenAPackageCannotBeReadAnyMore()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));
        PackageSet set = Set(2, Package(Zone));
        await ApplyAsync(packages, set, machine);
        Assert.IsNotNull(machine.Harness.Manager.Plan.Find(Zone));

        // melody.update restores the same set.
        Assert.IsTrue(_machine.Files.Remove((Zone, "1.0.0"), out ServiceManifest? manifest));
        await ApplyAsync(packages, set, machine);
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Zone));
        Assert.AreEqual(Zone, Assert.ContainsSingle(machine.Deployments.Packages.LeftOut).Id);

        _machine.Files.Add((Zone, "1.0.0"), manifest);
        await ApplyAsync(packages, set, machine);
        Assert.IsNotNull(machine.Harness.Manager.Plan.Find(Zone));
    }

    [TestMethod]
    public async Task StrictMachine_RunsNoPackageFromThePc()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine, isStrict: true));
        Assert.IsTrue((await packages.GetInfoAsync()).IsStrict);
        await ApplyAsync(packages, Set(2, Package(Zone)), machine);
        Assert.IsNull(machine.Harness.Manager.Plan.Find(Zone));
        StringAssert.StartsWith(Assert.ContainsSingle(machine.Deployments.Packages.LeftOut).Reason, "PLAN011");
    }

    [TestMethod]
    public async Task ReleaseImage_NeverStopsAChangeForATest()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.AreEqual("stored", (await RunAsync(machine, () => Create(machine, testStop: "stored").GetInfoAsync())).TestStop);
        Assert.IsNull((await RunAsync(machine, () => Create(machine).GetInfoAsync())).TestStop);
        DeploymentPlan release = machine.Image with { Plan = machine.Image.Plan with { IsDevelopment = false } };
        Assert.IsNull((await RunAsync(machine, () => Create(machine, image: release, testStop: "stored").GetInfoAsync())).TestStop);
    }

    [TestMethod]
    public async Task DeleteState_OnlyOfAPackageThatIsGone()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));
        await ApplyAsync(packages, Set(2, Package(Zone)), machine);

        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, "'../x' is not the id of a service.", () => packages.DeleteStateAsync("../x", PackageEntry.FirstUser));
        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, $"The user 990 is not one of a package. Those are from {PackageEntry.FirstUser} to {PackageEntry.LastUser}.", () => packages.DeleteStateAsync("sample.gone", 990));
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "sample.clock is a service of the image, so its data stays.", () => packages.DeleteStateAsync(Clock, PackageEntry.FirstUser));
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "melody.machine belongs to System, so its data stays.", () => packages.DeleteStateAsync(MachineService.Group, PackageEntry.FirstUser));
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "sample.zone is there, so its data stays. Remove the package first.", () => packages.DeleteStateAsync(Zone, PackageEntry.FirstUser));
        Assert.IsEmpty(_machine.Deleted);
        Assert.IsEmpty(_deletedSettings);

        await packages.DeleteStateAsync("sample.gone", PackageEntry.FirstUser + 9);
        Assert.AreEqual(("sample.gone", PackageEntry.FirstUser + 9), _machine.Deleted.Single());
        Assert.AreEqual("sample.gone", _deletedSettings.Single());

        _machine.OnDelete = static () => throw new UnauthorizedAccessException("It is a link.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "The data of sample.gone cannot be deleted: It is a link.", () => packages.DeleteStateAsync("sample.gone", PackageEntry.FirstUser + 9));
        _machine.OnDelete = null;

        // Nor of a service that the PC has deployed.
        await machine.DeployAsync("sample.gone");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "sample.gone is there, so its data stays.", () => packages.DeleteStateAsync("sample.gone", PackageEntry.FirstUser + 9));

        // Nor while a set is tried, which can have the package.
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        await using IAsyncEnumerator<DeploymentState> applying = packages.ApplyAsync(Set(3, Package(Zone), Package("sample.later")), timeout.Token).GetAsyncEnumerator(timeout.Token);
        while (await applying.MoveNextAsync() && applying.Current.Step != "watching")
        {
        }
        await AssertFailsAsync(PackagesErrorCodes.Busy, "The change to the set 3 of installed packages by melody.update runs.", () => packages.DeleteStateAsync("sample.later", PackageEntry.FirstUser + 12));
        await machine.Harness.AdvanceAsync(3);
        while (await applying.MoveNextAsync())
        {
        }
        Assert.AreEqual(DeploymentResult.Done, applying.Current.Result);

        // Nor outside of the normal system, where the packages are not known.
        PackagesService rescue = Create(machine, refusal: "In the rescue mode, only the services of the image run.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "In the rescue mode, only the services of the image run.", () => RunAsync(machine, () => rescue.DeleteStateAsync("sample.other", PackageEntry.FirstUser + 12)));
        Assert.AreEqual(1, _machine.Deleted.Count);
    }

    [TestMethod]
    public async Task ReleaseImage_WritesOnlyAnImageThatItsKeySigned_AndClosesTheFilesOfAnother()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        DeploymentPlan release = machine.Image with
        {
            Plan = machine.Image.Plan with { IsDevelopment = false },
            Policy = machine.Image.Policy with { Trust = new ImageTrust { ImageKeys = [Convert.ToBase64String(s_key.ExportSubjectPublicKeyInfo())] } },
        };
        PackagesService service = Create(machine, image: release);

        foreach (string? signature in new[] { null, Sign(s_other), "bm90IGEgc2lnbmF0dXJl" })
        {
            var files = new Files();
            JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, s_image, signature, files));
            Assert.AreEqual(PackagesErrorCodes.Refused, refused.Code, signature);
            StringAssert.StartsWith(refused.Message, "This machine does not accept the image: ");
            Assert.AreEqual(3, files.Closed, "The files belong to System.");
        }
        Assert.AreEqual(0, _machine.Writes);

        var right = new Files();
        CopyProgress[] progress = await WriteAsync(machine, service, s_image, Sign(s_key), right);
        Assert.AreEqual($"{UpdateSteps.Checking} 0, {UpdateSteps.Writing} 0, {UpdateSteps.Verifying} 0, {UpdateSteps.Verifying} 100, {UpdateSteps.Done} 100",string.Join(", ", progress.Select(static item => $"{item.Step} {item.Percent}")));
        Assert.AreEqual(("1.1.0", "g2", 3), (_machine.Written!.Version, _machine.Written.Generation, right.Closed));
    }

    [TestMethod]
    public async Task DevelopmentImage_WritesAnImageWithoutSignature_UnlessItIsStrict()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);
        Assert.AreEqual(UpdateSteps.Done, (await WriteAsync(machine, service, s_image, null, new Files()))[^1].Step);

        PackagesService strict = Create(machine, isStrict: true);
        Assert.AreEqual(PackagesErrorCodes.Refused, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, strict, s_image, null, new Files()))).Code);

        var files = new Files();
        JsonRpcException wrong = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, "{}", null, files));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, 3), (wrong.Code, files.Closed));
        StringAssert.StartsWith(wrong.Message, "The image cannot be installed: ");
        Assert.AreEqual(1, _machine.Writes);
    }

    [TestMethod]
    public async Task Copy_IsWrittenOnceAtATime_AndAFailureSaysWhetherItCanStillStart()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);

        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _machine.OnWrite = async (_, onStep, _) =>
        {
            await onStep(SystemCopyStep.Checked);
            writing.SetResult();
            await release.Task;
            await FakePackagesMachine.WriteAllAsync(onStep, SystemCopyStep.Removed);
        };
        Task<CopyProgress[]> first = WriteAsync(machine, service, s_image, null, new Files());
        await writing.Task.WaitAsync(DeploymentMachine.Timeout);

        var other = new Files();
        JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, s_image, null, other));
        Assert.AreEqual((PackagesErrorCodes.Busy, "The copy of the system is written with the image 1.1.0 (g2). Wait until it has ended, and try again.", 3), (busy.Code, busy.Message, other.Closed));
        Assert.AreEqual(PackagesErrorCodes.Busy, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => RunAsync(machine, () => service.TryOtherCopyAsync(false)))).Code);
        release.SetResult();
        Assert.AreEqual(UpdateSteps.Done, (await first.WaitAsync(DeploymentMachine.Timeout))[^1].Step);

        _machine.OnWrite = static async (_, onStep, _) =>
        {
            await onStep(SystemCopyStep.Checked);
            throw new InvalidDataException("The disk is too small for this image.");
        };
        await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, "The image does not fit this machine: The disk is too small for this image.", () => WriteAsync(machine, service, s_image, null, new Files()));

        _machine.OnWrite = static async (_, onStep, _) =>
        {
            await onStep(SystemCopyStep.Checked);
            await onStep(SystemCopyStep.Removed);
            throw new IOException("No space left on device.");
        };
        await AssertFailsAsync(PackagesErrorCodes.CopyFailed, "The other copy of the system was not written completely, so it cannot start: No space left on device. Try again.", () => WriteAsync(machine, service, s_image, null, new Files()));

        _machine.OnWrite = static (_, _, _) => throw new InvalidOperationException("The other copy is the default one.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "The other copy is the default one.", () => WriteAsync(machine, service, s_image, null, new Files()));
    }

    [TestMethod]
    public async Task Installation_IsACopyLikeTheOther_WithTheWarningOfTheFirmware()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);

        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _machine.OnInstall = async (_, onStep) =>
        {
            await onStep(SystemCopyStep.Checked);
            writing.SetResult();
            await release.Task;
            await FakePackagesMachine.WriteAllAsync(onStep, SystemCopyStep.Removed);
            return "The firmware has not taken the entry.";
        };
        Task<CopyProgress[]> first = InstallAsync();
        await writing.Task.WaitAsync(DeploymentMachine.Timeout);

        // Neither another installation, nor an update, nor a restart meanwhile.
        const string Busy = "The system is installed on /dev/nvme0n1. Wait until it has ended, and try again.";
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => InstallAsync("/dev/sdb"));
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => WriteAsync(machine, service, s_image, null, new Files()));
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => RunAsync(machine, () => service.TryOtherCopyAsync(false)));
        release.SetResult();
        CollectionAssert.AreEqual(new CopyProgress[]
        {
            new(UpdateSteps.Checking, 0), new(UpdateSteps.Writing, 0), new(UpdateSteps.Verifying, 0), new(UpdateSteps.Verifying, 100),
            new(UpdateSteps.Done, 100) { Warning = "The firmware has not taken the entry." },
        }, await first.WaitAsync(DeploymentMachine.Timeout));
        CollectionAssert.AreEqual(new[] { "/dev/nvme0n1" }, _machine.Installed);
        Assert.AreEqual(("the settings", "the passwords"), _machine.Settings);

        // The disk has them now, so the memory needs the passwords no more.
        CollectionAssert.AreEqual(new byte[_settings.Secrets!.Length], _settings.Secrets);

        _machine.OnInstall = static (_, _) => throw new InvalidOperationException("/dev/nvme0n1 stays as it is: Melody runs from it.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "/dev/nvme0n1 stays as it is: Melody runs from it.", () => InstallAsync());
        _machine.OnInstall = static (_, _) => throw new InvalidDataException("The disk is too small.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "The system cannot be installed on /dev/nvme0n1: The disk is too small.", () => InstallAsync());
        _machine.OnInstall = static async (_, onStep) =>
        {
            await onStep(SystemCopyStep.Removed);
            throw new InvalidDataException("The kernel is damaged.");
        };
        await AssertFailsAsync(PackagesErrorCodes.CopyFailed, "The system was not installed completely on /dev/nvme0n1, so the disk does not start: The kernel is damaged. Try again.", () => InstallAsync());
        foreach (string? disk in (string?[])[null, "", "/dev/sda\n", new string('x', 1000)])
            await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, "'disk' has to be the path of a disk, such as /dev/nvme0n1.", () => InstallAsync(disk!));

        Task<CopyProgress[]> InstallAsync(string disk = "/dev/nvme0n1") => RunAsync(machine, async () =>
        {
            var progress = new List<CopyProgress>();
            await foreach (CopyProgress item in service.InstallToDiskAsync(disk)) progress.Add(item);
            return progress.ToArray();
        });
    }

    [TestMethod]
    public async Task Copy_ClosesTheFilesOfACallWithoutImage_AndEndsWithACallThatStops()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);
        var files = new Files();
        JsonRpcException missing = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, null!, null, files));
        Assert.AreEqual((JsonRpcErrorCodes.InvalidParams, 3), (missing.Code, files.Closed));

        // The caller stops while the copy is written: the copy stops, and the call ends after it.
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _machine.OnWrite = async (_, onStep, cancellationToken) =>
        {
            await onStep(SystemCopyStep.Checked);
            writing.SetResult();
            await release.Task;
            cancellationToken.ThrowIfCancellationRequested();
        };
        using var cancellation = new CancellationTokenSource();
        Task<CopyProgress[]> stopped = WriteAsync(machine, service, s_image, null, new Files(), cancellation.Token);
        await writing.Task.WaitAsync(DeploymentMachine.Timeout);
        await machine.Harness.RunAsync(_ => cancellation.Cancel());
        await machine.Harness.SettleAsync();
        Assert.IsFalse(stopped.IsCompleted, "The copy still runs.");
        release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => stopped);

        _machine.OnWrite = static (_, onStep, _) => FakePackagesMachine.WriteAllAsync(onStep, SystemCopyStep.Checked);
        Assert.AreEqual(UpdateSteps.Done, (await WriteAsync(machine, service, s_image, null, new Files()))[^1].Step, "Nothing writes any more.");
    }

    [TestMethod]
    public async Task TrialThatIsOrdered_LetsNothingWriteTheCopy()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);
        var ordering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _machine.OnStartOther = async () =>
        {
            ordering.SetResult();
            await release.Task;
        };
        Task trial = RunAsync(machine, () => service.TryOtherCopyAsync(false));
        await ordering.Task.WaitAsync(DeploymentMachine.Timeout);

        var files = new Files();
        JsonRpcException busy = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, s_image, null, files));
        Assert.AreEqual((PackagesErrorCodes.Busy, "The machine restarts to try the other copy of the system. Wait until it has ended, and try again.", 3), (busy.Code, busy.Message, files.Closed));
        release.SetResult();
        await trial;
        Assert.AreEqual(1, _machine.RebootCount);
        Assert.AreEqual(PackagesErrorCodes.Busy, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => WriteAsync(machine, service, s_image, null, new Files()))).Code, "The machine restarts.");
    }

    [TestMethod]
    public async Task AnotherChange_ExcludesEveryChangeOfThePackagesAndCopies()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);
        IPackages packages = await ConnectAsync(machine, service);
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("The settings of sample.log change.", 1));
        const string Busy = "The settings of sample.log change.";

        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => ApplyAsync(packages, Set(2, Package(Zone))));
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => packages.DeleteStateAsync("sample.gone", PackageEntry.FirstUser));
        var files = new Files();
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => WriteAsync(machine, service, s_image, null, files));
        Assert.AreEqual(3, files.Closed);
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => RunAsync(machine, async () =>
        {
            await foreach (CopyProgress _ in service.InstallToDiskAsync("/dev/sdb"))
            {
            }
        }));
        await AssertFailsAsync(PackagesErrorCodes.Busy, Busy, () => packages.TryOtherCopyAsync(true));
        Assert.AreEqual((0, 0, 0), (_machine.Deleted.Count, _machine.Writes, _machine.RebootCount));

        await machine.Harness.RunAsync(_ => other.Dispose());
        await ApplyAsync(packages, Set(2, Package(Zone)), machine);
    }

    [TestMethod]
    public async Task DeletionOfData_ExcludesADeployment_AndEndsAlsoWhenItFails()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));
        var begun = new TaskCompletionSource();
        var end = new TaskCompletionSource<bool>();
        OnDeleteSettings = () =>
        {
            begun.SetResult();
            return end.Task;
        };
        Task deletion = packages.DeleteStateAsync("sample.gone", PackageEntry.FirstUser);
        await begun.Task.WaitAsync(DeploymentMachine.Timeout);
        await AssertFailsAsync(DeployErrorCodes.Busy, "The data of the removed package sample.gone is deleted. Wait until it has ended, and try again.", () => machine.Developer.StartAsync(machine.CreateRequest("sample.gone")));

        end.SetException(new IOException("The disk is gone."));
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "The data of sample.gone cannot be deleted: The disk is gone.", () => deletion);
        await machine.DeployAsync("sample.gone");
    }

    [TestMethod]
    public async Task Trial_ProtectsWhatTheVersionBeforeReadsToo()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        PackagesService service = Create(machine);
        IPackages packages = await ConnectAsync(machine, service);
        Assert.IsNull(await FindTrialAsync());

        // Until PID 1 knows that this System works.
        _machine.IsOnTrial = true;
        StringAssert.StartsWith(await FindTrialAsync(), "This version of System is only tried, and the one from before can come back.");
        _isConfirmed = true;
        Assert.IsNull(await FindTrialAsync());

        // melody.update names the set after it has run, or brings the one before.
        await ApplyAsync(packages, Set(2, Package(Zone)), machine);
        StringAssert.StartsWith(await FindTrialAsync(), "The set 2 of installed packages is only tried, and the set 0 can come back.");
        _machine.OnReadCurrentSet = static () => 2;
        Assert.IsNull(await FindTrialAsync());
        _machine.OnReadCurrentSet = static () => throw new InvalidDataException("The file is damaged.");
        Assert.AreEqual("It is not known whether the installed packages that run are only tried: The file is damaged.", await FindTrialAsync());

        // No package runs outside of the normal system.
        Assert.IsNull(await RunAsync(machine, () => Create(machine, refusal: "In the rescue mode, only the services of the image run.").FindTrialAsync()));

        Task<string?> FindTrialAsync() => RunAsync(machine, service.FindTrialAsync);
    }

    [TestMethod]
    public async Task CopyOnTrialThatWaitsForThePc_IsReadyAfterItsConfirmation()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        Assert.IsTrue(Create(machine).CanBeReady.IsCompleted, "Nothing waits.");

        DateTimeOffset time = DateTimeOffset.UnixEpoch.AddDays(1);
        _machine.WaitingTrial = new SystemTrial('B', "g2", time) { WaitForPc = true };
        _machine.Copies = _machine.Copies with { Running = "B", LastTrial = new SystemVersionTrial("B", "g2", time, HasFailed: false, WaitsForPc: true) };
        PackagesService service = Create(machine);
        IPackages packages = await ConnectAsync(machine, service);
        Assert.IsFalse(service.CanBeReady.IsCompleted);
        Assert.IsTrue((await packages.GetCopiesAsync()).LastTrial!.WaitsForPc);

        await packages.ConfirmAsync();
        await service.CanBeReady.WaitAsync(DeploymentMachine.Timeout);
        Assert.IsFalse((await packages.GetCopiesAsync()).LastTrial!.WaitsForPc);
        await packages.ConfirmAsync();
    }

    [TestMethod]
    public async Task TryOtherCopy_OrdersItsTrial_AndRestarts()
    {
        await using DeploymentMachine machine = await StartAsync(_folders);
        IPackages packages = await ConnectAsync(machine, Create(machine));
        Assert.IsTrue((await packages.GetCopiesAsync()).LastTrial!.HasFailed, "An old trial of B.");

        _machine.OnStartOther = static () => throw new InvalidOperationException("The copy B cannot start.");
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "The other copy of the system cannot be tried: The copy B cannot start.", () => packages.TryOtherCopyAsync(true));
        Assert.AreEqual(0, _machine.RebootCount);

        _machine.OnStartOther = null;
        await packages.TryOtherCopyAsync(true);
        Assert.AreEqual((true, 1), (_machine.Trials.Single(), _machine.RebootCount));
        Assert.IsFalse((await packages.GetCopiesAsync()).LastTrial!.HasFailed, "The trial has not begun, so it has not failed: the PC waits for the restart.");
    }

    private PackagesService Create(DeploymentMachine machine, string? refusal = null, DeploymentPlan? image = null, bool isStrict = false, string? testStop = null) =>
        new(machine.Deployments, machine.Gate, image ?? machine.Image, _machine, refusal, isStrict, testStop, package =>
        {
            _deletedSettings.Add(package);
            return OnDeleteSettings();
        })
        {
            IsConfirmed = () => _isConfirmed,
            ExportSettings = () => Task.FromResult<TransferredSettings?>(_settings),
        };

    /// <summary>Offers the service, once for a machine, and connects melody.update with it.</summary>
    private static async Task<IPackages> ConnectAsync(DeploymentMachine machine, PackagesService service)
    {
        await machine.ProvideAsync<IPackages>(service);
        return machine.Open("melody.packages", "melody.update").GetClient<IPackages>();
    }

    /// <summary>Applies a set on the loop, without a connection: only a refusal can come before the caller is known.</summary>
    private static Task ApplyOnLoopAsync(DeploymentMachine machine, PackagesService service, PackageSet set) => RunAsync(machine, async () =>
    {
        await foreach (DeploymentState _ in service.ApplyAsync(set))
        {
        }
    });

    /// <summary>Applies a set, and moves the clock while its services are watched.</summary>
    private static async Task<DeploymentState> ApplyAsync(IPackages packages, PackageSet set, DeploymentMachine? machine = null)
    {
        using var timeout = new CancellationTokenSource(DeploymentMachine.Timeout);
        DeploymentState? last = null;
        await foreach (DeploymentState state in packages.ApplyAsync(set, timeout.Token))
        {
            if (state.Step == "watching" && last?.Step != "watching" && machine is not null) await machine.Harness.AdvanceAsync(3);
            last = state;
        }
        Assert.AreEqual(DeploymentResult.Done, last!.Result, last.Error);
        return last;
    }

    /// <summary>Writes the other copy, as melody.update does over its connection. The service runs on the loop of System.</summary>
    private static Task<CopyProgress[]> WriteAsync(DeploymentMachine machine, PackagesService service, string imageJson, string? signature, Files files, CancellationToken cancellationToken = default) => RunAsync(machine, async () =>
    {
        var progress = new List<CopyProgress>();
        await foreach (CopyProgress item in service.WriteOtherCopyAsync(imageJson, signature, files.Create(), files.Create(), files.Create(), cancellationToken)) progress.Add(item);
        return progress.ToArray();
    });

    private static async Task<T> RunAsync<T>(DeploymentMachine machine, Func<Task<T>> action) => await await machine.Harness.RunAsync(_ => action()).WaitAsync(DeploymentMachine.Timeout);

    private static async Task RunAsync(DeploymentMachine machine, Func<Task> action) => await await machine.Harness.RunAsync(_ => action()).WaitAsync(DeploymentMachine.Timeout);

    private static async Task AssertFailsAsync(int code, string message, Func<Task> action)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(action);
        Assert.AreEqual(code, exception.Code, exception.Message);
        StringAssert.StartsWith(exception.Message, message);
    }

    /// <summary>A set of packages from the PC, whose files the machine has.</summary>
    private PackageSet Set(int number, params (ServiceEntry Service, string[] Accepted)[] packages)
    {
        PackageEntry[] entries = [.. packages.Select(static package => new PackageEntry(package.Service.Id, package.Service.Manifest.Version, Hash($"{package.Service.Id} {package.Service.Manifest.Version}"),
            PackageEntry.FirstUser + package.Service.Id.Length, PackageSource.Pc, package.Accepted)).OrderBy(static entry => entry.Id, StringComparer.Ordinal)];
        foreach ((ServiceEntry service, _) in packages) _machine.Files[(service.Id, service.Manifest.Version)] = service.Manifest;
        var set = new PackageSet(PackageSet.KnownFormat, number, number - 1, DateTimeOffset.UnixEpoch, "test", entries);
        Assert.IsNull(set.FindProblem());
        return set;
    }

    private static (ServiceEntry, string[]) Package(string id, string version = "1.0.0", string[]? accepted = null)
    {
        ServiceEntry service = ManagerHarness.Service(id, id == Clock ? [LogId] : null, start: ServiceStart.Boot);
        return (service with { Manifest = service.Manifest with { Version = version } }, accepted ?? []);
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Sign(ECDsa key) => ImageSignature.Sign(Encoding.UTF8.GetBytes(s_image), key);

    /// <summary>The three files of an image, which count when they are closed.</summary>
    private sealed class Files
    {
        private int _closed;

        internal int Closed => Volatile.Read(ref _closed);

        internal OwnedFd Create() => OwnedFd.CreateForTesting(100, _ =>
        {
            Interlocked.Increment(ref _closed);
            return 0;
        });
    }

    /// <summary>The disk and the firmware of the machine.</summary>
    private sealed class FakePackagesMachine : IPackagesMachine
    {
        private int _writes;

        public bool IsStored { get; set; } = true;

        public SystemTrial? WaitingTrial { get; set; }

        public bool IsOnTrial { get; set; }

        internal Func<int> OnReadCurrentSet { get; set; } = static () => 0;

        public int ReadCurrentSet() => OnReadCurrentSet();

        internal Dictionary<(string Id, string Version), ServiceManifest> Files { get; } = [];

        internal SystemVersions Copies { get; set; } = new("A", "A", [new SystemVersion("A", true, "1.0.0", "g1"), new SystemVersion("B", true, "1.1.0", "g2")],
            new SystemVersionTrial("B", "g2", DateTimeOffset.UnixEpoch, HasFailed: true, WaitsForPc: false));

        internal Func<SystemImageInfo, Func<SystemCopyStep, Task>, CancellationToken, Task> OnWrite { get; set; } = static (_, onStep, _) => WriteAllAsync(onStep, SystemCopyStep.Checked);

        internal int Writes => Volatile.Read(ref _writes);

        internal SystemImageInfo? Written { get; private set; }

        internal Func<Task>? OnStartOther { get; set; }

        internal List<bool> Trials { get; } = [];

        internal int RebootCount { get; private set; }

        internal Action? OnDelete { get; set; }

        internal List<(string Service, int User)> Deleted { get; } = [];

        /// <summary>Goes through the steps of a copy from one of them to the end.</summary>
        internal static async Task WriteAllAsync(Func<SystemCopyStep, Task> onStep, SystemCopyStep first)
        {
            for (SystemCopyStep step = first; step <= SystemCopyStep.Complete; step++) await onStep(step);
        }

        public PackageFiles ReadFiles(PackageEntry entry) => Files.TryGetValue((entry.Id, entry.Version), out ServiceManifest? manifest)
            ? new PackageFiles(manifest, $"/state/packages/{entry.Id}/{entry.Version}/app")
            : throw new IOException($"There is no folder of {entry.Id} {entry.Version}.");

        public SystemVersions GetCopies() => Copies;

        public async Task WriteOtherAsync(SystemImageInfo image, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken)
        {
            using (os)
            using (kernel)
            using (initramfs)
            {
                Interlocked.Increment(ref _writes);
                await Task.Run(() => OnWrite(image, onStep, cancellationToken), CancellationToken.None);
                Written = image;
            }
        }

        internal Func<string, Func<SystemCopyStep, Task>, Task<string?>> OnInstall { get; set; } = static async (_, onStep) =>
        {
            await WriteAllAsync(onStep, SystemCopyStep.Checked);
            return null;
        };

        internal List<string> Installed { get; } = [];

        internal (string Settings, string Secrets)? Settings { get; private set; }

        public async Task<string?> InstallToDiskAsync(string disk, TransferredSettings? settings, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken)
        {
            Settings = (Encoding.UTF8.GetString(settings!.Settings), Encoding.UTF8.GetString(settings.Secrets!));
            string? warning = await Task.Run(() => OnInstall(disk, onStep), CancellationToken.None);
            Installed.Add(disk);
            return warning;
        }

        public async Task StartOtherOnceAsync(bool waitForPc)
        {
            if (OnStartOther is { } onStartOther) await onStartOther();
            Trials.Add(waitForPc);
        }

        public void Reboot() => RebootCount++;

        public bool DeleteState(string service, int user)
        {
            OnDelete?.Invoke();
            Deleted.Add((service, user));
            return true;
        }
    }
}
