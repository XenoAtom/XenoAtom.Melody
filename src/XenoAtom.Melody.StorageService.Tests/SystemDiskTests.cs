// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>A disk with room for two copies of the system. The rules that protect the data of a person are the same as in <see cref="DiskPreparerTests"/>.</summary>
[TestClass]
public sealed class SystemDiskTests
{
    private const long MiB = FakeMachine.MiB, Size = 4096 * MiB, SmallestSize = (256 + (2 * 1024) + 1024 + 2) * MiB;

    private readonly FakeMachine _machine = new();

    [TestMethod]
    [DataRow(false, DisplayName = "Blank disk")]
    [DataRow(true, DisplayName = "Disk with the data of another system")]
    public async Task Disk_GetsFourPartitions(bool hasData)
    {
        string disk = _machine.AddDisk("nvme0n1", Size);
        if (hasData) _machine.Write(disk, 510, 0x55, 0xAA);
        Assert.IsFalse(GetInfo(disk).HasSystemPartitions);
        await PrepareAsync(disk, erase: hasData);

        GptInspectionResult table = _machine.ReadTable(disk);
        Assert.IsTrue(table is { PrimaryHeaderValid: true, BackupHeaderValid: true, HasStandaloneMelodyOsLayout: true, HasMelodyLayout: true });
        CollectionAssert.AreEqual(new[] { (1L, 256L), (257L, 1024L), (1281L, 1024L), (2305L, 1790L) }, table.Partitions.Select(static partition => ((long)partition.FirstLba * 512 / MiB, (long)partition.SizeBytes / MiB)).ToArray());
        CollectionAssert.AreEqual(new[] { 0UL, 1UL << 60, 1UL << 60, 0UL }, table.Partitions.Select(static partition => partition.Attributes).ToArray());
        Assert.AreEqual(GptDiskFormatter.EfiSystemPartitionTypeGuid, table.Partitions[0].TypeGuid);
        CollectionAssert.AreEqual(new[]
        {
            "mkfs.fat -F 32 -s 1 -n MELODYEFI --offset 2048 /dev/nvme0n1 262144",
            $"mke2fs -t ext4 -F -L MelodyData -q -E offset={2305 * MiB},nodiscard /dev/nvme0n1 {1790 * 1024}k",
        }, _machine.Commands);
        Assert.IsTrue(GetInfo(disk) is { HasSystemPartitions: true, Content: DiskContent.Melody });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiskThatIsReadyForASystem_IsNeverPreparedAgain(bool withSystem)
    {
        // It can have a system since then, and only who writes one can tell.
        string disk = _machine.AddDisk("sda", Size);
        await PrepareAsync(disk, erase: true);
        foreach (bool erase in (bool[])[false, true]) await AssertProtectedAsync(disk, "a system of Melody is on it", new PrepareOptions(erase) { WithSystem = withSystem, Id = GetInfo(disk).Id });
    }

    [TestMethod]
    public async Task DiskWithData_IsOnlyErasedWhenAsked()
    {
        string other = _machine.AddDisk("sda", Size), melody = _machine.AddDisk("sdb", Size), hidden = _machine.AddDisk("sdc", Size);
        _machine.Write(other, 510, 0x55, 0xAA);
        await new DiskPreparer(_machine).PrepareAsync(_machine.ReadDisks(), _machine.ReadDisks().Find(melody)!, new PrepareOptions(EraseExisting: true), static _ => { }, default);
        _machine.Write(hidden, Size - 1, 1);
        foreach (string disk in (string[])[other, melody, hidden]) await AssertProtectedAsync(disk, "it has data", CreateOptions(disk, erase: false));
    }

    [TestMethod]
    public async Task DiskThatRunsMelody_IsNeverPartitioned()
    {
        string disk = AddRunningDisk(100 * MiB);
        foreach (bool erase in (bool[])[false, true]) await AssertProtectedAsync(disk, "Melody runs from it", CreateOptions(disk, erase));

        // Nor any other one while nobody knows from which it runs.
        string other = _machine.AddDisk("sdb", Size);
        _machine.System = default;
        await AssertProtectedAsync(other, "it could be this one", CreateOptions(other, erase: true));
    }

    [TestMethod]
    public async Task DamagedTable_IsNoReasonToFormat()
    {
        string disk = _machine.AddDisk("sda", Size);
        await PrepareAsync(disk, erase: true);
        _machine.Damage(disk, 1024 + 20);
        await AssertProtectedAsync(disk, "its partition table is damaged", CreateOptions(disk, erase: true));
    }

    [TestMethod]
    public async Task DiskThatIsTooSmall_StaysAsItIs()
    {
        string small = _machine.AddDisk("sda", SmallestSize - MiB);
        await AssertProtectedAsync(small, "it has 3329 MiB, and Melody needs 3330", CreateOptions(small, erase: true));
        await PrepareAsync(_machine.AddDisk("sdb", SmallestSize), erase: true);
    }

    [TestMethod]
    public async Task LargeSystem_GetsMoreRoom()
    {
        // 700 MiB of an image that fills its partition, and the running boot partition has room for larger kernels.
        AddRunningDisk(700 * MiB, bootBytes: 300 * MiB);
        string disk = _machine.AddDisk("sdb", 8192 * MiB);
        await PrepareAsync(disk, erase: true);
        CollectionAssert.AreEqual(new[] { 300L, 1400L, 1400L }, _machine.ReadTable(disk).Partitions.Take(3).Select(static partition => (long)partition.SizeBytes / MiB).ToArray());

        string small = _machine.AddDisk("sdc", SmallestSize);
        await AssertProtectedAsync(small, "and Melody needs 4126", CreateOptions(small, erase: true));
    }

    [TestMethod]
    [DataRow("mkfs.fat")]
    [DataRow("mke2fs")]
    public async Task InterruptedPreparation_LeavesADiskThatAPersonCanEraseAgain(string program)
    {
        string disk = _machine.AddDisk("sda", Size);
        _machine.Program = (name, _) => Task.FromResult(name == program ? $"{name} was killed" : null);
        PreparationFailedException failure = await Assert.ThrowsExactlyAsync<PreparationFailedException>(() => PrepareAsync(disk, erase: true));
        Assert.Contains($"{program} was killed", failure.Message);

        // Neither PID 1 nor an installation takes it for a disk of Melody.
        GptInspectionResult table = _machine.ReadTable(disk);
        Assert.IsTrue(table is { PrimaryHeaderValid: true, BackupHeaderValid: true, HasStandaloneMelodyOsLayout: false, HasMelodyLayout: false, MelodyDataPartition: null });
        Assert.IsTrue(GetInfo(disk) is { HasSystemPartitions: false, Content: DiskContent.Other });

        _machine.Program = null;
        await AssertProtectedAsync(disk, "it has data", CreateOptions(disk, erase: false));
        await PrepareAsync(disk, erase: true);
        Assert.IsTrue(_machine.ReadTable(disk).HasStandaloneMelodyOsLayout);
    }

    [TestMethod]
    [DataRow("exchanged", DisplayName = "Another disk of the same size got its name")]
    [DataRow("counted", DisplayName = "Another disk got its name and its number")]
    [DataRow("table", DisplayName = "Somebody has partitioned it")]
    public async Task DiskThatHasChangedSinceTheQuestion_StaysAsItIs(string change)
    {
        string disk = _machine.AddDisk("sda", Size);
        string? chosen = GetInfo(disk).Id;
        Assert.AreEqual(chosen, GetInfo(disk).Id);
        switch (change)
        {
            case "exchanged": _machine.Exchange(disk, Size); break;
            case "counted": _machine.Change(disk, static facts => facts with { Sequence = facts.Sequence + 1 }); break;
            case "table":
                using (OpenedDevice opened = _machine.OpenToRead(disk)) TestTable.Create(opened.Stream, Size, "Windows", "Photos");
                break;
        }
        await AssertProtectedAsync(disk, "it is not the disk anymore that was chosen", new PrepareOptions(EraseExisting: true) { WithSystem = true, Id = chosen });
    }

    [TestMethod]
    public async Task DiskThatWasExchangedBeforeItsPartitionsGetTheirNames_StaysAsItIs()
    {
        string disk = _machine.AddDisk("sda", Size);
        string before = "";
        _machine.Program = (name, _) =>
        {
            if (name == "mke2fs") _machine.BeforeOpenAlone = () =>
            {
                _machine.BeforeOpenAlone = null;
                _machine.Exchange(disk, Size);
                before = _machine.GetHash(disk);
            };
            return Task.FromResult<string?>(null);
        };
        PreparationFailedException failure = await Assert.ThrowsExactlyAsync<PreparationFailedException>(() => PrepareAsync(disk, erase: true));
        Assert.Contains("is not the disk anymore that was checked", failure.Message);
        Assert.AreEqual(before, _machine.GetHash(disk));
    }

    [TestMethod]
    public void TwoDisksWithTheSameName_HaveTwoIds()
    {
        string first = _machine.AddDisk("sda", Size, model: "SSD"), second = _machine.AddDisk("sdb", Size, model: "SSD");
        Assert.AreNotEqual(GetInfo(first).Id, GetInfo(second).Id);
    }

    [TestMethod]
    public async Task Service_NeedsTheIdOfTheDisk()
    {
        string disk = _machine.AddDisk("sda", Size);
        await using TestMachine machine = await TestMachine.StartAsync(new TestMachineOptions { Provide = [new FakeDevices { Entries = _machine.Entries }] }, context => new StorageService(context, context.Time, context.Melody.Open<IDevices>()) { Machine = _machine });
        IStorage storage = machine.Open<IStorage>();
        string before = _machine.GetHash(disk);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, (await FailAsync(null)).Code);
        JsonRpcException refused = await FailAsync("another");
        Assert.AreEqual(StorageErrorCodes.DiskProtected, refused.Code);
        Assert.Contains("it is not the disk anymore that was chosen", refused.Message);
        Assert.AreEqual(before, _machine.GetHash(disk));

        await foreach (PrepareProgress _ in storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: true) { WithSystem = true, Id = (await storage.ListDisksAsync()).Single().Id })) { }
        Assert.IsTrue((await storage.ListDisksAsync()).Single().HasSystemPartitions);

        Task<JsonRpcException> FailAsync(string? id) => Assert.ThrowsExactlyAsync<JsonRpcException>(async () =>
        {
            await foreach (PrepareProgress _ in storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: true) { WithSystem = true, Id = id })) { }
        });
    }

    /// <summary>Adds the stick from which Melody runs.</summary>
    /// <param name="imageBytes">The size of the image that runs, which is also the one of its partition.</param>
    /// <param name="bootBytes">The size of the boot partition.</param>
    private string AddRunningDisk(long imageBytes, long bootBytes = 256 * MiB)
    {
        string disk = _machine.AddDisk("sda", Size);
        GptPartitionRecord[] partitions = GptDiskFormatter.CreateSystemPartitions(Size, bootBytes, imageBytes, Architecture.X64)!;
        using (OpenedDevice opened = _machine.OpenToRead(disk)) GptDiskFormatter.WriteTable(opened.Stream, Size, Guid.NewGuid(), partitions, areNew: true);
        foreach (GptPartitionRecord partition in partitions) _machine.AddPartition(disk, $"sda{partition.PartitionNumber}", (long)partition.FirstLba * 512, (long)partition.SizeBytes);

        // The superblock of EROFS: its magic number, blocks of 2^12 bytes, and their count.
        _machine.Write("/dev/sda2", 1024, 0xE2, 0xE1, 0xF5, 0xE0);
        _machine.Write("/dev/sda2", 1024 + 12, 12);
        _machine.Write("/dev/sda2", 1024 + 36, BitConverter.GetBytes((uint)(imageBytes / 4096)));
        _machine.RunFrom("/dev/sda2");
        return disk;
    }

    private DiskInfo GetInfo(string disk) => _machine.ReadDisks().Find(disk)!.ToInfo();

    private PrepareOptions CreateOptions(string disk, bool erase) => new(erase) { WithSystem = true, Id = GetInfo(disk).Id };

    private Task PrepareAsync(string disk, bool erase)
    {
        DiskList disks = _machine.ReadDisks();
        return new DiskPreparer(_machine).PrepareAsync(disks, disks.Find(disk)!, CreateOptions(disk, erase), static _ => { }, default);
    }

    /// <summary>Tests that nothing was written, and that the reason was told.</summary>
    private async Task AssertProtectedAsync(string disk, string reason, PrepareOptions options)
    {
        string before = _machine.GetHash(disk);
        int commands = _machine.Commands.Count;
        DiskList disks = _machine.ReadDisks();
        DiskProtectedException exception = await Assert.ThrowsExactlyAsync<DiskProtectedException>(() => new DiskPreparer(_machine).PrepareAsync(disks, disks.Find(disk)!, options, static _ => { }, default));
        Assert.Contains(reason, exception.Message);
        Assert.AreEqual(before, _machine.GetHash(disk));
        Assert.HasCount(commands, _machine.Commands);
    }
}
