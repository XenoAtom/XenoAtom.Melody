// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Input;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class DevicesAndInputTests
{
    [TestMethod]
    public void LinksAreResolvedForSysfsButRejectedForSourceAndGenerationTrees()
    {
        string root = Directory.CreateTempSubdirectory("melody-links-").FullName;
        try
        {
            string physical = Path.Combine(root, "devices", "input1");
            string classes = Path.Combine(root, "class", "input");
            Directory.CreateDirectory(physical);
            Directory.CreateDirectory(classes);
            File.WriteAllText(Path.Combine(physical, "uevent"), "DEVNAME=input/event1\n");
            string link = Path.Combine(classes, "event1");
            try { Directory.CreateSymbolicLink(link, physical); }
            catch (UnauthorizedAccessException) { Assert.Inconclusive("Symbolic link creation is not permitted on this host."); }
            using var monitor = new UeventMonitor();
            monitor.EnumerateSysfsColdplug(["input"], root);
            Assert.AreEqual("/devices/input1", monitor.GetDevices()[0].DevPath);
            Exception error = Assert.Throws<Exception>(() => GenerationStore.ComputeSourceIdentity(new SourceIdentityInputs { SourceRoot = link }));
            Assert.IsTrue(error is UnauthorizedAccessException or LinuxException);
            var store = new GenerationStore(root);
            string stage = Path.Combine(root, "staged");
            Directory.CreateDirectory(stage);
            Directory.CreateSymbolicLink(Path.Combine(stage, "linked"), physical);
            Assert.Throws<Exception>(() => store.StageAndInstallGeneration("bad", stage, []));
            Assert.IsFalse(Directory.Exists(store.GetGenerationDirectory("bad")));
            Assert.AreEqual("DEVNAME=input/event1\n", File.ReadAllText(Path.Combine(physical, "uevent")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void BusyMountIsNotReportedAsVerifiedSuccess()
    {
        var result = EarlySystemInit.FromMountResult("/melody", "ext4", LinuxError.Busy);
        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(LinuxError.Busy, result.Error);
    }

    [TestMethod]
    public void RemovedDevicesCannotBeResurrectedByStaleEvents()
    {
        using var monitor = new UeventMonitor();
        UeventMessage Message(string action, int seq)
        {
            Assert.IsTrue(UeventMessage.TryParse(Encoding.UTF8.GetBytes(
                $"{action}@/devices/input1\0ACTION={action}\0DEVPATH=/devices/input1\0SUBSYSTEM=input\0DEVNAME=input/event1\0SEQNUM={seq}\0"),
                out var message));
            return message!;
        }
        Assert.IsTrue(monitor.ProcessUevent(Message("add", 10)));
        Assert.IsTrue(monitor.ProcessUevent(Message("remove", 20)));
        Assert.IsFalse(monitor.ProcessUevent(Message("add", 15)));
        Assert.AreEqual(0, monitor.GetDevices().Count);
        Assert.IsNull(new DeviceNodeInfo("/devices/x", "input", "../outside", null, null, 0).FullDevicePath);
    }

    [TestMethod]
    public void SynDroppedReleasesStaleModifiersAtTheNextReport()
    {
        using var reader = new EvdevReader("keyboard");
        var output = new List<MelodyInputEvent>();
        reader.ProcessRawBytes(SerializeEvents(
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyLeftShift, 1),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynDropped, 0),
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyLeftShift, 0),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Key, 30, 1),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0)), output);
        Assert.AreEqual(KeyModifiers.None, reader.Modifiers);
        Assert.AreEqual('a', output.Last(e => e.Code == 30).Character);
        Assert.IsTrue(output.Any(e => e.Code == UsKeyMap.KeyLeftShift && e.Transition == KeyTransition.Release));
    }

    [TestMethod]
    public void DuplicateCapsPressDoesNotToggleTwice_AndMotionCannotWrap()
    {
        using var reader = new EvdevReader("keyboard");
        var output = new List<MelodyInputEvent>();
        reader.ProcessRawBytes(SerializeEvents(
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyCapsLock, 1),
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyCapsLock, 1),
            MakeEvent(EvdevEventType.Rel, EvdevReader.RelX, int.MaxValue),
            MakeEvent(EvdevEventType.Rel, EvdevReader.RelX, 100),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0)), output);
        Assert.AreEqual(KeyModifiers.CapsLock, reader.Modifiers);
        Assert.AreEqual(int.MaxValue, output.Last().X);
        reader.HandleDisconnect(output);
        Assert.AreEqual(KeyModifiers.None, reader.Modifiers);
    }

    [TestMethod]
    public void ReAddingSameInputReaderDoesNotDisposeIt()
    {
        using var manager = new InputManager();
        var reader = new EvdevReader("keyboard");
        manager.AddReader(reader);
        manager.AddReader(reader);
        reader.ProcessEvent(MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0), []);
        Assert.AreEqual(1, manager.DeviceCount);
    }

    [TestMethod]
    public void EarlySystemInit_ClockSanityCheck()
    {
        Assert.IsTrue(EarlySystemInit.IsClockPlausible(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)));
        Assert.IsFalse(EarlySystemInit.IsClockPlausible(new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.IsFalse(EarlySystemInit.IsClockPlausible(new DateTimeOffset(2150, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [TestMethod]
    public void ModuleLoader_TopologicalDependencies_CycleDetection_AndEExistIdempotency()
    {
        const string depContent = """
            # Sample modules.dep
            kernel/drivers/virtio/virtio.ko:
            kernel/drivers/virtio/virtio_ring.ko:
            kernel/drivers/virtio/virtio_pci.ko: kernel/drivers/virtio/virtio.ko kernel/drivers/virtio/virtio_ring.ko
            kernel/drivers/block/virtio_blk.ko: kernel/drivers/virtio/virtio_pci.ko
            """;

        IReadOnlyList<ModuleDependencyEntry> entries = ModuleLoader.ParseModulesDep(depContent);
        IReadOnlyList<ModuleDependencyEntry> order = ModuleLoader.ResolveLoadOrder(entries, ["virtio-blk"]);

        string[] names = [.. order.Select(static e => e.ModuleName)];
        CollectionAssert.AreEqual(new[] { "virtio", "virtio_ring", "virtio_pci", "virtio_blk" }, names);

        // Cycle must throw InvalidDataException.
        const string cyclic = """
            a.ko: b.ko
            b.ko: a.ko
            """;
        IReadOnlyList<ModuleDependencyEntry> cyclicEntries = ModuleLoader.ParseModulesDep(cyclic);
        Assert.ThrowsExactly<InvalidDataException>(() => ModuleLoader.ResolveLoadOrder(cyclicEntries, ["a"]));

        // Loader treats EEXIST as already-loaded success.
        var loaded = new List<string>();
        var loader = new ModuleLoader(path =>
        {
            loaded.Add(path);
            return path.EndsWith("virtio.ko", StringComparison.Ordinal) ? LinuxError.FileExists : LinuxResult.Success;
        });

        ModuleLoadReport report = loader.LoadModulePaths(["/lib/modules/6.12/virtio.ko", "/lib/modules/6.12/virtio_blk.ko"]);
        Assert.IsTrue(report.AllSucceeded);
        Assert.IsTrue(report.Items[0].AlreadyLoaded);
        Assert.IsFalse(report.Items[1].AlreadyLoaded);
    }

    [TestMethod]
    public void UeventMonitor_ReconcilesColdplugHotplugAndIgnoresStaleSequences()
    {
        using var monitor = new UeventMonitor();
        var observed = new List<DeviceChangeEvent>();
        monitor.DeviceChanged += observed.Add;

        monitor.ApplyColdplugSnapshot([
            new DeviceNodeInfo("/devices/pci0/input0", "input", "input/event0", 13, 64, LastSeqNum: 0),
        ]);
        Assert.AreEqual(1, monitor.GetDevices("input").Count);

        byte[] addUevent = Encoding.UTF8.GetBytes("add@/devices/pci0/input1\0ACTION=add\0DEVPATH=/devices/pci0/input1\0SUBSYSTEM=input\0DEVNAME=input/event1\0MAJOR=13\0MINOR=65\0SEQNUM=20\0");
        Assert.IsTrue(UeventMessage.TryParse(addUevent, out UeventMessage? addMsg));
        Assert.IsTrue(monitor.ProcessUevent(addMsg!));
        Assert.AreEqual(2, monitor.GetDevices("input").Count);

        // Stale sequence (SEQNUM=10 < 20) must be ignored.
        byte[] staleRemove = Encoding.UTF8.GetBytes("remove@/devices/pci0/input1\0ACTION=remove\0DEVPATH=/devices/pci0/input1\0SUBSYSTEM=input\0SEQNUM=10\0");
        Assert.IsTrue(UeventMessage.TryParse(staleRemove, out UeventMessage? staleMsg));
        Assert.IsFalse(monitor.ProcessUevent(staleMsg!));
        Assert.AreEqual(2, monitor.GetDevices("input").Count);

        // Newer remove (SEQNUM=25) removes device cleanly.
        byte[] realRemove = Encoding.UTF8.GetBytes("remove@/devices/pci0/input1\0ACTION=remove\0DEVPATH=/devices/pci0/input1\0SUBSYSTEM=input\0SEQNUM=25\0");
        Assert.IsTrue(UeventMessage.TryParse(realRemove, out UeventMessage? removeMsg));
        Assert.IsTrue(monitor.ProcessUevent(removeMsg!));
        Assert.AreEqual(1, monitor.GetDevices("input").Count);
        Assert.AreEqual(DeviceChangeKind.Removed, observed[^1].Kind);
    }

    [TestMethod]
    public void EvdevReader_PartialReads_ShiftCapsLock_SynDropped_AndTabletScaling()
    {
        using var reader = new EvdevReader("/dev/input/event0", displayWidth: 1280, displayHeight: 720);
        // QEMU virtio-tablet-pci reports absolute axes in 0..32767.
        reader.ConfigureAbsoluteAxes(
            new EvdevAbsInfo { Minimum = 0, Maximum = 32767 },
            new EvdevAbsInfo { Minimum = 0, Maximum = 32767 });

        var events = new List<MelodyInputEvent>();

        // Test Shift + 'a' (KEY_LEFTSHIFT=42, KEY_A=30) fed in awkward 7-byte partial chunks!
        byte[] rawStream = SerializeEvents(
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyLeftShift, 1),
            MakeEvent(EvdevEventType.Key, 30, 1), // 'A'
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyLeftShift, 0),
            MakeEvent(EvdevEventType.Key, UsKeyMap.KeyCapsLock, 1),
            MakeEvent(EvdevEventType.Key, 30, 1), // CapsLock active -> 'A'
            MakeEvent(EvdevEventType.Key, 2, 1),  // KEY_1 with CapsLock (no shift) -> '1'
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0));

        for (int i = 0; i < rawStream.Length; i += 7)
        {
            int len = Math.Min(7, rawStream.Length - i);
            reader.ProcessRawBytes(rawStream.AsSpan(i, len), events);
        }

        Assert.AreEqual('A', events.First(e => e.Code == 30 && e.Transition == KeyTransition.Press).Character);
        var key1Events = events.Where(e => e.Code == 2).ToList();
        Assert.AreEqual(1, key1Events.Count);
        Assert.AreEqual('1', key1Events[0].Character);

        // Test virtio-tablet 0..32767 -> 1280x720 pixel normalization (origin, center, max corner).
        events.Clear();
        reader.ProcessRawBytes(SerializeEvents(
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsX, 0),
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsY, 0),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsX, 16384),
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsY, 16384),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsX, 32767),
            MakeEvent(EvdevEventType.Abs, EvdevReader.AbsY, 32767),
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0)), events);

        Assert.AreEqual(3, events.Count);
        Assert.AreEqual((0, 0), (events[0].X, events[0].Y));
        Assert.AreEqual((640, 360), (events[1].X, events[1].Y));
        Assert.AreEqual((1279, 719), (events[2].X, events[2].Y));

        // Test SYN_DROPPED resync: events between SYN_DROPPED and next SYN_REPORT must be dropped.
        events.Clear();
        reader.ProcessRawBytes(SerializeEvents(
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynDropped, 0),
            MakeEvent(EvdevEventType.Key, 16, 1), // stale 'q' during drop window -> skipped
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0),
            MakeEvent(EvdevEventType.Key, 17, 1), // valid 'W' (CapsLock still on) after resync
            MakeEvent(EvdevEventType.Syn, EvdevReader.SynReport, 0)), events);

        Assert.AreEqual(MelodyInputEventKind.SyncDropped, events[0].Kind);
        Assert.IsFalse(events.Any(e => e.Code == 16));
        Assert.IsTrue(events.Any(e => e.Code == 17 && e.Character == 'W'));

        // Disconnect releases all held keys so none stay stuck.
        events.Clear();
        reader.HandleDisconnect(events);
        Assert.IsTrue(events.Any(e => e.Kind == MelodyInputEventKind.Key && e.Code == 17 && e.Transition == KeyTransition.Release));
        Assert.AreEqual(MelodyInputEventKind.DeviceDisconnected, events[^1].Kind);
    }

    private static InputEvent MakeEvent(EvdevEventType type, ushort code, int value) =>
        new() { Seconds = 1, Microseconds = 500, Type = type, Code = code, Value = value };

    private static byte[] SerializeEvents(params InputEvent[] events)
    {
        int size = Marshal.SizeOf<InputEvent>();
        byte[] buf = new byte[size * events.Length];
        for (int i = 0; i < events.Length; i++)
        {
            InputEvent ev = events[i];
            MemoryMarshal.Write(buf.AsSpan(i * size, size), in ev);
        }

        return buf;
    }
}
