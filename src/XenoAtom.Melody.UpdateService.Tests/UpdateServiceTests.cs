// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary><c>melody.update</c> with a fake System and a fake door for the PC.</summary>
[TestClass]
public sealed class UpdateServiceTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly RequestedRight s_port = new("listen:7000", PermissionLevel.Sensitive, "Other machines can connect to the port 7000", true);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "melody-update-" + Guid.NewGuid().ToString("N"));
    private readonly FakePackages _packages = new();
    private FakeDevlink _devlink = null!;

    private string State => Path.Combine(_root, "state");

    [TestInitialize]
    public void Initialize()
    {
        Directory.CreateDirectory(Path.Combine(_root, "files"));
        Directory.CreateDirectory(State);
        _devlink = new FakeDevlink(Path.Combine(_root, "files"));
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task Install_ShowsTheRightsAndInstallsOnlyWhenTheyAreAccepted()
    {
        _packages.Rights = [s_port];
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        PackageCheck check = await update.CheckPackageAsync(sha256);
        Assert.AreEqual("sample.clock", check.Id);
        Assert.AreEqual(PackageSource.Pc, check.Source);
        Assert.IsTrue(check.Rights.Single().NeedsAcceptance);

        UpdateState refused = await WaitAsync(update, await update.InstallPackageAsync(sha256, []));
        Assert.AreEqual(DeploymentResult.Undone, refused.Result);
        Assert.Contains("--accept listen:7000", refused.Error ?? string.Empty);
        Assert.AreEqual(0, new PackageStore(State).ReadCurrentNumber());

        UpdateState done = await WaitAsync(update, await update.InstallPackageAsync(sha256, ["listen:7000", "kernel:set-time"]));
        Assert.AreEqual(DeploymentResult.Done, done.Result, done.Error);
        Assert.AreEqual("install sample.clock 1.2.0", done.Title);

        var store = new PackageStore(State);
        PackageSet set = store.ReadSet(store.ReadCurrentNumber());
        PackageEntry entry = set.Packages.Single();
        Assert.AreEqual(("sample.clock", "1.2.0", sha256, PackageEntry.FirstUser, PackageSource.Pc), (entry.Id, entry.Version, entry.Sha256, entry.User, entry.Source));
        CollectionAssert.AreEqual(new[] { "listen:7000" }, entry.Accepted, "Only what the package asks for is kept.");
        Assert.AreEqual(set.Number, _packages.Applied.Last().Number);
        Assert.IsTrue(File.Exists(Path.Combine(store.GetFolder(entry), "app", "Clock.Service.dll")));

        InstalledPackage installed = (await update.ListPackagesAsync()).Single();
        Assert.AreEqual("1.2.0", installed.Version);
        Assert.IsNull(installed.Problem);
    }

    [TestMethod]
    public async Task Update_KeepsWhatWasAcceptedAndUndoGoesBack()
    {
        _packages.Rights = [s_port];
        string first = _devlink.Add(new TestPackage().Build()), second = _devlink.Add(new TestPackage { Version = "1.3.0" }.Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await AssertDoneAsync(update, await update.InstallPackageAsync(first, ["listen:7000"]));

        UpdateState updated = await WaitAsync(update, await update.InstallPackageAsync(second, []));
        Assert.AreEqual(DeploymentResult.Done, updated.Result, updated.Error);
        var store = new PackageStore(State);
        PackageSet set = store.ReadSet(store.ReadCurrentNumber());
        Assert.AreEqual(2, set.Number);
        Assert.AreEqual(1, set.Previous);
        Assert.AreEqual("update sample.clock 1.2.0 to 1.3.0", set.Reason);
        CollectionAssert.AreEqual(new[] { "listen:7000" }, set.Packages.Single().Accepted);

        await AssertDoneAsync(update, await update.UndoAsync());
        Assert.AreEqual("1.2.0", (await update.ListPackagesAsync()).Single().Version);
        await AssertDoneAsync(update, await update.UndoAsync());
        Assert.IsEmpty(await update.ListPackagesAsync());
        Assert.IsEmpty(_packages.Applied.Last().Packages);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(() => update.UndoAsync())).Code);

        // A new set gets a new number, also after the undo.
        await AssertDoneAsync(update, await update.InstallPackageAsync(second, ["listen:7000"]));
        Assert.AreEqual(3, new PackageStore(State).ReadCurrentNumber());
    }

    [TestMethod]
    public async Task Remove_RunsASetWithoutThePackageAndCanDeleteItsData()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));

        await AssertDoneAsync(update, await update.RemovePackageAsync("sample.clock", deleteState: false));
        Assert.IsEmpty(await update.ListPackagesAsync());
        Assert.IsEmpty(_packages.DeletedStates);

        // The data stays until it is deleted, also when the package is gone.
        await AssertDoneAsync(update, await update.RemovePackageAsync("sample.clock", deleteState: true));
        Assert.AreEqual(("sample.clock", PackageEntry.FirstUser), _packages.DeletedStates.Single());
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(() => update.RemovePackageAsync("sample.other", deleteState: false))).Code);
    }

    [TestMethod]
    public async Task Remove_KeepsTheDataOfTheServiceOfTheImage()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));
        _packages.ImageVersion = "1.0.0";

        // The package has the user of the service of the image, whose data it is, and which runs again after the removal.
        UpdateState state = await WaitAsync(update, await update.RemovePackageAsync("sample.clock", deleteState: true));
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("sample.clock 1.0.0 of the image", state.Error ?? string.Empty);
        Assert.Contains("without deleting its data", state.Error ?? string.Empty);
        Assert.HasCount(1, await update.ListPackagesAsync(), "Nothing was removed.");
        Assert.IsEmpty(_packages.DeletedStates);

        await AssertDoneAsync(update, await update.RemovePackageAsync("sample.clock", deleteState: false));
        Assert.IsEmpty(await update.ListPackagesAsync());
    }

    [TestMethod]
    public async Task Remove_IsRefusedWhenOthersNeedThePackage()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));
        _packages.Errors.Add("PLAN001: sample.alarm uses sample.clock, which nobody offers.");

        UpdateState state = await WaitAsync(update, await update.RemovePackageAsync("sample.clock", deleteState: false));

        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("sample.alarm", state.Error ?? string.Empty);
        Assert.HasCount(1, await update.ListPackagesAsync());
    }

    [TestMethod]
    public async Task SetThatDoesNotWork_LeavesTheOldOne()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        _packages.Apply = static set => set.Packages.Length == 0 ? FakePackages.State(set, DeploymentResult.Done, null) : FakePackages.State(set, DeploymentResult.Undone, "sample.clock has failed: InvalidOperationException: the test") with { CrashReport = "crash-1" };
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        UpdateState state = await WaitAsync(update, await update.InstallPackageAsync(sha256, []));

        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("InvalidOperationException: the test", state.Error ?? string.Empty);
        Assert.Contains("crash-1", state.Error ?? string.Empty);
        Assert.AreEqual(0, new PackageStore(State).ReadCurrentNumber());
    }

    [TestMethod]
    public async Task SecondOperation_IsRefusedWhileOneRuns()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        var gate = new TaskCompletionSource();
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        // The service applies the stored set again when it starts: the gate holds only the installation.
        await update.ListPackagesAsync();
        _packages.ApplyGate = gate.Task;

        int first = await update.InstallPackageAsync(sha256, []);
        JsonRpcException busy = await Assert.ThrowsAsync<JsonRpcException>(() => update.CheckPackageAsync(sha256));
        Assert.AreEqual(UpdateErrorCodes.Busy, busy.Code);
        Assert.Contains($"operation {first}", busy.Message);

        gate.SetResult();
        await AssertDoneAsync(update, first);
    }

    [TestMethod]
    public async Task BrokenConnection_IsAskedAgain()
    {
        // System goes on with the set without its caller, so only its answer to a second call says which set runs.
        string sha256 = _devlink.Add(new TestPackage().Build());
        var failures = new Queue<int>([JsonRpcErrorCodes.Unavailable]);
        _packages.FailApply = set => set.Number == 1 && failures.TryDequeue(out int code) ? code : null;
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));

        Assert.AreEqual(2, _packages.Applied.Count(static set => set.Number == 1));
        Assert.AreEqual(1, new PackageStore(State).ReadCurrentNumber());
    }

    [TestMethod]
    public async Task SystemThatDoesNotAnswer_EndsTheOperationAndPutsTheOldSetBack()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        _packages.FailApply = static set => set.Number == 1 ? JsonRpcErrorCodes.Unavailable : null;
        await using TestMachine machine = await StartAsync(maxApplyWait: TimeSpan.FromMilliseconds(200));
        IUpdate update = machine.Open<IUpdate>();

        UpdateState state = await WaitAsync(update, await update.InstallPackageAsync(sha256, []));

        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("has not applied the set 1", state.Error ?? string.Empty);
        Assert.Contains("The old set runs again", state.Error ?? string.Empty);
        Assert.AreEqual(0, _packages.Applied.Last().Number);
        Assert.AreEqual(0, new PackageStore(State).ReadCurrentNumber());
    }

    [TestMethod]
    public async Task SystemBusyAtTheStart_IsAskedAgain()
    {
        // After a crash of melody.update in the middle of a change, System can still be busy with it.
        var store = new PackageStore(State);
        store.WriteSet(new PackageSet(PackageSet.KnownFormat, 4, 0, DateTimeOffset.UnixEpoch, "install sample.clock 1.2.0", []));
        store.WriteCurrent(4);
        string leftover = store.CreateTemporaryFolder();
        var failures = new Queue<int>([PackagesErrorCodes.Busy, PackagesErrorCodes.Busy]);
        _packages.FailApply = set => failures.TryDequeue(out int code) ? code : null;

        await using TestMachine machine = await StartAsync();
        await machine.Open<IUpdate>().ListPackagesAsync();

        Assert.AreEqual(4, _packages.Applied.Single().Number);
        Assert.IsFalse(Directory.Exists(leftover));
    }

    [TestMethod]
    public async Task SetThatDoesNotRunAgainAtTheStart_KeepsTheFoldersOfAllPackages()
    {
        // System may still run a set that was not stored: its folders must stay.
        var store = new PackageStore(State);
        var running = new PackageEntry("sample.clock", "1.3.0", new string('7', 64), PackageEntry.FirstUser, PackageSource.Pc, []);
        string folder = store.CreateTemporaryFolder();
        store.Keep(folder, running);
        string leftover = store.CreateTemporaryFolder();
        _packages.Apply = static set => FakePackages.State(set, DeploymentResult.Undone, "sample.other does not answer.");

        await using TestMachine machine = await StartAsync();
        await machine.Open<IUpdate>().ListPackagesAsync();

        Assert.IsTrue(Directory.Exists(store.GetFolder(running)));
        Assert.IsFalse(Directory.Exists(leftover), "Temporary files go in any case.");
    }

    [TestMethod]
    public async Task DamagedContent_IsRefusedAndLeavesNoFiles()
    {
        string sha256 = _devlink.Add(new TestPackage { Others = [new TestZipEntry { Name = "melody/app/broken.dll", Content = "x"u8.ToArray(), Crc = 1 }] }.Build());
        await using TestMachine machine = await StartAsync();

        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(sha256));

        Assert.AreEqual(UpdateErrorCodes.Refused, refused.Code);
        Assert.Contains("CRC-32", refused.Message);
        Assert.IsEmpty(FilesOf("tmp"));
        Assert.IsEmpty(FilesOf("packages"));
    }

    [TestMethod]
    public async Task PackageLargerThanTheFreeSpace_IsRefusedBeforeItIsCopied()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync(freeSpace: 1000);

        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(sha256));

        Assert.AreEqual(UpdateErrorCodes.Refused, refused.Code);
        Assert.Contains("free some space", refused.Message);
        Assert.IsEmpty(FilesOf("incoming"));
    }

    [TestMethod]
    public async Task CheckOfAnotherPackage_DeletesWhatTheFirstCheckHasLeft()
    {
        string first = _devlink.Add(new TestPackage().Build()), second = _devlink.Add(new TestPackage { Version = "1.3.0" }.Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        await update.CheckPackageAsync(first);
        string folder = Path.Combine(State, "packages", "sample.clock", $"1.2.0-{first}");
        Assert.IsTrue(Directory.Exists(folder));
        await update.CheckPackageAsync(second);

        Assert.IsFalse(Directory.Exists(folder));
        CollectionAssert.AreEqual(new[] { $"1.3.0-{second}" }, Directory.GetDirectories(Path.Combine(State, "packages", "sample.clock")).Select(Path.GetFileName).ToArray());
        CollectionAssert.AreEqual(new[] { $"{second}.nupkg" }, FilesOf("incoming"));
    }

    [TestMethod]
    public async Task InstallationAfterACheck_ExtractsNothingAgain()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await update.CheckPackageAsync(sha256);
        string marker = Path.Combine(State, "packages", "sample.clock", $"1.2.0-{sha256}", "marker");
        File.WriteAllText(marker, "checked");

        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));

        Assert.IsTrue(File.Exists(marker));
    }

    [TestMethod]
    public async Task CurrentThatCannotBeWritten_PutsTheOldSetBack()
    {
        // A folder in the place of the file: the rename fails, on Windows and on Linux with other exceptions.
        Directory.CreateDirectory(Path.Combine(State, "current", "in-the-way"));
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        UpdateState state = await WaitAsync(update, await update.InstallPackageAsync(sha256, []));

        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("the disk does not keep it", state.Error ?? string.Empty);
        Assert.AreEqual(0, _packages.Applied.Last().Number);
    }

    [TestMethod]
    public async Task FilesThatCannotBeDeleted_DoNotFailAnInstallation()
    {
        if (Environment.UserName == "root") Assert.Inconclusive("root deletes any file.");
        string locked = Path.Combine(State, "tmp", "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "file"), "x");
        Lock(locked, true);
        try
        {
            string sha256 = _devlink.Add(new TestPackage().Build());
            await using TestMachine machine = await StartAsync();
            IUpdate update = machine.Open<IUpdate>();

            await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, []));

            Assert.AreEqual(1, new PackageStore(State).ReadCurrentNumber());
            Assert.IsTrue(Directory.Exists(locked));
        }
        finally
        {
            Lock(locked, false);
        }
    }

    [TestMethod]
    public async Task UndoWhileAnInstallationRuns_IsRefusedBeforeItReadsAnything()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        var gate = new TaskCompletionSource();
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await update.ListPackagesAsync();
        _packages.ApplyGate = gate.Task;

        int install = await update.InstallPackageAsync(sha256, []);

        // Nothing is installed yet, so a read of the sets would answer that there is nothing to undo.
        Assert.AreEqual(UpdateErrorCodes.Busy, (await Assert.ThrowsAsync<JsonRpcException>(() => update.UndoAsync())).Code);
        gate.SetResult();
        await AssertDoneAsync(update, install);
    }

    [TestMethod]
    public async Task AcceptedRights_AreStoredAsThePackageAsksForThem()
    {
        // A wider name would let a later version ask for more without a question.
        _packages.Rights = [new RequestedRight("memory:512", PermissionLevel.Sensitive, "Uses up to 512 MiB of memory", true)];
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        await AssertDoneAsync(update, await update.InstallPackageAsync(sha256, ["memory:2048"]));

        var store = new PackageStore(State);
        CollectionAssert.AreEqual(new[] { "memory:512" }, store.ReadSet(store.ReadCurrentNumber()).Packages.Single().Accepted);
    }

    [TestMethod]
    public async Task Start_AppliesTheStoredSetAgain()
    {
        var store = new PackageStore(State);
        var set = new PackageSet(PackageSet.KnownFormat, 4, 0, DateTimeOffset.UnixEpoch, "install sample.clock 1.2.0", []);
        store.WriteSet(set);
        store.WriteCurrent(4);
        string leftover = store.CreateTemporaryFolder();

        await using TestMachine machine = await StartAsync();
        await machine.Open<IUpdate>().ListPackagesAsync();

        Assert.AreEqual(4, _packages.Applied.Single().Number);
        Assert.IsFalse(Directory.Exists(leftover), "What an interrupted installation has left is gone.");
    }

    [TestMethod]
    public async Task MachineWithoutItsDisk_DoesNotPretendToHaveNoPackages()
    {
        _packages.Info = _packages.Info with { IsStored = false };
        await using TestMachine machine = await StartAsync();

        Assert.AreEqual(UpdateErrorCodes.NoDisk, (await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().ListPackagesAsync())).Code);
        Assert.IsEmpty(_packages.Applied);
    }

    [TestMethod]
    public async Task RescueMode_InstallsNothingAndStoresAnUndoForTheNextStart()
    {
        var store = new PackageStore(State);
        store.WriteSet(new PackageSet(PackageSet.KnownFormat, 1, 0, DateTimeOffset.UnixEpoch, "install sample.clock 1.2.0", []));
        store.WriteCurrent(1);
        _packages.Info = _packages.Info with { RunsPackages = false };
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        Assert.AreEqual(JsonRpcErrorCodes.WrongState, (await Assert.ThrowsAsync<JsonRpcException>(() => update.CheckPackageAsync(sha256))).Code);
        await AssertDoneAsync(update, await update.UndoAsync());

        Assert.AreEqual(0, new PackageStore(State).ReadCurrentNumber());
        Assert.IsEmpty(_packages.Applied);
    }

    [TestMethod]
    [DataRow("extracted", 0, false)]
    [DataRow("stored", 0, false)]
    [DataRow("applied", 0, true)]
    [DataRow("named", 1, true)]
    public async Task TestStop_HoldsAChangeAfterItsStep(string step, int current, bool isApplied)
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (TestMachine machine = await StartAsync(testStop: step, output: line =>
        {
            if (line.Contains($"stops after the step '{step}'", StringComparison.Ordinal)) stopped.TrySetResult();
        }))
        {
            await machine.Open<IUpdate>().InstallPackageAsync(sha256, []);
            await stopped.Task.WaitAsync(s_timeout);
        }

        // A test cuts the power there: nothing after the step has happened.
        Assert.AreEqual(current, new PackageStore(State).ReadCurrentNumber());
        Assert.AreEqual(step != "extracted", File.Exists(Path.Combine(State, PackageLayout.GetSetPath(1))));
        Assert.AreEqual(isApplied, _packages.Applied.Any(static set => set.Number == 1));
    }

    [TestMethod]
    public async Task PackageFromThePc_IsRefusedByAReleaseAndWithStrict()
    {
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using (TestMachine machine = await StartAsync(strict: true))
        {
            JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(sha256));
            Assert.AreEqual(UpdateErrorCodes.Refused, refused.Code);
            Assert.Contains("it is not signed", refused.Message);
            Assert.Contains("melody.update:strict is 1", refused.Message);
        }

        _packages.Info = _packages.Info with { IsDevelopment = false };
        await using (TestMachine machine = await StartAsync())
        {
            Assert.Contains("it is a release image", (await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(sha256))).Message);
        }
    }

    [TestMethod]
    public async Task PackageOfATrustedOwner_HasItsSource()
    {
        _packages.Info = _packages.Info with { IsDevelopment = false, Trust = new ImageTrust { Owners = [new TrustedOwner("XenoAtom", PermissionLevel.Sensitive)], Certificates = [TestNuGetSigner.CertificateSha256] } };
        string trusted = _devlink.Add(TestNuGetSigner.Sign(new TestPackage().Build(), ["Somebody", "XenoAtom"]));
        string stranger = _devlink.Add(TestNuGetSigner.Sign(new TestPackage { Version = "1.3.0" }.Build(), ["Somebody"]));
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        Assert.AreEqual("nuget.org/XenoAtom", (await update.CheckPackageAsync(trusted)).Source);
        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => update.CheckPackageAsync(stranger));
        Assert.Contains("(Somebody) are not trusted", refused.Message);
        Assert.Contains("XenoAtom (Sensitive)", refused.Message);
    }

    [TestMethod]
    public async Task OwnerTrustedWithLess_FallsBackToThePcInADevelopmentImage()
    {
        _packages.Info = _packages.Info with { Trust = new ImageTrust { Owners = [new TrustedOwner("XenoAtom", PermissionLevel.Normal)], Certificates = [TestNuGetSigner.CertificateSha256] } };
        string sha256 = _devlink.Add(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"]));
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        _packages.Errors.Add("PLAN011: sample.clock asks for listen:7000 (Sensitive), and the image trusts XenoAtom with Normal.");

        PackageCheck check = await update.CheckPackageAsync(sha256);

        Assert.AreEqual(PackageSource.Pc, check.Source);
        Assert.AreEqual(PackageSource.Pc, _packages.Checked.Last().Find("sample.clock")!.Source);
    }

    [TestMethod]
    public async Task FileThatIsNotAPackage_IsRefusedWithTheReason()
    {
        string sha256 = _devlink.Add(new TestPackage { NuspecId = "Other" }.Build());
        await using TestMachine machine = await StartAsync();

        JsonRpcException refused = await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(sha256));

        Assert.AreEqual(UpdateErrorCodes.Refused, refused.Code);
        Assert.Contains("is not a package that this machine can install: Its .nuspec has the id 'Other'", refused.Message);
    }

    [TestMethod]
    public async Task MissingFile_IsNotFound()
    {
        await using TestMachine machine = await StartAsync();

        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync(new string('0', 64)))).Code);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, (await Assert.ThrowsAsync<JsonRpcException>(() => machine.Open<IUpdate>().CheckPackageAsync("../etc"))).Code);
    }

    [TestMethod]
    public async Task Image_IsWrittenByAndTriedBySystem()
    {
        (string json, string sha256) = AddImage();
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        UpdateState state = await WaitAsync(update, await update.InstallImageAsync(new ImageFiles(json, null)));

        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
        Assert.AreEqual(UpdateSteps.Restarting, state.Step);
        Assert.IsTrue(state.NeedsConfirmation);
        Assert.AreEqual(new ImageFiles(json, null), _packages.WrittenImages.Single());
        Assert.IsTrue(_packages.Trials.Single(), "The new copy waits for the PC.");
        CollectionAssert.Contains(_devlink.Opened.ToArray(), sha256);
    }

    [TestMethod]
    public async Task Installation_OnADisk_IsAnOperationOfSystem()
    {
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        await update.ListPackagesAsync();
        var gate = new TaskCompletionSource();
        _packages.ApplyGate = gate.Task;

        int operation = await update.InstallToDiskAsync("/dev/nvme0n1");
        JsonRpcException busy = await Assert.ThrowsAsync<JsonRpcException>(() => update.InstallToDiskAsync("/dev/sdb"));
        Assert.AreEqual(UpdateErrorCodes.Busy, busy.Code);
        Assert.Contains($"operation {operation} (install the system on /dev/nvme0n1)", busy.Message);
        gate.SetResult();

        UpdateState state = await WaitAsync(update, operation);
        Assert.AreEqual(new UpdateState(operation, "install the system on /dev/nvme0n1", DeploymentResult.Done, UpdateSteps.Done, 100, false, null), state);
        Assert.AreEqual("/dev/nvme0n1", _packages.InstalledDisks.Single());
        Assert.IsEmpty(_packages.Trials, "The machine does not restart before the stick is out.");

        _packages.InstallWarning = "The firmware has not taken the entry.";
        state = await WaitAsync(update, await update.InstallToDiskAsync("/dev/nvme0n1"));
        Assert.AreEqual((DeploymentResult.Done, "The firmware has not taken the entry."), (state.Result, state.Warning));

        _packages.Error = new JsonRpcException(JsonRpcErrorCodes.WrongState, "/dev/nvme0n1 stays as it is: a system of Melody is on it.");
        state = await WaitAsync(update, await update.InstallToDiskAsync("/dev/nvme0n1"));
        Assert.AreEqual((DeploymentResult.Undone, _packages.Error.Message, null), (state.Result, state.Error, state.Warning));
        foreach (string disk in (string[])["", new string('x', 1000)]) Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, (await Assert.ThrowsAsync<JsonRpcException>(() => update.InstallToDiskAsync(disk))).Code);
    }

    [TestMethod]
    public async Task Image_NeedsASignatureOfATrustedKeyWithStrict()
    {
        (string json, _) = AddImage();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _packages.Info = _packages.Info with { Trust = new ImageTrust { ImageKeys = [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())] } };
        await using TestMachine machine = await StartAsync(strict: true);
        IUpdate update = machine.Open<IUpdate>();

        Assert.Contains("not signed", (await Assert.ThrowsAsync<JsonRpcException>(() => update.InstallImageAsync(new ImageFiles(json, null)))).Message);
        Assert.AreEqual(UpdateErrorCodes.Refused, (await Assert.ThrowsAsync<JsonRpcException>(() => update.InstallImageAsync(new ImageFiles(json, ImageSignature.Sign(Encoding.UTF8.GetBytes(json), other))))).Code);
        Assert.IsEmpty(_packages.WrittenImages);

        string signature = ImageSignature.Sign(Encoding.UTF8.GetBytes(json), key);
        await AssertDoneAsync(update, await update.InstallImageAsync(new ImageFiles(json, signature)));
        Assert.AreEqual(signature, _packages.WrittenImages.Single().Signature, "System checks it again.");
    }

    [TestMethod]
    public async Task ConfirmAndCopies_GoToSystem()
    {
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();

        await update.ConfirmAsync();
        await update.RollBackImageAsync();

        Assert.AreEqual(1, _packages.Confirmations);
        Assert.IsTrue(_packages.Trials.Single());
        Assert.AreEqual("A", (await update.GetSystemAsync()).Running);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsAsync<JsonRpcException>(async () => { await foreach (UpdateState _ in update.WatchAsync(-1)) { } })).Code);
    }

    [TestMethod]
    [DataRow(JsonRpcErrorCodes.WrongState, JsonRpcErrorCodes.WrongState)]
    [DataRow(PackagesErrorCodes.Busy, UpdateErrorCodes.Busy)]
    [DataRow(PackagesErrorCodes.Refused, UpdateErrorCodes.Refused)]
    [DataRow(PackagesErrorCodes.CopyFailed, JsonRpcErrorCodes.WrongState, DisplayName = "Not NoDisk, which has the same number")]
    public async Task ErrorOfSystem_ReachesTheCaller_WithItsMessage(int code, int expected)
    {
        const string Message = "The boot loader did not start this system, so there are no two copies of it on the disk.";
        string sha256 = _devlink.Add(new TestPackage().Build());
        await using TestMachine machine = await StartAsync();
        IUpdate update = machine.Open<IUpdate>();
        _packages.Error = new JsonRpcException(code, Message);

        foreach (Func<Task> call in new Func<Task>[] { () => update.GetSystemAsync(), () => update.RollBackImageAsync(), () => update.ConfirmAsync(), () => update.CheckPackageAsync(sha256) })
        {
            JsonRpcException error = await Assert.ThrowsAsync<JsonRpcException>(call);
            Assert.AreEqual((expected, Message), (error.Code, error.Message));
        }
    }

    private (string Json, string Sha256) AddImage()
    {
        string os = _devlink.Add("the OS"u8.ToArray()), kernel = _devlink.Add("the kernel"u8.ToArray()), initramfs = _devlink.Add("the initramfs"u8.ToArray());
        var info = new SystemImageInfo(SystemImageInfo.CurrentFormat, "1.1.0", "g2", "x64", "console=ttyS0 melody.install=auto", new SystemImageFile(6, os), new SystemImageFile(10, kernel), new SystemImageFile(13, initramfs));
        return (Encoding.UTF8.GetString(info.ToJson()), os);
    }

    private Task<TestMachine> StartAsync(bool strict = false, long freeSpace = long.MaxValue, TimeSpan? maxApplyWait = null, string? testStop = null, Action<string>? output = null) => TestMachine.StartAsync(
        new TestMachineOptions
        {
            Provide = [_packages, _devlink],
            StateDirectory = State,
            Settings = new Dictionary<string, string> { [UpdateService.StrictSetting] = strict ? "1" : "0", [UpdateService.TestStopSetting] = testStop ?? string.Empty },
            Output = output,
        },
        context => new UpdateService(context, context.Melody.Open<IPackages>(), context.Melody.Open<IDevlink>())
        {
            OpenDescriptor = _devlink.Open,
            FreeSpace = _ => freeSpace,
            RetryDelay = TimeSpan.FromMilliseconds(10),
            MaxApplyWait = maxApplyWait ?? s_timeout,
        });

    private string[] FilesOf(string folder) => [.. Directory.EnumerateFileSystemEntries(Path.Combine(State, folder)).Select(Path.GetFileName).OfType<string>()];

    /// <summary>Makes the files of a folder impossible to delete for an ordinary user, or possible again.</summary>
    private static void Lock(string folder, bool locked)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (string file in Directory.GetFiles(folder)) File.SetAttributes(file, locked ? FileAttributes.ReadOnly : FileAttributes.Normal);
        }
        else
        {
            File.SetUnixFileMode(folder, locked ? UnixFileMode.UserRead | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task AssertDoneAsync(IUpdate update, int operation)
    {
        UpdateState state = await WaitAsync(update, operation);
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
    }

    private static async Task<UpdateState> WaitAsync(IUpdate update, int operation)
    {
        using var cancellation = new CancellationTokenSource(s_timeout);
        UpdateState? last = null;
        await foreach (UpdateState state in update.WatchAsync(operation, cancellation.Token)) last = state;
        return last ?? throw new AssertFailedException($"The operation {operation} has given no state.");
    }
}
