// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>The rules that protect the data of a person. Each one has a test that fails without it.</summary>
[TestClass]
public sealed class DiskPreparerTests
{
    private const long MiB = FakeMachine.MiB, BootOffset = MiB, DataOffset = 65 * MiB, DataBytes = FakeMachine.Size - DataOffset - MiB;

    private readonly FakeMachine _machine = new();
    private readonly List<PrepareProgress> _progress = [];
    private Action<PrepareProgress>? _onProgress;

    [TestMethod]
    public async Task BlankDisk_GetsBothPartitionsAndFileSystems()
    {
        string disk = _machine.AddDisk("sda");
        await PrepareAsync(disk);

        GptInspectionResult table = _machine.ReadTable(disk);
        Assert.IsTrue(table is { PrimaryHeaderValid: true, BackupHeaderValid: true, HasMelodyLayout: true });
        Assert.AreEqual((BootOffset, 64 * MiB), GetPlace(table.Partitions[0]));
        Assert.AreEqual((DataOffset, DataBytes), GetPlace(table.Partitions[1]));
        CollectionAssert.AreEqual(new[]
        {
            "mkfs.fat -F 32 -s 1 -n MELODYEFI --offset 2048 /dev/sda 65536",
            // It must never tell the disk to forget its content, because that could reach the partition table.
            $"mke2fs -t ext4 -F -L MelodyData -q -E offset={DataOffset},nodiscard /dev/sda {DataBytes / 1024}k",
        }, _machine.Commands);

        // Each step goes from 0 to 100, one after the other.
        CollectionAssert.AreEqual(new[] { PrepareSteps.Checking, PrepareSteps.Partitioning, PrepareSteps.Formatting }, _progress.Select(static item => item.Step).Distinct().ToArray());
        Assert.IsTrue(_progress.GroupBy(static item => item.Step).All(static step => step.First().Percent == 0 && step.Zip(step.Skip(1)).All(static pair => pair.First.Percent < pair.Second.Percent)));
        Assert.IsTrue(_progress.All(static item => item.Percent is >= 0 and <= 100));

        // What was just created is data for the next call.
        await AssertProtectedAsync(disk, "it has the partitions of Melody, with data");
    }

    [TestMethod]
    [DataRow("mbr", DisplayName = "Partitions of another system")]
    [DataRow("gpt", DisplayName = "Partitions of another system, with the new kind of table")]
    [DataRow("ext4", DisplayName = "A file system without a partition")]
    [DataRow("fat", DisplayName = "A USB stick")]
    public async Task Rule1_DiskWithData_IsOnlyErasedWhenAsked(string content)
    {
        string disk = _machine.AddDisk("sda");
        switch (content)
        {
            case "mbr":
                _machine.Write(disk, 446, 0x80, 0, 2, 0, 0x83);
                _machine.Write(disk, 510, 0x55, 0xAA);
                break;
            case "gpt": CreateTable(disk, "Windows", "Photos"); break;
            case "ext4": _machine.Write(disk, 1024 + 0x38, 0x53, 0xEF); break;
            case "fat":
                _machine.Write(disk, 0x52, "FAT32   "u8);
                _machine.Write(disk, 510, 0x55, 0xAA);
                break;
        }

        await AssertProtectedAsync(disk, "it has data");
        await PrepareAsync(disk, eraseExisting: true);
        Assert.IsTrue(_machine.ReadTable(disk).HasMelodyLayout);
        Assert.HasCount(2, _machine.Commands);
        Assert.IsFalse(_progress.Exists(static item => item.Step == PrepareSteps.Checking), "What is erased anyway needs no check.");
    }

