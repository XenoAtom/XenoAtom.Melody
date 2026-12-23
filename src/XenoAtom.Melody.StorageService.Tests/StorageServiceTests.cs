// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>The service with its loop and its clients.</summary>
[TestClass]
[DoNotParallelize] // CreateMachine belongs to the process.
public sealed class StorageServiceTests
{
    private const string Permission = "melody.storage/prepare";

    private readonly FakeMachine _machine = new();
    private readonly FakeDevices _devices = new();
    private readonly ConcurrentQueue<string> _output = [];

    [TestInitialize]
    public void Initialize() => StorageService.CreateMachine = () => _machine;

    [TestCleanup]
    public void Cleanup() => StorageService.CreateMachine = static () => new LinuxDiskMachine();

    [TestMethod]
    public async Task Disks_AreThoseThatCanHaveData()
    {
        string boot = _machine.AddDisk("vda"), other = _machine.AddDisk("sda", isReadOnly: true, model: "  Disk\t\n of ü somebody  ");
        _machine.AddDisk("sdb", model: null);
        _machine.RunFrom(_machine.AddPartition(boot, "vda2", FakeMachine.MiB, 64 * FakeMachine.MiB));
        _machine.Write(other, 510, 0x55, 0xAA);
        _machine.AddDisk("sdc", 0); // A reader without a card.
        foreach (string name in new[] { "loop0", "ram0", "sr0", "nbd0" }) _machine.AddDisk(name);

        await using TestMachine machine = await StartAsync();
        CollectionAssert.AreEqual(new[]
        {
            new DiskInfo("/dev/sda", "Disk of  somebody", FakeMachine.Size, IsReadOnly: true, IsBootDisk: false, DiskContent.Other),
            new DiskInfo("/dev/sdb", "", FakeMachine.Size, IsReadOnly: false, IsBootDisk: false, DiskContent.Blank),
            new DiskInfo("/dev/vda", "Test disk", FakeMachine.Size, IsReadOnly: false, IsBootDisk: true, DiskContent.Blank),
        }, await machine.Open<IStorage>([]).ListDisksAsync());
    }

    [TestMethod]
    public async Task Disks_ThatComeAndGo_AreSeen()
    {
        await using TestMachine machine = await StartAsync();
        await using IAsyncEnumerator<DiskInfo[]> states = machine.Open<IStorage>().WatchDisksAsync().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.IsEmpty(states.Current);

        string disk = _machine.AddDisk("sda");
        _devices.Entries = _machine.Entries;
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.AreEqual(disk, states.Current.Single().Path);

        _machine.Remove(disk);
        _devices.Entries = _machine.Entries;
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.IsEmpty(states.Current);
    }

    [TestMethod]
    public async Task ManyDisks_FitIntoOneMessage()
    {
        for (int i = 0; i < DiskList.MaxDisks + 5; i++) _machine.AddDisk($"nvme{i}n1", long.MaxValue / 512 * 512, model: new string('"', DiskList.MaxModelLength + 5));
        await using TestMachine machine = await StartAsync();
        DiskInfo[] disks = await machine.Open<IStorage>().ListDisksAsync();
        Assert.HasCount(DiskList.MaxDisks, disks);
        Assert.IsTrue(disks.All(static disk => disk.Model.Length == DiskList.MaxModelLength));
        AssertOutput("Only the first 100 of 105 disks can be used");
    }

