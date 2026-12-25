// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class LinuxPackagesMachineTests
{
    [TestMethod]
    public void ASystemWithoutBootLoader_HasNoOtherCopy()
    {
        string root = CreateFolder();
        try
        {
            var machine = new LinuxPackagesMachine(BootConfig.Parse("quiet"), "dev-1", new GenerationStore(root), root, isStored: true, reboot: () => { });

            var failure = Assert.ThrowsExactly<JsonRpcException>(() => machine.GetCopies());
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, failure.Code);
            failure = Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.InstallToDiskAsync("/dev/nvme0n1", settings: null, static _ => Task.CompletedTask, CancellationToken.None)).GetAwaiter().GetResult();
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, failure.Code);
            Assert.Contains("no two copies", failure.Message);
            Assert.IsNull(machine.WaitingTrial);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("quiet", null, false)]
    [DataRow("quiet", "dev-1", true)]
    [DataRow("quiet", "dev-2", false)]
    [DataRow("melody.copy=B melody.esp=11111111-2222-3333-4444-555555555555", null, false)]
    [DataRow("melody.copy=B,trial melody.esp=11111111-2222-3333-4444-555555555555", null, true)]
    public void StartThatPid1OnlyTries_IsOnTrial(string parameters, string? pending, bool isOnTrial)
    {
        string root = CreateFolder();
        try
        {
            var generations = new GenerationStore(root);
            generations.SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = "dev-1", PendingGenerationId = pending });
            var machine = new LinuxPackagesMachine(BootConfig.Parse(parameters), "dev-1", generations, root, isStored: true, reboot: () => { });
            Assert.AreEqual(isOnTrial, machine.IsOnTrial);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void DeleteState_DeletesOnlyAFolderOfTheUser()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        string root = CreateFolder();
        try
        {
            int user = (int)LinuxProcess.GetUid();
            var machine = new LinuxPackagesMachine(BootConfig.Parse("quiet"), "dev-1", new GenerationStore(root), root, isStored: true, reboot: () => { });
            Directory.CreateDirectory(Path.Combine(root, "sample.zone", "data"));
            File.WriteAllText(Path.Combine(root, "sample.zone", "data", "state.json"), "{}");
            string kept = Directory.CreateDirectory(Path.Combine(root, "kept")).FullName;
            File.WriteAllText(Path.Combine(kept, "file"), "kept");
            Directory.CreateSymbolicLink(Path.Combine(root, "sample.link"), kept);

            Assert.Throws<UnauthorizedAccessException>(() => machine.DeleteState("sample.zone", user + 1));
            Assert.IsTrue(Directory.Exists(Path.Combine(root, "sample.zone")));
            Assert.Throws<UnauthorizedAccessException>(() => machine.DeleteState("sample.link", user));
            Assert.IsTrue(File.Exists(Path.Combine(kept, "file")));

            Assert.IsTrue(machine.DeleteState("sample.zone", user));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "sample.zone")));
            Assert.IsFalse(machine.DeleteState("sample.zone", user));
            CollectionAssert.AreEquivalent(new[] { "kept", "sample.link" }, Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).ToArray());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string CreateFolder() => Directory.CreateTempSubdirectory("melody-packages-machine-").FullName;
}
