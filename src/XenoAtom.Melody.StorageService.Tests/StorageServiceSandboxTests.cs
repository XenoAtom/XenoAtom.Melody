// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>The service in its real sandbox, with the real programs and with disks of the kernel. They need root on Melody's kernel, so everywhere else they are inconclusive.</summary>
[TestClass]
[DoNotParallelize] // There is one driver for the disks.
public sealed class StorageServiceSandboxTests
{
    private const string MountPoint = "/run/storage-test";

    [TestMethod]
    public async Task BlankDisk_IsReadyToMount_AndThenKeepsItsData()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=0 lbpu=1");
        await using SandboxedService service = await StartAsync(machine, disk);
        IStorage storage = await OpenAsync(service);
        Assert.AreEqual(new DiskInfo(disk.Path, "scsi_debug", ScsiDisk.Bytes, IsReadOnly: false, IsBootDisk: false, DiskContent.Blank), (await storage.ListDisksAsync()).Single() with { Id = null });

        List<PrepareProgress> progress = [];
        await foreach (PrepareProgress item in storage.PrepareDiskAsync(disk.Path, new PrepareOptions(EraseExisting: false))) progress.Add(item);
        Assert.AreEqual(new PrepareProgress(PrepareSteps.Done, 100), progress[^1]);
        Assert.AreEqual(DiskContent.Melody, (await storage.ListDisksAsync()).Single().Content);