    [TestMethod]
    public async Task Rule1_DataPartitionOfMelodyWithData_IsOnlyErasedWhenAsked()
    {
        string disk = _machine.AddDisk("sda");
        await PrepareAsync(disk);
        Guid? before = _machine.ReadTable(disk).DiskGuid;
        await AssertProtectedAsync(disk, "it has the partitions of Melody, with data");

        await PrepareAsync(disk, eraseExisting: true);
        Assert.AreNotEqual(before, _machine.ReadTable(disk).DiskGuid);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rule1_DiskWithASystemOfMelody_IsNeverErased(bool eraseExisting)
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk, "MelodyOS-A", "MelodyData");
        await AssertProtectedAsync(disk, "a system of Melody is on it", eraseExisting);
    }

    [TestMethod]
    [DataRow(17408L, DisplayName = "After the place of a partition table")]
    [DataRow(MiB - 1, DisplayName = "Last byte of the first read")]
    [DataRow(MiB, DisplayName = "First byte of the second read")]
    [DataRow(FakeMachine.Size / 2 + 12345, DisplayName = "In the middle")]
    [DataRow(FakeMachine.Size - MiB - 1, DisplayName = "Last byte of the data partition")]
    [DataRow(FakeMachine.Size - 1, DisplayName = "Last byte")]
    public async Task Rule2_OneByteAnywhere_IsData(long offset)
    {
        string disk = _machine.AddDisk("sda");
        _machine.Write(disk, offset, 1);
        Assert.AreEqual(DiskContent.Blank, _machine.ReadDisks().Find(disk)!.Content, "The list only reads the start of a disk.");
        await AssertProtectedAsync(disk, "it has data", hasData: true);
    }

    [TestMethod]
    [DataRow(17408L, DisplayName = "Behind the table")]
    [DataRow(MiB - 1, DisplayName = "Before the first partition")]
    [DataRow(DataOffset + 8192, DisplayName = "In the data partition")]
    [DataRow(DataOffset + DataBytes - 1, DisplayName = "Last byte of the data partition")]
    [DataRow(FakeMachine.Size - (33 * 512) - 1, DisplayName = "Before the copy of the table")]
    public async Task Rule2_OneByteBesidesTheEmptyPartitionsOfMelody_IsData(long offset)
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        _machine.Write(disk, offset, 1);
        await AssertProtectedAsync(disk, "it has the partitions of Melody, with data", hasData: true);
    }

    [TestMethod]
    public async Task Rule2_DiskThatCannotBeReadCompletely_StaysAsItIs()
    {
        string bad = _machine.AddDisk("sda"), shorter = _machine.AddDisk("sdb");
        _machine.BadBytes[bad] = FakeMachine.Size / 2;
        await AssertProtectedAsync(bad, "it cannot be read completely: Input/output error");

        _machine.Change(shorter, static facts => facts with { Bytes = FakeMachine.Size + MiB });
        Assert.AreEqual(DiskContent.Damaged, _machine.ReadDisks().Find(shorter)!.Content);
        await AssertProtectedAsync(shorter, "it cannot be read completely");
        await AssertProtectedAsync(shorter, "it cannot be read completely", eraseExisting: true);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Started by QEMU")]
    [DataRow(true, DisplayName = "Two copies of the system")]
    public async Task Rule3_BootDisk_OnlyItsBlankDataPartitionIsFormatted(bool hasCopies)
    {
        (string disk, string data) = AddBootDisk(hasCopies);
        Guid? table = _machine.ReadTable(disk).DiskGuid;
        await PrepareAsync(disk);

        Assert.AreEqual(table, _machine.ReadTable(disk).DiskGuid);
        CollectionAssert.AreEqual(new[] { $"mke2fs -t ext4 -F -L MelodyData -q -E offset=0,nodiscard {data} {(hasCopies ? 65536 : DataBytes / 1024)}k" }, _machine.Commands);
        Assert.IsFalse(_progress.Exists(static item => item.Step == PrepareSteps.Partitioning));

        // Not even with the permission of a person.
        await AssertProtectedAsync(disk, "its data partition has data", eraseExisting: true, hasData: true);
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(DataBytes - 1)]
    public async Task Rule3_BootDiskWithOneByteOfData_StaysAsItIs(long offset)
    {
        (string disk, string data) = AddBootDisk();
        _machine.Write(data, offset, 1);
        await AssertProtectedAsync(disk, "its data partition has data", hasData: true);
        await AssertProtectedAsync(disk, "its data partition has data", eraseExisting: true, hasData: true);
    }

    [TestMethod]
    public async Task Rule3_BootDiskWhoseDataPartitionEndsTooEarly_StaysAsItIs()
    {
        // The kernel and the table say the same, but the disk has less.
        (string disk, string data) = AddBootDisk();
        DeviceFacts facts = _machine.ReadDisks().Find(disk)!.Partitions[data];
        _machine.Remove(data);
        _machine.AddPartition(disk, "vda2", DataOffset, DataBytes - 512);
        _machine.Change(data, _ => facts);
        await AssertProtectedAsync(disk, "it cannot be read completely: it ends 512 bytes too early");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rule3_BootDiskWithoutADataPartition_IsNeverPartitioned(bool eraseExisting)
    {
        // Melody runs from a disk without partitions, and from one with those of another system.
        string whole = _machine.AddDisk("sda"), other = _machine.AddDisk("sdb");
        _machine.RunFrom(whole);
        await AssertProtectedAsync(whole, "Melody runs from it", eraseExisting);

        CreateTable(other, "Boot", "System");
        _machine.RunFrom(_machine.AddPartition(other, "sdb2", DataOffset, DataBytes));
        await AssertProtectedAsync(other, "Melody runs from it", eraseExisting);
    }

    [TestMethod]
    public async Task Rule3_BootDiskWhoseTableIsNotTheOneOfTheKernel_StaysAsItIs()
    {
        (string disk, string data) = AddBootDisk();
        foreach (Func<DeviceFacts, DeviceFacts> change in new Func<DeviceFacts, DeviceFacts>[]
        {
            static facts => facts with { Bytes = facts.Bytes - 512 },
            static facts => facts with { StartSector = facts.StartSector - 2048 }, // As large, but the copy of the system before it.
            static facts => facts with { StartSector = -1 },
        })
        {
            DeviceFacts before = _machine.ReadDisks().Find(disk)!.Partitions[data];
            _machine.Change(data, change);
            await AssertProtectedAsync(disk, "as its table describes it");
            _machine.Change(data, _ => before);
        }
        _machine.Remove(data);
        await AssertProtectedAsync(disk, "as its table describes it");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rule3_WhileTheBootDiskIsNotKnown_NoDiskIsPartitioned(bool eraseExisting)
    {
        string disk = _machine.AddDisk("sda");
        _machine.System = default;
        await AssertProtectedAsync(disk, "it could be this one", eraseExisting);

        // It is known, but none of the disks is the one.
        _machine.System = new SystemDevice(IsKnown: true, new DeviceNumber(259, 1));
        await AssertProtectedAsync(disk, "it could be this one", eraseExisting);
    }

    [TestMethod]
    [DataRow(512L, DisplayName = "Header")]
    [DataRow(1024L, DisplayName = "Partitions")]
    [DataRow(FakeMachine.Size - 512, DisplayName = "Header of the copy")]
    [DataRow(FakeMachine.Size - 33 * 512, DisplayName = "Partitions of the copy")]
    public async Task Rule4_DamagedTable_IsNoReasonToFormat(long offset)
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        _machine.Damage(disk, offset + 20);
        Assert.AreEqual(DiskContent.Damaged, _machine.ReadDisks().Find(disk)!.Content);
        await AssertProtectedAsync(disk, "its partition table is damaged");
        await AssertProtectedAsync(disk, "its partition table is damaged", eraseExisting: true);
    }

    [TestMethod]
    public async Task Rule4_TableOfWhichOnlyTheCopyIsLeft_IsNoReasonToFormat()
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        _machine.Write(disk, 0, new byte[34 * 512]);
        await AssertProtectedAsync(disk, "its partition table is damaged");
        await AssertProtectedAsync(disk, "its partition table is damaged", eraseExisting: true);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Both headers are damaged")]
    [DataRow(true, DisplayName = "An image on a larger disk, with its copy in the middle")]
    public async Task Rule4_TableOfWhichOnlyTheFirstSectorIsLeft_IsNoReasonToFormat(bool isLarger)
    {
        string disk = _machine.AddDisk("sda", isLarger ? 2 * FakeMachine.Size : FakeMachine.Size);
        CreateTable(disk, "MelodyOS-A", "MelodyData", FakeMachine.Size);
        _machine.Damage(disk, 512);
        if (!isLarger) _machine.Damage(disk, FakeMachine.Size - 512);
        await AssertProtectedAsync(disk, "its partition table is damaged");
        await AssertProtectedAsync(disk, "its partition table is damaged", eraseExisting: true);
    }

    [TestMethod]
    public async Task Rule4_OldTableOfMelody_UnderThatOfAnotherSystem_IsNotUsed()
    {
        // Another system has written its own table to the first sector only, and both old partitions are blank.
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        _machine.Write(disk, 446, 0x80, 0, 2, 0, 0x83);
        await AssertProtectedAsync(disk, "Melody has not created them like this");
    }

    [TestMethod]
    [DataRow(64L, 64L, 1UL << 60, DisplayName = "Read-only")]
    [DataRow(35L, 64L, 0UL, DisplayName = "Small boot partition")]
    [DataRow(64L, 63L, 0UL, DisplayName = "Small data partition")]
    public async Task PartitionsWithTheNamesOfMelody_AreOnlyUsedWhenMelodyCreatesThemLikeThis(long bootMiB, long dataMiB, ulong attributes)
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        WritePartitions(disk, attributes, ("MelodyEFI", GptDiskFormatter.EfiSystemPartitionTypeGuid, BootOffset, bootMiB * MiB), ("MelodyData", GptDiskFormatter.LinuxFilesystemDataTypeGuid, DataOffset, dataMiB * MiB));
        Assert.IsTrue(_machine.ReadTable(disk) is { HasMelodyLayout: true, BackupHeaderValid: true });
        await AssertProtectedAsync(disk, "Melody has not created them like this");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiskWithTwoNames_StaysAsItIs(bool eraseExisting)
    {
        // The other name can be the one that is mounted, and the kernel does not know that both are one disk.
        string disk = _machine.AddDisk("sda"), same = _machine.AddSecondName(disk, "sdb");
        CreateTable(disk);
        await AssertProtectedAsync(disk, $"it has the same partition table as {same}, so both can be one disk", eraseExisting);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rule4_DamagedFileSystem_IsNoReasonToFormat(bool isBootDisk)
    {
        // The signature is gone, so nothing can mount it. The files are still there.
        (string disk, string data) = isBootDisk ? AddBootDisk() : (_machine.AddDisk("sda"), "");
        if (!isBootDisk)
        {
            await PrepareAsync(disk);
            _machine.Commands.Clear();
        }
        (string device, long offset) = isBootDisk ? (data, 0) : (disk, DataOffset);
        _machine.Write(device, offset + 1024 + 0x38, 0, 0);
        _machine.Write(device, offset + (4 * MiB), "A letter"u8);
        await AssertProtectedAsync(disk, "with data|has data", hasData: true);
    }

    [TestMethod]
    public async Task DiskThatMelodyCannotUse_StaysAsItIs()
    {
        await AssertProtectedAsync(_machine.AddDisk("sda", isReadOnly: true), "nothing can be written to it", eraseExisting: true);
        await AssertProtectedAsync(_machine.AddDisk("sdb", sectorSize: 4096), "sectors of 4096 bytes", eraseExisting: true);
        await AssertProtectedAsync(_machine.AddDisk("sdc", 129 * MiB), "it has 129 MiB, and Melody needs 130", eraseExisting: true);
        string used = _machine.AddDisk("sdd");
        _machine.InUse.Add(used);
        await AssertProtectedAsync(used, "it is in use", eraseExisting: true);
        string unknown = _machine.AddDisk("sdf");
        _machine.Change(unknown, static facts => facts with { StartSector = -1 });
        await AssertProtectedAsync(unknown, "the kernel does not tell whether it is a whole disk", eraseExisting: true);
        await PrepareAsync(_machine.AddDisk("sde", 130 * MiB));
    }

    [TestMethod]
    public async Task BootDiskThatMelodyCannotUse_StaysAsItIs()
    {
        (string disk, string data) = AddBootDisk();
        _machine.InUse.Add(data);
        await AssertProtectedAsync(disk, "it is in use");
        _machine.InUse.Clear();
        _machine.Change(data, static facts => facts with { IsReadOnly = true });
        await AssertProtectedAsync(disk, "nothing can be written to its data partition");
    }

    [TestMethod]
    public async Task InterruptedPreparation_GoesOnWhenNothingCanBeLost()
    {
        string disk = _machine.AddDisk("sda");
        _machine.Program = static (program, _) => Task.FromResult<string?>("mkfs.fat was killed");
        await AssertFailsAsync(disk, "/dev/sda cannot be formatted. mkfs.fat was killed");
        Guid? table = _machine.ReadTable(disk).DiskGuid;

        _machine.Program = static (program, _) => Task.FromResult(program == "mke2fs" ? "mke2fs was killed" : null);
        await AssertFailsAsync(disk, "/dev/sda cannot be formatted. mke2fs was killed");

        _machine.Program = null;
        _machine.Commands.Clear();
        await PrepareAsync(disk);
        Assert.AreEqual(table, _machine.ReadTable(disk).DiskGuid);
        Assert.HasCount(1, _machine.Commands);
        Assert.StartsWith("mke2fs", _machine.Commands[0]);
    }

    [TestMethod]
    [DataRow(0, DisplayName = "Without the first sector")]
    [DataRow(1, DisplayName = "Without the first table")]
    [DataRow(2, DisplayName = "Without the second table")]
    [DataRow(3, DisplayName = "Without the label")]
    public async Task InterruptedBootFileSystem_IsNotTakenForAReadyOne(int missing)
    {
        string disk = _machine.AddDisk("sda");
        CreateTable(disk);
        _machine.WriteFat(disk, BootOffset, missing);
        await AssertProtectedAsync(disk, "its boot partition has data, but no complete file system", hasData: true);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiskThatWasExchangedBeforeTheCheck_StaysAsItIs(bool eraseExisting)
    {
        // The new one is larger, so its data can be behind the end of the old one.
        string disk = _machine.AddDisk("sda");
        DiskList disks = _machine.ReadDisks();
        _machine.Exchange(disk, 2 * FakeMachine.Size);
        await AssertProtectedAsync(disk, "it is not the disk anymore that was in the list", eraseExisting, disks: disks);

        _machine.BeforeOpenAlone = () =>
        {
            _machine.BeforeOpenAlone = null;
            _machine.Exchange(disk, 2 * FakeMachine.Size);
        };
        await AssertProtectedAsync(disk, "/dev/sda is not the device anymore that was in the list", eraseExisting);
    }

    [TestMethod]
    [DataRow("other", DisplayName = "Another disk")]
    [DataRow("copy", DisplayName = "A copy of the disk")]
    [DataRow("table", DisplayName = "The same disk with another table")]
    public async Task DiskThatWasExchangedBetweenTheFileSystems_IsNotFormatted(string by)
    {
        string disk = _machine.AddDisk("sda");
        string? before = null;
        _onProgress = progress =>
        {
            if (progress != new PrepareProgress(PrepareSteps.Formatting, 50)) return;
            if (by == "other") _machine.Exchange(disk);
            else if (by == "copy") _machine.Change(disk, static facts => facts with { Number = new DeviceNumber(8, 99) });
            else CreateTable(disk);
            before = _machine.GetHash(disk);
        };
        await AssertFailsAsync(disk, "/dev/sda is not the disk anymore that was checked.");
        Assert.AreEqual(before, _machine.GetHash(disk));
        Assert.HasCount(1, _machine.Commands);
    }

    [TestMethod]
    public async Task FileSystemAtTheWrongPlace_IsAFailure()
    {
        string disk = _machine.AddDisk("sda");
        _machine.Program = (_, arguments) =>
        {
            arguments[Array.IndexOf(arguments, "--offset") + 1] = "4096";
            return Task.FromResult<string?>(null);
        };
        await AssertFailsAsync(disk, "/dev/sda was formatted, but the file system is not where it should be.");
    }

    [TestMethod]
    public async Task Cancellation_WhileTheDiskIsRead_LeavesItAsItIs()
    {
        string disk = _machine.AddDisk("sda");
        string before = _machine.GetHash(disk);
        using var cancellation = new CancellationTokenSource();
        int last = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => new DiskPreparer(_machine).PrepareAsync(_machine.ReadDisks(), _machine.ReadDisks().Find(disk)!, new PrepareOptions(EraseExisting: false), progress =>
        {
            last = progress.Percent;
            if (last >= 50) cancellation.Cancel();
        }, cancellation.Token));
        Assert.AreEqual(50, last, "It stops at once.");
        Assert.AreEqual(before, _machine.GetHash(disk));
        Assert.IsEmpty(_machine.Commands);
    }

    private static (long Offset, long Bytes) GetPlace(GptPartitionRecord partition) => ((long)partition.FirstLba * 512, (long)partition.SizeBytes);

    private void CreateTable(string disk, string first = "MelodyEFI", string second = "MelodyData", long? bytes = null)
    {
        using OpenedDevice device = _machine.OpenToRead(disk);
        TestTable.Create(device.Stream, bytes ?? device.Stream.Length, first, second);
    }

    private void WritePartitions(string disk, ulong attributes, params (string Name, Guid Type, long Offset, long Bytes)[] partitions)
    {
        using OpenedDevice device = _machine.OpenToRead(disk);
        TestTable.Replace(device.Stream, device.Stream.Length, attributes, partitions);
    }

    /// <summary>Adds the disk that Melody runs from, with a blank data partition: the one that QEMU gets directly, or the one of a real machine with both copies of the system.</summary>
    private (string Disk, string Data) AddBootDisk(bool hasCopies = false)
    {
        if (!hasCopies)
        {
            string simple = _machine.AddDisk("vda");
            CreateTable(simple);
            _machine.RunFrom(_machine.AddPartition(simple, "vda1", BootOffset, 64 * MiB));
            return (simple, _machine.AddPartition(simple, "vda2", DataOffset, DataBytes));
        }

        string disk = _machine.AddDisk("nvme0n1");
        (long offset, long bytes) data;
        using (OpenedDevice device = _machine.OpenToRead(disk)) data = TestTable.CreateWithCopies(device.Stream, device.Stream.Length);
        _machine.AddPartition(disk, "nvme0n1p1", MiB, 36 * MiB);
        _machine.RunFrom(_machine.AddPartition(disk, "nvme0n1p2", 37 * MiB, TestTable.CopyBytes));
        _machine.AddPartition(disk, "nvme0n1p3", (37 * MiB) + TestTable.CopyBytes, TestTable.CopyBytes);
        return (disk, _machine.AddPartition(disk, "nvme0n1p4", data.offset, data.bytes));
    }

    private async Task PrepareAsync(string disk, bool eraseExisting = false, DiskList? disks = null)
    {
        _progress.Clear();
        disks ??= _machine.ReadDisks();
        await new DiskPreparer(_machine).PrepareAsync(disks, disks.Find(disk)!, new PrepareOptions(eraseExisting), Report, default);
        Assert.AreEqual(new PrepareProgress(PrepareSteps.Formatting, 100), _progress[^1]);

        void Report(PrepareProgress progress)
        {
            _progress.Add(progress);
            _onProgress?.Invoke(progress);
        }
    }

    private async Task AssertFailsAsync(string disk, string message) =>
        Assert.AreEqual(message, (await Assert.ThrowsExactlyAsync<PreparationFailedException>(() => PrepareAsync(disk))).Message);

    /// <summary>Tests that nothing was written, and that one of the reasons was told.</summary>
    private async Task AssertProtectedAsync(string disk, string reasons, bool eraseExisting = false, bool hasData = false, DiskList? disks = null)
    {
        string before = _machine.GetHash(disk);
        int commands = _machine.Commands.Count;
        DiskProtectedException exception = await Assert.ThrowsExactlyAsync<DiskProtectedException>(() => PrepareAsync(disk, eraseExisting, disks));
        Assert.StartsWith($"{disk} stays as it is: ", exception.Message);
        Assert.IsTrue(reasons.Split('|').Any(reason => exception.Message.Contains(reason, StringComparison.Ordinal)), exception.Message);
        if (hasData) Assert.IsTrue(exception.HasData);
        Assert.AreEqual(before, _machine.GetHash(disk));
        Assert.HasCount(commands, _machine.Commands);
    }
}
