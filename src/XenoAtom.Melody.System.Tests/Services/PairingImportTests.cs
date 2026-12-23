// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The way of the pairing from the first partition of a stick to <c>/melody</c>. Both are folders here.</summary>
[TestClass]
public sealed class PairingImportTests
{
    private static readonly string PcKey = new('a', 64);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-pairing-").FullName;

    private string OnPartition => Path.Combine(_root, "esp", SystemDiskLayout.PairingFile);

    private string Installed => Path.Combine(_root, "melody", PairingFile.FileName);

    [TestInitialize]
    public void Create()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OnPartition)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Installed)!);
    }

    [TestCleanup]
    public void Delete() => Directory.Delete(_root, recursive: true);

    private void Run(bool isStored = true)
    {
        using var esp = new EspVolume(Path.Combine(_root, "esp"));
        PairingImport.Run(esp, Installed, isStored);
    }

    [TestMethod]
    public void PartitionWithoutAPairing_ChangesNothing()
    {
        Run();
        Assert.IsFalse(File.Exists(Installed));

        byte[] installed = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(Installed, installed);
        Run();
        CollectionAssert.AreEqual(installed, File.ReadAllBytes(Installed));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NewPairing_IsMoved_AndOnlyRootCanReadIt(bool hasOther)
    {
        // Another machine key: somebody has made the stick again, or has installed the disk again.
        if (hasOther) File.WriteAllBytes(Installed, PairingFile.Create("old-pc", PcKey).ToJson());
        byte[] content = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(OnPartition, content);
        Run();
        CollectionAssert.AreEqual(content, File.ReadAllBytes(Installed));
        Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(OnPartition)!), "The key of the machine is still on the partition that everybody can read.");
        Assert.HasCount(1, Directory.GetFiles(Path.GetDirectoryName(Installed)!));
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Installed));
    }

    [TestMethod]
    public void AnotherPcWithTheSameMachine_ReplacesTheFirstOne()
    {
        PairingFile first = PairingFile.Create("lab-pc", PcKey);
        File.WriteAllBytes(Installed, first.ToJson());
        byte[] content = (first with { PcKey = new('b', 64) }).ToJson();
        File.WriteAllBytes(OnPartition, content);
        Run();
        CollectionAssert.AreEqual(content, File.ReadAllBytes(Installed));
    }

    // The power has failed between the two steps, or /melody was in memory at the first start.
    [TestMethod]
    public void PairingThatIsKnown_IsOnlyDeletedFromThePartition()
    {
        byte[] content = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(OnPartition, content);
        File.WriteAllBytes(Installed, content);
        DateTime written = File.GetLastWriteTimeUtc(Installed).AddDays(-1);
        File.SetLastWriteTimeUtc(Installed, written);
        Run();
        Assert.IsFalse(File.Exists(OnPartition));
        Assert.AreEqual(written, File.GetLastWriteTimeUtc(Installed), "It was written again.");
    }

    [TestMethod]
    public void MachineInMemory_KeepsTheFileOnThePartition()
    {
        byte[] content = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(OnPartition, content);
        Run(isStored: false);
        CollectionAssert.AreEqual(content, File.ReadAllBytes(Installed));
        CollectionAssert.AreEqual(content, File.ReadAllBytes(OnPartition), "The next start would not be paired any more.");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{ \"format\": 1 ")]
    [DataRow("{ \"format\": 2 }")]
    [DataRow(null)]
    public void DamagedFile_DoesNotReplaceThePairing(string? text)
    {
        byte[] installed = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(Installed, installed);
        File.WriteAllText(OnPartition, text ?? new string(' ', PairingFile.MaxLength + 1));
        Run();
        CollectionAssert.AreEqual(installed, File.ReadAllBytes(Installed));
        Assert.IsTrue(File.Exists(OnPartition));
    }

    [TestMethod]
    public void DamagedInstalledFile_IsReplaced()
    {
        File.WriteAllText(Installed, "{");
        byte[] content = PairingFile.Create("lab-pc", PcKey).ToJson();
        File.WriteAllBytes(OnPartition, content);
        Run();
        CollectionAssert.AreEqual(content, File.ReadAllBytes(Installed));
        Assert.IsFalse(File.Exists(OnPartition));
    }
}