        // The kernel finds both file systems, and they have no error.
        SandboxMachine.Shell($"blockdev --rereadpt {disk.Path} && fsck.fat -n {disk.Path}1 && e2fsck -f -n {disk.Path}2");
        Mount(disk, 1, "vfat");
        SandboxMachine.Shell($"umount {MountPoint}");
        Mount(disk, 2, "ext4");
        try
        {
            SandboxMachine.Shell($"echo letter > {MountPoint}/letter && sync");
            await AssertProtectedAsync(storage, disk, "it is in use", eraseExisting: true);

            // The programs too, when somebody mounts it after the check.
            var linux = new LinuxDiskMachine();
            Assert.IsNotNull(await linux.RunAsync("mke2fs", ["-t", "ext4", "-F", "-q", "-E", $"offset={65 * FakeMachine.MiB},nodiscard", disk.Path, "65536k"]));
            Assert.IsNotNull(await linux.RunAsync("mkfs.fat", ["-F", "32", "-s", "1", "--offset", "2048", disk.Path, "65536"]));
        }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }

        await AssertProtectedAsync(storage, disk, "it has the partitions of Melody, with data", eraseExisting: false);
        Mount(disk, 2, "ext4");
        Assert.AreEqual("letter", SandboxMachine.Shell($"cat {MountPoint}/letter; umount {MountPoint}"));

        // Only with the permission of a person.
        progress.Clear();
        await foreach (PrepareProgress item in storage.PrepareDiskAsync(disk.Path, new PrepareOptions(EraseExisting: true))) progress.Add(item);
        Assert.AreEqual(PrepareSteps.Done, progress[^1].Step);
        SandboxMachine.Shell($"blockdev --rereadpt {disk.Path}");
        Mount(disk, 2, "ext4");
        Assert.AreEqual("lost+found", SandboxMachine.Shell($"ls {MountPoint}; umount {MountPoint}"));

        await service.Process.StopAsync(default);
        Assert.AreEqual(0, (await service.WaitForExitAsync()).ExitCode);
    }

    [TestMethod]
    public async Task DataThatIsNotInTheCacheOfTheDisk_IsFound()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=0");
        CreateTable(disk.Path, static (stream, bytes) => TestTable.Create(stream, bytes));

        // Somebody has read the blank disk and still has it open. So its cache stays, and what is written to the partition is not in it.
        await using FileStream reader = File.OpenRead(disk.Path);
        await reader.CopyToAsync(Stream.Null);
        SandboxMachine.Shell($"echo letter | dd of={disk.Path}2 bs=4096 seek=5000 conv=fsync,notrunc 2>/dev/null");
        reader.Position = (65 * FakeMachine.MiB) + (5000 * 4096);
        Assert.AreEqual(0, reader.ReadByte(), "The cache of the disk is old. Without that, this test shows nothing.");
        await using SandboxedService service = await StartAsync(machine, disk);
        await AssertProtectedAsync(await OpenAsync(service), disk, "it has the partitions of Melody, with data", eraseExisting: false);
    }

    [TestMethod]
    public async Task DiskWithTwoNames_StaysAsItIs()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=0 max_luns=2");
        CreateTable(disk.Path, static (stream, bytes) => TestTable.Create(stream, bytes));
        SandboxMachine.Shell($"blockdev --flushbufs {disk.Paths[1]} && blockdev --rereadpt {disk.Paths[1]} && mke2fs -q -t ext4 -F {disk.Paths[1]}2 && mkdir -p {MountPoint} && mount -t ext4 {disk.Paths[1]}2 {MountPoint}");
        try
        {
            await using SandboxedService service = await StartAsync(machine, disk);
            await AssertProtectedAsync(await OpenAsync(service), disk, $"it has the same partition table as {disk.Paths[1]}, so both can be one disk", eraseExisting: true);
        }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }
    }

    [TestMethod]
    public async Task BootDisk_OnlyItsBlankDataPartitionIsFormatted()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=0");
        CreateTable(disk.Path, static (stream, bytes) => TestTable.CreateWithCopies(stream, bytes));
        SandboxMachine.Shell($"mke2fs -q -t ext4 -F {disk.Path}2 && mkdir -p {MountPoint} && mount -t ext4 {disk.Path}2 {MountPoint}");
        try
        {
            // No test can start Melody from this disk. So the code runs here, and gets the mounted partition as the place of the system.
            var linux = new LinuxDiskMachine(MountPoint);
            string name = Path.GetFileName(disk.Path);
            DeviceEntry[] entries = [new("/devices/disk", "block", null, null, "sd", name), .. Enumerable.Range(1, 4).Select(number => new DeviceEntry($"/devices/disk/{name}{number}", "block", null, null, "sd", $"{name}{number}"))];
            DiskList disks = DiskList.Read(entries, linux, static failure => Assert.Fail(failure));
            Assert.IsTrue(disks.IsBootDiskKnown && disks.Disks.Single().IsBootDisk);
            string before = GetHashes();
            await new DiskPreparer(linux).PrepareAsync(disks, disks.Disks[0], new PrepareOptions(EraseExisting: false), static _ => { }, default);
            Assert.AreEqual(before, GetHashes(), "The table and the other partitions.");
            SandboxMachine.Shell($"e2fsck -f -n {disk.Path}4");

            DiskProtectedException exception = await Assert.ThrowsExactlyAsync<DiskProtectedException>(() => new DiskPreparer(linux).PrepareAsync(disks, disks.Disks[0], new PrepareOptions(EraseExisting: true), static _ => { }, default));
            Assert.Contains("its data partition has data", exception.Message);
        }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }

        string GetHashes() => SandboxMachine.Shell($"sync; blockdev --flushbufs {disk.Path}; dd if={disk.Path} bs=1M count=1 2>/dev/null | sha256sum; tail -c 16896 {disk.Path} | sha256sum; sha256sum < {disk.Path}1; sha256sum < {disk.Path}3");
    }

    [TestMethod]
    [DataRow("delay=0 opts=2", "it cannot be read completely", false, DisplayName = "Sectors that cannot be read")]
    [DataRow("delay=0 sector_size=4096", "it has sectors of 4096 bytes", true, DisplayName = "Large sectors")]
    [DataRow("delay=0 wp=1", "nothing can be written to it", true, DisplayName = "Write protection")]
    public async Task DiskThatCannotBeUsed_StaysAsItIs(string options, string reason, bool eraseExisting)
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk(options);
        await using SandboxedService service = await StartAsync(machine, disk);
        IStorage storage = await OpenAsync(service);
        await AssertProtectedAsync(storage, disk, reason, eraseExisting);
        Assert.AreEqual(options.Contains("wp=1", StringComparison.Ordinal), (await storage.ListDisksAsync()).Single().IsReadOnly);
    }

    [TestMethod]
    public async Task SlowDisk_DoesNotStopTheService()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=20");
        await using SandboxedService service = await StartAsync(machine, disk);
        IStorage storage = await OpenAsync(service);
        using var cancellation = new CancellationTokenSource();
        await using IAsyncEnumerator<PrepareProgress> progress = storage.PrepareDiskAsync(disk.Path, new PrepareOptions(EraseExisting: false), cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await progress.MoveNextAsync());

        long start = Stopwatch.GetTimestamp();
        await service.Process.PingAsync(default);
        Assert.HasCount(1, await storage.ListDisksAsync());
        Assert.IsLessThan(TimeSpan.FromSeconds(1), Stopwatch.GetElapsedTime(start));
        Assert.AreEqual(PrepareSteps.Checking, progress.Current.Step);

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => { while (await progress.MoveNextAsync()) { } });
        Assert.AreEqual(DiskContent.Blank, (await storage.ListDisksAsync()).Single().Content);
    }

    [TestMethod]
    public void SystemDevice_IsTheOneOfItsDirectory()
    {
        using var machine = new SandboxMachine();
        using var disk = new ScsiDisk("delay=0");
        SandboxMachine.Shell($"mke2fs -q -t ext4 -F {disk.Path}");
        SandboxMachine.Shell($"mkdir -p {MountPoint} && mount -t ext4 {disk.Path} {MountPoint}");
        try
        {
            using OpenedDevice opened = new LinuxDiskMachine().OpenToRead(disk.Path);
            Assert.AreEqual(new SystemDevice(IsKnown: true, opened.Facts.Number), new LinuxDiskMachine(MountPoint).GetSystemDevice());
        }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }

        Assert.AreEqual(new SystemDevice(IsKnown: true, null), new LinuxDiskMachine("/run").GetSystemDevice(), "In memory.");
        Assert.AreEqual(default, new LinuxDiskMachine("/proc").GetSystemDevice(), "Neither in memory nor on a disk.");
        Assert.AreEqual(default, new LinuxDiskMachine("/missing").GetSystemDevice());
    }

    private static async Task<SandboxedService> StartAsync(SandboxMachine machine, ScsiDisk disk)
    {
        ServiceManifest manifest = ServiceManifest.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "service.json")));
        SandboxedService service = machine.Spawn(manifest, new ServiceRule { Id = manifest.Id, Uid = 904, Devices = ["disks:write"], Programs = ["mkfs.fat", "mke2fs"], Limits = manifest.Limits });
        service.Provide<IDevices>("melody.devices", new FakeDevices { Entries = [.. disk.Paths.Select(static (path, i) => new DeviceEntry($"/devices/disk{i}", "block", "scsi_debug", null, "sd", Path.GetFileName(path)))] });
        await service.StartAsync();
        return service;
    }

    private static Task<IStorage> OpenAsync(SandboxedService service) => service.OpenAsync<IStorage>("melody.storage", ["melody.storage/prepare"]);

    private static void Mount(ScsiDisk disk, int partition, string type) => SandboxMachine.Shell($"mkdir -p {MountPoint} && mount -t {type} {disk.Path}{partition} {MountPoint}");

    /// <summary>Writes a table that the kernel then reads.</summary>
    private static void CreateTable(string disk, Action<Stream, long> create)
    {
        using (var stream = new FileStream(disk, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0)) create(stream, ScsiDisk.Bytes);
        SandboxMachine.Shell($"sync && blockdev --rereadpt {disk}");
    }

    private static async Task AssertProtectedAsync(IStorage storage, ScsiDisk disk, string reason, bool eraseExisting)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () =>
        {
            await foreach (PrepareProgress _ in storage.PrepareDiskAsync(disk.Path, new PrepareOptions(eraseExisting))) { }
        });
        Assert.AreEqual(StorageErrorCodes.DiskProtected, exception.Code, exception.Message);
        Assert.Contains(reason, exception.Message);
    }

    /// <summary>A disk of the driver that the kernel has for tests. Its content is in memory.</summary>
    private sealed class ScsiDisk : IDisposable
    {
        internal const long Bytes = 160 * FakeMachine.MiB;

        /// <param name="options">The options of <c>scsi_debug</c>.</param>
        internal ScsiDisk(string options)
        {
            // The kernel looks for the disk after the driver is there.
            SandboxMachine.Shell($"modprobe sd_mod && modprobe scsi_debug dev_size_mb={Bytes / FakeMachine.MiB} {options}");
            int count = options.Contains("max_luns=2", StringComparison.Ordinal) ? 2 : 1;
            string[] names = [];
            Assert.IsTrue(SpinWait.SpinUntil(() => (names = SandboxMachine.Shell("cd /sys/bus/pseudo/drivers/scsi_debug/adapter0 && ls -d host*/target*/*/block/* 2>/dev/null || true").Split('\n', StringSplitOptions.RemoveEmptyEntries)).Length == count, TimeSpan.FromSeconds(10)));
            Paths = [.. names.Select(static name => $"/dev/{System.IO.Path.GetFileName(name)}").Order(StringComparer.Ordinal)];
            Assert.IsTrue(SpinWait.SpinUntil(() => Paths.All(File.Exists), TimeSpan.FromSeconds(10)));
            foreach (string path in Paths) SandboxMachine.Shell($"chown 0:6 {path} && chmod 660 {path}"); // As melody.devices does it for the group of the disks.
        }

        internal string Path => Paths[0];

        /// <summary>Gets all names of the disk. With <c>max_luns=2</c>, it has two.</summary>
        internal string[] Paths { get; }

        public void Dispose() => Assert.IsTrue(SpinWait.SpinUntil(static () => SandboxMachine.Shell("rmmod scsi_debug 2>/dev/null; [ -e /sys/module/scsi_debug ] && echo used || true").Length == 0, TimeSpan.FromSeconds(10)));
    }
}
