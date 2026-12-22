// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Input;

namespace XenoAtom.Melody.Tests;

/// <summary>
/// Hotplug messages the kernel dropped: how the drain notices them, and how the device state is read again from sysfs.
/// </summary>
[TestClass]
public sealed class HotplugLossTests
{
    [TestMethod]
    public void EmptyDrain_ReportsNoLoss()
    {
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);

        Assert.AreEqual(0, monitor.PollPendingEvents());
        kernel.Send("add", "/devices/a", "a");
        kernel.Send("add", "/devices/b", "b");
        Assert.AreEqual(2, monitor.PollPendingEvents());
        Assert.AreEqual(0, monitor.PollPendingEvents());
        Assert.AreEqual(0, losses.Count);
    }

    [TestMethod]
    public void Overrun_IsReportedOnceAfterTheQueueWasReadEmpty()
    {
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);
        int waitingAtLoss = -1;
        int devicesAtLoss = -1;
        monitor.EventsLost += _ => (waitingAtLoss, devicesAtLoss) = (kernel.Waiting, monitor.GetDevices().Count);

        kernel.Fail(LinuxError.NoBufferSpace);
        kernel.Send("add", "/devices/a", "a");
        kernel.SendTooLong();
        kernel.Fail(LinuxError.NoBufferSpace);
        kernel.Send("add", "/devices/b", "b");

        Assert.AreEqual(2, monitor.PollPendingEvents(), "The messages after a loss are still handled.");
        CollectionAssert.AreEqual(new[] { LinuxError.NoBufferSpace }, losses);
        Assert.AreEqual(0, waitingAtLoss);
        Assert.AreEqual(2, devicesAtLoss);

        kernel.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(0, monitor.PollPendingEvents());
        Assert.AreEqual(1, losses.Count);
    }

    [TestMethod]
    public void TruncatedMessage_IsALossAndTheNextMessageIsRead()
    {
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);

        kernel.SendTooLong();
        kernel.Send("add", "/devices/a", "a");

        Assert.AreEqual(1, monitor.PollPendingEvents());
        CollectionAssert.AreEqual(new[] { LinuxError.MessageTooLong }, losses);
    }

    [TestMethod]
    public void UnreadableMessage_IsALossOnlyWhenTheKernelSentIt()
    {
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);

        kernel.Send([1, 2, 3], senderPid: 42);
        kernel.SendTooLong(senderPid: 42);
        Assert.AreEqual(0, monitor.PollPendingEvents());
        Assert.AreEqual(0, losses.Count);

        kernel.Send([1, 2, 3]);
        Assert.AreEqual(0, monitor.PollPendingEvents());
        CollectionAssert.AreEqual(new[] { LinuxError.ProtocolError }, losses);
    }

    [TestMethod]
    public void BrokenSocket_EndsTheDrainAndKeepsAskingForSysfs()
    {
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);

        kernel.Fail(LinuxError.BadFileDescriptor);
        kernel.Send("add", "/devices/a", "a");
        Assert.AreEqual(0, monitor.PollPendingEvents());
        Assert.AreEqual(1, kernel.Waiting);
        CollectionAssert.AreEqual(new[] { LinuxError.BadFileDescriptor }, losses);

        kernel.Time.Advance(UeventMonitor.MinLossInterval);
        Assert.AreEqual(1, monitor.PollPendingEvents());
        Assert.AreEqual(2, losses.Count);
    }

    [TestMethod]
    public void Monitor_CannotPollOrSubscribeAfterDisposal()
    {
        var kernel = new FakeKernel();
        var monitor = kernel.CreateMonitor(out _);
        monitor.Dispose();
        monitor.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => monitor.Subscribe());
        Assert.ThrowsExactly<ObjectDisposedException>(() => monitor.PollPendingEvents());
        Assert.AreEqual(0, kernel.Received);
    }

    [TestMethod]
    public void SteadyFlood_EndsEachPollAndAsksForSysfsAtMostOncePerInterval()
    {
        var kernel = new FakeKernel { Flood = true };
        using var monitor = kernel.CreateMonitor(out List<LinuxError> losses);

        // The queue never gets empty: a poll ends by itself and the loss stays pending.
        for (int i = 0; i < 5; i++)
        {
            int before = kernel.Received;
            monitor.PollPendingEvents();
            Assert.AreEqual(UeventMonitor.MaxMessagesPerPoll, kernel.Received - before);
        }

        Assert.AreEqual(0, losses.Count, "The next polls could still empty the queue.");
        for (int i = 1; i <= 2; i++)
        {
            kernel.Time.Advance(UeventMonitor.MinLossInterval);
            monitor.PollPendingEvents();
            monitor.PollPendingEvents();
            Assert.AreEqual(i, losses.Count);
        }

        // The snapshots read during the flood were incomplete, so the end of the flood asks for a last one.
        kernel.Flood = false;
        monitor.PollPendingEvents();
        Assert.AreEqual(2, losses.Count);
        kernel.Time.Advance(UeventMonitor.MinLossInterval);
        monitor.PollPendingEvents();
        Assert.AreEqual(3, losses.Count);
        kernel.Time.Advance(UeventMonitor.MinLossInterval);
        monitor.PollPendingEvents();
        Assert.AreEqual(3, losses.Count);
    }

    [TestMethod]
    public void DrainTimeLimit_SpreadsAFullQueueOverPollsAndAsksForSysfsOnce()
    {
        var kernel = new FakeKernel { ReceiveTime = TimeSpan.FromMilliseconds(1) };
        var losses = new List<LinuxError>();
        using var monitor = new UeventMonitor(kernel.Receive, kernel.Time) { DrainTimeLimit = TimeSpan.FromMilliseconds(4) };
        monitor.EventsLost += losses.Add;
        kernel.Fail(LinuxError.NoBufferSpace);
        for (int i = 0; i < 9; i++) kernel.Send("add", $"/devices/{i}", $"{i}");

        Assert.AreEqual(3, monitor.PollPendingEvents());
        Assert.AreEqual(4, monitor.PollPendingEvents());
        Assert.AreEqual(0, losses.Count);
        Assert.AreEqual(2, monitor.PollPendingEvents());
        Assert.AreEqual(9, monitor.GetDevices().Count);
        CollectionAssert.AreEqual(new[] { LinuxError.NoBufferSpace }, losses);

        kernel.Time.Advance(TimeSpan.FromMinutes(1));
        monitor.PollPendingEvents();
        Assert.AreEqual(1, losses.Count);
    }

    [TestMethod]
    public void DrainTimeLimit_BoundsEveryPollOfASteadyFlood()
    {
        var kernel = new FakeKernel { Flood = true, ReceiveTime = TimeSpan.FromMilliseconds(1) };
        var losses = new List<LinuxError>();
        using var monitor = new UeventMonitor(kernel.Receive, kernel.Time) { DrainTimeLimit = TimeSpan.FromMilliseconds(4) };
        monitor.EventsLost += losses.Add;

        // 1,000 polls take 4 seconds, and sysfs is read a second after the first loss, then every second.
        for (int i = 0; i < 1000; i++)
        {
            long start = kernel.Time.GetTimestamp();
            monitor.PollPendingEvents();
            Assert.AreEqual(TimeSpan.FromMilliseconds(4), kernel.Time.GetElapsedTime(start));
        }

        Assert.AreEqual(3, losses.Count);
    }

    [TestMethod]
    public void Snapshot_RemovesFirstAndKeepsWhatDidNotChange()
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out _);
        sysfs.AddDevice("input", "kept", "input/event1", 13, 65);
        sysfs.AddDevice("input", "replaced", "input/event2", 13, 66);
        sysfs.AddDevice("input", "gone", "input/event3", 13, 67);
        Directory.CreateDirectory(Path.Combine(sysfs.Sys, "module", "loaded"));
        Assert.AreEqual(new DeviceInventoryChanges(3, 0, 0), monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys));
        kernel.Send("add", "/module/loaded", devName: null, subsystem: "module");
        kernel.Send("add", "/module/unloaded", devName: null, subsystem: "module");
        kernel.Send("add", "/class/drm/card0", "dri/card0", subsystem: "drm");
        kernel.Send("change", "/class/input/kept", "input/event1", 13, 65);
        Assert.AreEqual(4, monitor.PollPendingEvents());

        // The new device took the name of the one that went away.
        sysfs.RemoveDevice("input", "gone");
        sysfs.AddDevice("input", "new", "input/event3", 13, 67);
        sysfs.AddDevice("input", "replaced", "input/event9", 13, 73);
        var changes = new List<string>();
        monitor.DeviceChanged += change => changes.Add($"{change.Kind} {change.Device.DevPath} {change.Device.DevName}");

        Assert.AreEqual(new DeviceInventoryChanges(2, 0, 4), monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys));
        CollectionAssert.AreEquivalent(
            new[] { "Removed /class/input/gone input/event3", "Removed /class/input/replaced input/event2", "Removed /module/unloaded ", "Removed /class/drm/card0 dri/card0" },
            changes[..4]);
        CollectionAssert.AreEquivalent(
            new[] { "Added /class/input/new input/event3", "Added /class/input/replaced input/event9" },
            changes[4..]);
        Assert.IsTrue(monitor.GetDevices().Any(d => d.DevPath == "/module/loaded"));

        Assert.AreEqual(default, monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys));
    }

    [TestMethod]
    public void Snapshot_WinsOverEarlierMessagesAndLeavesTheirSequence()
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        using var monitor = kernel.CreateMonitor(out _);
        kernel.Send("add", "/class/input/event1", "input/event1", 13, 65, subsystem: "other");
        monitor.PollPendingEvents();
        ulong sequence = monitor.GetDevices()[0].LastSeqNum;

        sysfs.AddDevice("input", "event1", "input/event1", 13, 65);
        Assert.AreEqual(new DeviceInventoryChanges(0, 1, 0), monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys));
        DeviceNodeInfo device = monitor.GetDevices()[0];
        Assert.AreEqual("input", device.Subsystem);
        Assert.AreEqual(sequence, device.LastSeqNum);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Input_ADeviceKeepsItsReaderWhenItTookANameDuringTheScan(bool lostRemove)
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        using var monitor = new UeventMonitor(kernel.Receive, kernel.Time) { SubsystemFilter = "input" };
        var opened = new List<string>();
        using var input = new InputManager(path => { opened.Add(path); return new EvdevReader(path); });
        var events = new List<MelodyInputEvent>();
        monitor.DeviceChanged += change => input.HandleUeventChange(change, events);
        monitor.EventsLost += _ => monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys);
        sysfs.AddDevice("input", "old", "input/event1", 13, 65);
        monitor.EnumerateSysfsColdplug(["input"], sysfs.Sys);

        int processed = ReplaceInputDevice(sysfs, kernel, monitor.PollPendingEvents, lostRemove);

        Assert.AreEqual("/class/input/new", monitor.GetDevices().Single().DevPath);
        Assert.AreEqual(lostRemove ? 1 : 2, processed, "The unrelated mem message must be filtered out.");
        CollectionAssert.AreEqual(new[] { "/dev/input/event1", "/dev/input/event1" }, opened);
        Assert.AreEqual(1, input.DeviceCount);
        Assert.AreEqual(MelodyInputEventKind.DeviceDisconnected, events.Single().Kind);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DeviceManager_ReappliesPolicyToAReusedInputName(bool lostRemove)
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        var applied = new List<(uint Mode, uint Group)>();
        var applier = new DeviceNodePolicyApplier((_, mode, _, gid) =>
        {
            applied.Add((mode, gid));
            return LinuxResult.Success;
        });
        using var manager = new DeviceManager(new ModuleLoader(_ => LinuxResult.Success), applier, new UeventMonitor(kernel.Receive, kernel.Time));
        sysfs.AddDevice("input", "old", "input/event1", 13, 65);
        manager.InitializeAndColdplug(sysfs.CreateModules(), null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);
        applied.Clear();

        ReplaceInputDevice(sysfs, kernel, manager.PollHotplugEvents, lostRemove);

        Assert.AreEqual("/class/input/new", manager.UeventMonitor.GetDevices("input").Single().DevPath);
        Assert.AreEqual(2, applied.Count, "Both the scan and the live add must apply the node policy.");
        Assert.AreEqual((0x1B0u, SystemDeviceGroups.Input), applied[^1]);
        if (OperatingSystem.IsLinux())
        {
            Assert.AreEqual("../input/event1", new FileInfo(Path.Combine(sysfs.Dev, "char", "13:65")).LinkTarget);
        }
    }

    private static int ReplaceInputDevice(FakeSysfs sysfs, FakeKernel kernel, Func<int> poll, bool lostRemove)
    {
        sysfs.AddDevice("input", "new", "input/event1", 13, 65);
        kernel.Fail(LinuxError.NoBufferSpace);
        kernel.Send("add", "/devices/other", null, subsystem: "mem");
        int processed = 0;
        if (!lostRemove)
        {
            // The scan sees both devices before their remove and add are read.
            processed = poll();
            kernel.Send("remove", "/class/input/old", "input/event1", 13, 65);
        }

        // If remove was lost, reading the last queued message above cleared congestion. The new
        // device's add can arrive before EAGAIN, so the scan removes the old device but already knows the new one.
        sysfs.RemoveDevice("input", "old");
        kernel.Send("add", "/class/input/new", "input/event1", 13, 65);
        return processed + poll();
    }

    [TestMethod]
    public void DeviceManager_TracksBusDevicesWithoutANode()
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        var applier = new DeviceNodePolicyApplier((_, _, _, _) => LinuxResult.Success);
        using var manager = new DeviceManager(new ModuleLoader(_ => LinuxResult.Success), applier, new UeventMonitor(kernel.Receive, kernel.Time));
        manager.InitializeAndColdplug(sysfs.CreateModules(), bootModulesListPath: null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);

        string device = Directory.CreateDirectory(Path.Combine(sysfs.Sys, "bus", "virtio", "devices", "virtio9")).FullName;
        File.WriteAllText(Path.Combine(device, "uevent"), "MODALIAS=virtio:d00000001v00001AF4\n");
        kernel.Fail(LinuxError.NoBufferSpace);
        manager.PollHotplugEvents();
        Assert.AreEqual("virtio:d00000001v00001AF4", manager.UeventMonitor.GetDevices("virtio").Single().Modalias);

        Directory.Delete(device, recursive: true);
        kernel.Time.Advance(UeventMonitor.MinLossInterval);
        kernel.Fail(LinuxError.NoBufferSpace);
        manager.PollHotplugEvents();
        Assert.AreEqual(0, manager.UeventMonitor.GetDevices().Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DeviceManager_ReportsLiveLoadsDuringColdplug(bool fail)
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        var loader = new ModuleLoader(_ => fail ? LinuxError.PermissionDenied : LinuxResult.Success);
        var applier = new DeviceNodePolicyApplier((_, _, _, _) => LinuxResult.Success);
        using var manager = new DeviceManager(loader, applier, new UeventMonitor(kernel.Receive, kernel.Time));
        kernel.Send("add@/devices/virtio9\0ACTION=add\0DEVPATH=/devices/virtio9\0SUBSYSTEM=virtio\0MODALIAS=virtio:d00000001v00001AF4\0SEQNUM=1\0"u8.ToArray());

        var report = manager.InitializeAndColdplug(sysfs.CreateModules(), null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);

        Assert.AreEqual(fail ? 0 : 1, report.ModulesLoaded);
        Assert.AreEqual(fail ? 1 : 0, report.ModulesFailed);
        Assert.AreEqual(fail ? 1 : 0, report.Warnings.Count);
    }

    [TestMethod]
    public void DeviceManager_LossInsideAWaveCountsItsModuleAndDiscoversTheDriverChild()
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        sysfs.AddDevice("input", "event1", "input/event1", 13, 65);
        var loader = new ModuleLoader(_ =>
        {
            sysfs.AddDevice("input", "event2", "input/event2", 13, 66);
            return LinuxResult.Success;
        });
        var applier = new DeviceNodePolicyApplier((_, _, _, _) =>
        {
            sysfs.AddBusDevice("virtio", "virtio9", "virtio:d00000001v00001AF4");
            return LinuxResult.Success;
        });
        using var manager = new DeviceManager(loader, applier, new UeventMonitor(kernel.Receive, kernel.Time));
        kernel.Fail(LinuxError.NoBufferSpace);
        var report = manager.InitializeAndColdplug(sysfs.CreateModules(), null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);

        Assert.AreEqual(1, report.ModulesLoaded);
        Assert.AreEqual(2, report.ColdplugWaves);
        Assert.AreEqual(2, report.NodesConfigured);
        Assert.AreEqual(2, manager.UeventMonitor.GetDevices("input").Count);
    }

    [TestMethod]
    public void DeviceManager_ReloadWhileALossIsPendingUsesTheNewDatabaseAndKeepsTheSocket()
    {
        using var sysfs = new FakeSysfs();
        var kernel = new FakeKernel();
        var logger = new BoundedRingLogger();
        var loaded = new List<string>();
        var loader = new ModuleLoader(path => { loaded.Add(Path.GetFileName(path)); return LinuxResult.Success; });
        var applier = new DeviceNodePolicyApplier((_, _, _, _) => LinuxResult.Success);
        using var manager = new DeviceManager(loader, applier, new UeventMonitor(kernel.Receive, kernel.Time), logger);
        sysfs.AddBusDevice("virtio", "virtio9", "virtio:d00000001v00001AF4");
        manager.InitializeAndColdplug(Path.Combine(sysfs.Sys, "early"), null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);
        kernel.Fail(LinuxError.NoBufferSpace);
        manager.PollHotplugEvents();
        kernel.Fail(LinuxError.NoBufferSpace);
        manager.PollHotplugEvents();

        sysfs.AddDevice("input", "event1", "input/event1", 13, 65);
        var report = manager.ReloadModulesAndColdplug(sysfs.CreateModules(), TimeSpan.Zero);
        Assert.AreEqual(1, report.ModulesLoaded);
        Assert.AreEqual(1, logger.GetRecentEntries().Count(e => e.Message.Contains("lost", StringComparison.Ordinal)));
        sysfs.RemoveDevice("input", "event1");
        kernel.Time.Advance(UeventMonitor.MinLossInterval);
        manager.PollHotplugEvents();
        Assert.AreEqual(0, manager.UeventMonitor.GetDevices("input").Count);
        Assert.AreEqual(2, logger.GetRecentEntries().Count(e => e.Message.Contains("lost", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(new[] { "virtio_net.ko.gz" }, loaded);
    }

    [TestMethod]
    public void DeviceManager_ReconcilesDevicesModulesAndNodesAfterAnOverrun()
    {
        using var sysfs = new FakeSysfs();
        string modules = sysfs.CreateModules();
        sysfs.AddDevice("virtio-ports", "vport0p1", "vport0p1", 249, 1, ("name", "first.port"));
        sysfs.AddDevice("block", "vda", "vda", 254, 0);

        var kernel = new FakeKernel();
        var logger = new BoundedRingLogger();
        var loaded = new List<string>();
        var applied = new List<string>();
        var loader = new ModuleLoader(path =>
        {
            loaded.Add(Path.GetFileName(path));
            // The driver finds a device: its message waits in the queue, for the next poll.
            sysfs.AddDevice("net", "tap0", "net/tap0", 10, 200);
            kernel.Send("add", "/class/net/tap0", "net/tap0", 10, 200, "net");
            return LinuxResult.Success;
        });
        var applier = new DeviceNodePolicyApplier((path, mode, _, gid) =>
        {
            applied.Add($"{Path.GetRelativePath(sysfs.Dev, path).Replace('\\', '/')} {Convert.ToString(mode, 8)} {gid}");
            return LinuxResult.Success;
        });
        using var manager = new DeviceManager(loader, applier, new UeventMonitor(kernel.Receive, kernel.Time), logger);
        manager.InitializeAndColdplug(modules, bootModulesListPath: null, sysfs.Sys, sysfs.Dev, TimeSpan.Zero);
        Assert.AreEqual(0, manager.PollHotplugEvents());
        applied.Clear();

        // Lost: the disk went away, an input device and a virtio device that needs a driver appeared, the port was replaced
        // by one with another name, and the kernel made its node again with its own rights.
        kernel.Fail(LinuxError.NoBufferSpace);
        kernel.Fail(LinuxError.NoBufferSpace);
        sysfs.RemoveDevice("block", "vda");
        sysfs.AddDevice("input", "event5", "input/event5", 13, 69);
        sysfs.AddDevice("virtio-ports", "vport0p1", "vport0p1", 249, 1, ("name", "second.port"));
        sysfs.AddBusDevice("virtio", "virtio9", "virtio:d00000001v00001AF4");

        Assert.AreEqual(0, manager.PollHotplugEvents());
        CollectionAssert.AreEqual(new[] { "virtio_net.ko.gz" }, loaded);
        Assert.AreEqual(1, kernel.Waiting, "The events of the reconciliation are not drained by it.");
        CollectionAssert.AreEquivalent(new[] { "vport0p1 600 0", $"input/event5 660 {SystemDeviceGroups.Input}" }, applied);
        CollectionAssert.AreEquivalent(new[] { "vport0p1", "input/event5" }, manager.UeventMonitor.GetDevices().Select(d => d.DevName).ToArray());
        if (OperatingSystem.IsLinux())
        {
            Assert.IsFalse(IsLink(Path.Combine(sysfs.Dev, "block", "254:0")));
            Assert.IsFalse(IsLink(Path.Combine(sysfs.Dev, "virtio-ports", "first.port")));
            Assert.AreEqual("../vport0p1", new FileInfo(Path.Combine(sysfs.Dev, "virtio-ports", "second.port")).LinkTarget);
            Assert.AreEqual("../input/event5", new FileInfo(Path.Combine(sysfs.Dev, "char", "13:69")).LinkTarget);
        }

        MelodyLogEntry warning = logger.GetRecentEntries().Single(e => e.Level == MelodyLogLevel.Warn && e.Message.Contains("lost", StringComparison.Ordinal));
        StringAssert.Contains(warning.Message, "ENOBUFS");
        StringAssert.Contains(warning.Message, "1 added, 0 changed, 1 removed, 1 module(s) loaded, 2 /dev node(s)");

        // The next poll handles the device of the new driver, without another scan.
        applied.Clear();
        kernel.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, manager.PollHotplugEvents());
        CollectionAssert.AreEqual(new[] { "net/tap0 600 0" }, applied);
    }

    [TestMethod]
    public void Symlinks_OfAReplacedDeviceAreKept()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Requires /dev names with a colon.");
        using var sysfs = new FakeSysfs();
        var applier = new DeviceNodePolicyApplier((_, _, _, _) => LinuxResult.Success);
        var first = new DeviceNodeInfo("/devices/first", "input", "input/event1", 13, 65, 0);
        applier.ApplyDevice(first, sysfs.Sys, sysfs.Dev);
        applier.ApplyDevice(first with { DevPath = "/devices/second", DevName = "input/mouse1" }, sysfs.Sys, sysfs.Dev);

        Assert.AreEqual(0, applier.RemoveDeviceSymlinks("/devices/first"), "The number belongs to the second device now.");
        Assert.AreEqual("../input/mouse1", new FileInfo(Path.Combine(sysfs.Dev, "char", "13:65")).LinkTarget);
        Assert.AreEqual(1, applier.RemoveDeviceSymlinks("/devices/second"));
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>The receive side of the uevent socket: what waits in its queue, in order.</summary>
    private sealed class FakeKernel
    {
        private readonly Queue<(byte[]? Message, LinuxError Error, uint SenderPid)> _queue = new();
        private int _sequence;

        public ManualTimeProvider Time { get; } = new();

        /// <summary>Gets or sets whether messages are lost and sent faster than they are read.</summary>
        public bool Flood { get; set; }

        /// <summary>Gets or sets the time that passes while a message is read.</summary>
        public TimeSpan ReceiveTime { get; set; }

        public int Received { get; private set; }

        public int Waiting => _queue.Count;

        public UeventMonitor CreateMonitor(out List<LinuxError> losses)
        {
            var monitor = new UeventMonitor(Receive, Time);
            var seen = losses = [];
            monitor.EventsLost += seen.Add;
            return monitor;
        }

        public void Send(string action, string devPath, string? devName, int major = 1, int minor = 1, string subsystem = "input")
        {
            string node = devName is null ? "" : $"DEVNAME={devName}\0MAJOR={major}\0MINOR={minor}\0";
            Send(Encoding.UTF8.GetBytes($"{action}@{devPath}\0ACTION={action}\0DEVPATH={devPath}\0SUBSYSTEM={subsystem}\0{node}SEQNUM={++_sequence}\0"));
        }

        public void Send(byte[] message, uint senderPid = 0) => _queue.Enqueue((message, LinuxError.None, senderPid));

        public void SendTooLong(uint senderPid = 0) => Send(new byte[100_000], senderPid);

        public void Fail(LinuxError error) => _queue.Enqueue((null, error, 0));

        public LinuxResult<int> Receive(Span<byte> buffer, out SockAddrNl sender)
        {
            sender = default;
            Received++;
            Time.Advance(ReceiveTime);
            if (Flood)
            {
                if (Received % 100 == 1) return LinuxError.NoBufferSpace;
                Send("change", "/devices/flood", "flood");
            }

            if (!_queue.TryDequeue(out var next)) return LinuxError.TryAgain;
            if (next.Message is null) return next.Error;
            sender.Family = (ushort)SocketDomain.Netlink;
            sender.Pid = next.SenderPid;
            if (next.Message.Length > buffer.Length) return LinuxError.MessageTooLong;
            next.Message.CopyTo(buffer);
            return LinuxResult<int>.Success(next.Message.Length);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    private sealed class FakeSysfs : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("melody-hotplug-").FullName;

        public FakeSysfs()
        {
            Directory.CreateDirectory(Dev);
            Directory.CreateDirectory(Path.Combine(Sys, "bus"));
        }

        public string Sys => Path.Combine(_root, "sys");

        public string Dev => Path.Combine(_root, "dev");

        public void AddDevice(string subsystem, string name, string devName, int major, int minor, params ReadOnlySpan<(string Name, string Value)> attributes)
        {
            string directory = Path.Combine(Sys, "class", subsystem, name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "uevent"), $"MAJOR={major}\nMINOR={minor}\nDEVNAME={devName}\n");
            foreach (var attribute in attributes) File.WriteAllText(Path.Combine(directory, attribute.Name), attribute.Value + "\n");
        }

        public void RemoveDevice(string subsystem, string name) => Directory.Delete(Path.Combine(Sys, "class", subsystem, name), recursive: true);

        public void AddBusDevice(string bus, string name, string modalias)
        {
            string directory = Path.Combine(Sys, "bus", bus, "devices", name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "modalias"), modalias + "\n");
        }

        public string CreateModules()
        {
            string modules = Path.Combine(_root, "modules");
            Directory.CreateDirectory(modules);
            File.WriteAllText(Path.Combine(modules, "modules.dep"), "kernel/drivers/net/virtio_net.ko.gz:\n");
            File.WriteAllText(Path.Combine(modules, "modules.alias"), "alias virtio:d00000001v* virtio_net\n");
            return modules;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