    [TestMethod]
    public async Task DiskThatCannotBeRead_IsLeftOut_AndThenNoneIsPartitioned()
    {
        // It could be the one that Melody runs from.
        string disk = _machine.AddDisk("sda"), lost = _machine.AddDisk("sdb");
        _machine.RunFrom(lost);
        DeviceEntry[] entries = _machine.Entries;
        _machine.Remove(lost);
        await using TestMachine machine = await StartAsync(entries);
        IStorage storage = machine.Open<IStorage>();
        Assert.AreEqual(disk, (await storage.ListDisksAsync()).Single().Path);
        AssertOutput("The disk /dev/sdb is left out: /dev/sdb is gone");
        await AssertFailsAsync(StorageErrorCodes.DiskProtected, "it could be this one", storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: true)));
        Assert.AreEqual(1, _output.Count(static line => line.Contains("/dev/sdb is left out", StringComparison.Ordinal)), "Once, although the disks were read again.");
    }

    [TestMethod]
    public async Task Prepare_TellsItsProgress_AndChangesTheList()
    {
        string disk = _machine.AddDisk("sda");
        await using TestMachine machine = await StartAsync();
        IStorage storage = machine.Open<IStorage>([Permission]);
        List<PrepareProgress> progress = await ReadAsync(storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: false)));
        CollectionAssert.AreEqual(new[] { PrepareSteps.Checking, PrepareSteps.Partitioning, PrepareSteps.Formatting, PrepareSteps.Done }, progress.Select(static item => item.Step).Distinct().ToArray());
        Assert.AreEqual(new PrepareProgress(PrepareSteps.Done, 100), progress[^1]);
        Assert.AreEqual(DiskContent.Melody, (await storage.ListDisksAsync()).Single().Content);
    }

    [TestMethod]
    public async Task Prepare_NeedsThePermission()
    {
        string disk = _machine.AddDisk("sda");
        await using TestMachine machine = await StartAsync();
        JsonRpcException exception = await AssertFailsAsync(JsonRpcErrorCodes.Denied, "", machine.Open<IStorage>([]).PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: true)));
        Assert.AreEqual(Permission, exception.Permission);
        Assert.IsEmpty(_machine.Commands);
    }

    [TestMethod]
    public async Task Prepare_TellsWhyADiskStaysAsItIs()
    {
        string disk = _machine.AddDisk("sda");
        _machine.Write(disk, 100 * FakeMachine.MiB, 1);
        await using TestMachine machine = await StartAsync();
        IStorage storage = machine.Open<IStorage>();
        Assert.AreEqual(DiskContent.Blank, (await storage.ListDisksAsync()).Single().Content);
        await AssertFailsAsync(StorageErrorCodes.DiskProtected, "/dev/sda stays as it is: it has data.", storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: false)));
        AssertOutput("/dev/sda stays as it is: it has data.");
        Assert.AreEqual(DiskContent.Other, (await storage.ListDisksAsync()).Single().Content, "It is known now.");

        // Another disk with the same name says nothing about the old one.
        _machine.Remove(disk);
        _devices.Entries = _machine.Entries;
        while ((await storage.ListDisksAsync()).Length > 0) await Task.Delay(1);
        _machine.AddDisk("sda");
        _devices.Entries = _machine.Entries;
        while ((await storage.ListDisksAsync()).Length == 0) await Task.Delay(1);
        Assert.AreEqual(DiskContent.Blank, (await storage.ListDisksAsync()).Single().Content);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("sda")]
    [DataRow("/dev/sda1")]
    [DataRow("/dev/../dev/sda")]
    [DataRow("/dev/loop0")]
    public async Task Prepare_OnlyTakesADiskOfTheList(string path)
    {
        _machine.AddPartition(_machine.AddDisk("sda"), "sda1", FakeMachine.MiB, 64 * FakeMachine.MiB);
        _machine.AddDisk("loop0");
        await using TestMachine machine = await StartAsync();
        await AssertFailsAsync(JsonRpcErrorCodes.NotFound, "There is no disk", machine.Open<IStorage>().PrepareDiskAsync(path, new PrepareOptions(EraseExisting: true)));
        Assert.IsEmpty(_machine.Commands);
    }

    [TestMethod]
    public async Task FailedStep_TellsWhatTheProgramSaid_AndTheServiceGoesOn()
    {
        string disk = _machine.AddDisk("sda");
        _machine.Program = static (_, _) => Task.FromResult<string?>("mkfs.fat ended with the exit code 1: no space");
        await using TestMachine machine = await StartAsync();
        IStorage storage = machine.Open<IStorage>();
        await AssertFailsAsync(StorageErrorCodes.PreparationFailed, "mkfs.fat ended with the exit code 1: no space", storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: false)));
        AssertOutput("mkfs.fat ended with the exit code 1: no space");
        _machine.Program = null;
        Assert.AreEqual(PrepareSteps.Done, (await ReadAsync(storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: false))))[^1].Step);
    }

    [TestMethod]
    public async Task ClientThatLeaves_EndsThePreparationAfterTheProgram()
    {
        string disk = _machine.AddDisk("sda"), other = _machine.AddDisk("sdb");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _machine.Program = (_, _) =>
        {
            started.TrySetResult();
            return ended.Task;
        };
        await using TestMachine machine = await StartAsync();
        IStorage storage = machine.Open<IStorage>();
        using var cancellation = new CancellationTokenSource();
        Task<List<PrepareProgress>> preparation = ReadAsync(storage.PrepareDiskAsync(disk, new PrepareOptions(EraseExisting: false), cancellation.Token));
        await started.Task;
        Assert.HasCount(2, await storage.ListDisksAsync(), "The service answers while it works.");
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => preparation);

        // The program still writes.
        await AssertFailsAsync(JsonRpcErrorCodes.WrongState, "Another disk is being prepared.", storage.PrepareDiskAsync(other, new PrepareOptions(EraseExisting: false)));
        _machine.Program = null;
        ended.SetResult(null);
        while (true)
        {
            try
            {
                Assert.AreEqual(PrepareSteps.Done, (await ReadAsync(storage.PrepareDiskAsync(other, new PrepareOptions(EraseExisting: false))))[^1].Step);
                break;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.WrongState) { await Task.Delay(1); }
        }
        CollectionAssert.AreEqual(new[] { "mkfs.fat", "mkfs.fat", "mke2fs" }, _machine.Commands.Select(static command => command.Split(' ')[0]).ToArray());
        Assert.Contains(disk, _machine.Commands[0]);
        Assert.Contains(other, _machine.Commands[2]);
    }

    [TestMethod]
    public async Task WithoutTheDeviceService_ItWaits()
    {
        string disk = _machine.AddDisk("sda");
        _devices.Failure = new JsonRpcException(JsonRpcErrorCodes.Unavailable, "melody.devices has failed.");
        var time = new FakeTimeProvider();
        await using TestMachine machine = await StartAsync(time: time);
        IStorage storage = machine.Open<IStorage>();
        Task<DiskInfo[]> answer = storage.ListDisksAsync();
        while (_devices.Count < 3)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
        Assert.IsFalse(answer.IsCompleted);
        AssertOutput("The devices are not known at the moment: melody.devices has failed.");

        _devices.Failure = null;
        while (!answer.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
        Assert.AreEqual(disk, (await answer).Single().Path);
        Assert.AreEqual(1, _output.Count(static line => line.Contains("The devices are not known", StringComparison.Ordinal)), "Once for each reason.");
    }

    [TestMethod]
    public async Task PartitionThatCannotBeRead_DoesNotHideItsDisk()
    {
        string disk = _machine.AddDisk("sda");
        _machine.RunFrom(_machine.AddPartition(disk, "sda1", FakeMachine.MiB, 64 * FakeMachine.MiB));
        string lost = _machine.AddPartition(disk, "sda2", 65 * FakeMachine.MiB, 64 * FakeMachine.MiB);
        DeviceEntry[] entries = [.. _machine.Entries, .. _machine.Entries.Where(static entry => entry.File == "sda1")]; // Also twice.
        _machine.Remove(lost);
        await using TestMachine machine = await StartAsync(entries);
        Assert.IsTrue((await machine.Open<IStorage>().ListDisksAsync()).Single().IsBootDisk);
        AssertOutput("The partition /dev/sda2 is left out: /dev/sda2 is gone");
    }

    [TestMethod]
    public async Task PartitionWithoutItsDisk_IsNoDisk()
    {
        string disk = _machine.AddDisk("sda");
        _machine.AddPartition(disk, "sda1", FakeMachine.MiB, 64 * FakeMachine.MiB);
        _machine.Remove(disk);
        await using TestMachine machine = await StartAsync();
        Assert.IsEmpty(await machine.Open<IStorage>().ListDisksAsync());
    }

    [TestMethod]
    public async Task ProgramThatIsMissing_IsAFailureOfTheProgram() =>
        Assert.StartsWith("missing-program cannot be started: ", await new LinuxDiskMachine().RunAsync("missing-program", []));

    private async Task<TestMachine> StartAsync(DeviceEntry[]? entries = null, TimeProvider? time = null)
    {
        _devices.Entries = entries ?? _machine.Entries;
        return await TestMachine.StartAsync<StorageService>(new TestMachineOptions { Provide = [_devices], Time = time, Output = _output.Enqueue });
    }

    private void AssertOutput(string text) => Assert.IsTrue(SpinWait.SpinUntil(() => _output.Any(line => line.Contains(text, StringComparison.Ordinal)), TimeSpan.FromSeconds(10)), string.Join('\n', _output));

    private static async Task<List<T>> ReadAsync<T>(IAsyncEnumerable<T> stream)
    {
        var items = new List<T>();
        await foreach (T item in stream) items.Add(item);
        return items;
    }

    private static async Task<JsonRpcException> AssertFailsAsync(int code, string message, IAsyncEnumerable<PrepareProgress> preparation)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ReadAsync(preparation));
        Assert.AreEqual(code, exception.Code, exception.Message);
        Assert.Contains(message, exception.Message);
        return exception;
    }
}
