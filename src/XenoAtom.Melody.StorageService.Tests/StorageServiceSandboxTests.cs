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
        Assert.AreEqual(new DiskInfo(disk.Path, "scsi_debug", ScsiDisk.Bytes, IsReadOnly: false, IsBootDisk: false, DiskContent.Blank), (await storage.ListDisksAsync()).Single());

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
        }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }

        await AssertProtectedAsync(storage, disk, "it has a data partition of Melody with data", eraseExisting: false);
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
        try { Assert.AreEqual(new SystemDevice(IsKnown: true, new LinuxDiskMachine().GetFacts(disk.Path).Number), new LinuxDiskMachine(MountPoint).GetSystemDevice()); }
        finally { SandboxMachine.Shell($"umount {MountPoint}"); }

        Assert.AreEqual(new SystemDevice(IsKnown: true, null), new LinuxDiskMachine("/run").GetSystemDevice(), "In memory.");
        Assert.AreEqual(default, new LinuxDiskMachine("/proc").GetSystemDevice(), "Neither in memory nor on a disk.");
        Assert.AreEqual(default, new LinuxDiskMachine("/missing").GetSystemDevice());
    }

    private static async Task<SandboxedService> StartAsync(SandboxMachine machine, ScsiDisk disk)
    {
        ServiceManifest manifest = ServiceManifest.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "service.json")));
        SandboxedService service = machine.Spawn(manifest, new ServiceRule { Id = manifest.Id, Uid = 904, Devices = ["disks:write"], Programs = ["mkfs.fat", "mke2fs"], Limits = manifest.Limits });
        service.Provide<IDevices>("melody.devices", new FakeDevices { Entries = [new DeviceEntry("/devices/disk", "block", "scsi_debug", null, "sd", Path.GetFileName(disk.Path))] });
        await service.StartAsync();
        return service;
    }

    private static Task<IStorage> OpenAsync(SandboxedService service) => service.OpenAsync<IStorage>("melody.storage", ["melody.storage/prepare"]);

    private static void Mount(ScsiDisk disk, int partition, string type) => SandboxMachine.Shell($"mkdir -p {MountPoint} && mount -t {type} {disk.Path}{partition} {MountPoint}");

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
            string name = "";
            Assert.IsTrue(SpinWait.SpinUntil(() => (name = SandboxMachine.Shell("ls /sys/bus/pseudo/drivers/scsi_debug/adapter0/host*/target*/*/block 2>/dev/null || true")).Length > 0, TimeSpan.FromSeconds(10)));
            Path = $"/dev/{name}";
            Assert.IsTrue(SpinWait.SpinUntil(() => File.Exists(Path), TimeSpan.FromSeconds(10)));
            SandboxMachine.Shell($"chown 0:6 {Path} && chmod 660 {Path}"); // As melody.devices does it for the group of the disks.
        }

        internal string Path { get; }

        public void Dispose() => Assert.IsTrue(SpinWait.SpinUntil(static () => SandboxMachine.Shell("rmmod scsi_debug 2>/dev/null; [ -e /sys/module/scsi_debug ] && echo used || true").Length == 0, TimeSpan.FromSeconds(10)));
    }
}
