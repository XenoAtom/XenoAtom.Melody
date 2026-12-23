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

    [TestMethod]
    public void ModaliasMatcher_SupportsWildcardsCharacterClassesAndEscapes()
    {
        Assert.IsTrue(ModaliasMatcher.IsMatch("pci:v00001AF4d*sv*sd*bc*sc*i*", "pci:v00001AF4d00001042sv00001AF4sd00000002bc01sc00i00"));
        Assert.IsFalse(ModaliasMatcher.IsMatch("pci:v00001AF4d*sv*sd*bc*sc*i*", "pci:v00008086d0000100Esv00001AF4sd00001100bc02sc00i00"));
        Assert.IsTrue(ModaliasMatcher.IsMatch("virtio:d0000001[0-2]v*", "virtio:d00000010v00001AF4"));
        Assert.IsTrue(ModaliasMatcher.IsMatch("virtio:d0000001[0-2]v*", "virtio:d00000012v00001AF4"));
        Assert.IsFalse(ModaliasMatcher.IsMatch("virtio:d0000001[0-2]v*", "virtio:d00000013v00001AF4"));
        Assert.IsTrue(ModaliasMatcher.IsMatch("usb:v*p*d*dc[!0]9*", "usb:v1234p5678d0100dc19ff"));
        Assert.IsFalse(ModaliasMatcher.IsMatch("usb:v*p*d*dc[!0]9*", "usb:v1234p5678d0100dc09ff"));
        Assert.IsTrue(ModaliasMatcher.IsMatch("hid:b?003*", "hid:b0003g0001v00000627p00000001"));
        Assert.IsTrue(ModaliasMatcher.IsMatch(@"literal\*star", "literal*star"));
        Assert.IsFalse(ModaliasMatcher.IsMatch(@"literal\*star", "literalXstar"));
    }

    [TestMethod]
    public void KernelModuleDatabase_ResolvesModaliasesSoftDepsHardDepsAndBuiltins()
    {
        const string dep = """
            kernel/crypto/crc32c_generic.ko.gz:
            kernel/fs/mbcache.ko.gz:
            kernel/fs/jbd2/jbd2.ko.gz:
            kernel/fs/ext4/ext4.ko.gz: kernel/fs/mbcache.ko.gz kernel/fs/jbd2/jbd2.ko.gz
            kernel/drivers/virtio/virtio.ko.gz:
            kernel/drivers/virtio/virtio_pci.ko.gz: kernel/drivers/virtio/virtio.ko.gz
            kernel/drivers/net/virtio_net.ko.gz: kernel/drivers/virtio/virtio.ko.gz
            """;
        const string alias = """
            alias fs-ext4 ext4
            alias crc32c crc32c_generic
            alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci
            alias virtio:d00000001v* virtio_net
            alias usb:v*p*d*dc*dsc*dp*ic03isc*ip*in* usbhid
            """;
        const string softdep = """
            softdep ext4 pre: crc32c
            """;
        const string builtin = """
            kernel/drivers/hid/usbhid/usbhid.ko
            """;

        var db = KernelModuleDatabase.Parse("/lib/modules/6.12.120-0-lts", dep, alias, softdep, builtin);

        // fs-ext4 must load pre-softdep crc32c_generic BEFORE hard deps mbcache/jbd2 and ext4!
        IReadOnlyList<string> ext4Plan = db.ResolveLoadPlan("fs-ext4");
        CollectionAssert.AreEqual(
            new[]
            {
                "/lib/modules/6.12.120-0-lts/kernel/crypto/crc32c_generic.ko.gz",
                "/lib/modules/6.12.120-0-lts/kernel/fs/mbcache.ko.gz",
                "/lib/modules/6.12.120-0-lts/kernel/fs/jbd2/jbd2.ko.gz",
                "/lib/modules/6.12.120-0-lts/kernel/fs/ext4/ext4.ko.gz",
            },
            ext4Plan.ToArray());

        // Hardware PCI modalias resolves virtio -> virtio_pci.
        IReadOnlyList<string> pciPlan = db.ResolveLoadPlan("pci:v00001AF4d00001041sv00001AF4sd00000001bc02sc00i00");
        CollectionAssert.AreEqual(
            new[]
            {
                "/lib/modules/6.12.120-0-lts/kernel/drivers/virtio/virtio.ko.gz",
                "/lib/modules/6.12.120-0-lts/kernel/drivers/virtio/virtio_pci.ko.gz",
            },
            pciPlan.ToArray());

        // Built-in module requires no finit_module call.
        Assert.IsTrue(db.IsBuiltin("usbhid"));
        Assert.AreEqual(0, db.ResolveLoadPlan("usb:v0627p0001d0000dc00dsc00dp00ic03isc01ip01in00").Count);
    }

    [TestMethod]
    public void DeviceNodeRules_AssignsLeastPrivilegePermissionsAndFailsClosed()
    {
        Assert.AreEqual(new DeviceNodePolicy(0x1B6, 0, SystemDeviceGroups.Root, "root"), DeviceNodeRules.Resolve("mem", "null"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B6, 0, SystemDeviceGroups.Root, "root"), DeviceNodeRules.Resolve("mem", "urandom"));
        Assert.AreEqual(new DeviceNodePolicy(0x180, 0, SystemDeviceGroups.Root, "root"), DeviceNodeRules.Resolve("tty", "console"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B6, 0, SystemDeviceGroups.Tty, "tty"), DeviceNodeRules.Resolve("tty", "ptmx"));
        Assert.AreEqual(new DeviceNodePolicy(0x190, 0, SystemDeviceGroups.Tty, "tty"), DeviceNodeRules.Resolve("tty", "tty1"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Tty, "tty"), DeviceNodeRules.Resolve("tty", "ttyS0"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Video, "video"), DeviceNodeRules.Resolve("drm", "dri/card0"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Render, "render"), DeviceNodeRules.Resolve("drm", "dri/renderD128"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Input, "input"), DeviceNodeRules.Resolve("input", "input/event0"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Input, "input"), DeviceNodeRules.Resolve("hidraw", "hidraw0"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Audio, "audio"), DeviceNodeRules.Resolve("sound", "snd/pcmC0D0p"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Disk, "disk"), DeviceNodeRules.Resolve("block", "vda"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Plugdev, "plugdev"), DeviceNodeRules.Resolve("usb", "bus/usb/001/002"));
        Assert.AreEqual(new DeviceNodePolicy(0x1B0, 0, SystemDeviceGroups.Kvm, "kvm"), DeviceNodeRules.Resolve("misc", "kvm"));

        // Virtio-serial ports & unknown devices fail closed to 0600 root:root.
        Assert.AreEqual(DeviceNodeRules.DefaultFailClosed, DeviceNodeRules.Resolve("virtio-ports", "vport0p1"));
        Assert.AreEqual(DeviceNodeRules.DefaultFailClosed, DeviceNodeRules.Resolve("misc", "unknown_hw"));
    }

    [TestMethod]
    public void DeviceManager_ColdplugAndRuntimeHotplug_AutoloadModulesAndApplyDevRights()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-devmgr-").FullName;
        try
        {
            string sysRoot = Path.Combine(tempRoot, "sys");
            string devRoot = Path.Combine(tempRoot, "dev");
            string modRoot = Path.Combine(tempRoot, "modules", "6.12.120-0-lts");
            Directory.CreateDirectory(Path.Combine(sysRoot, "devices", "pci0", "slot01"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "class", "virtio-ports", "vport0p1"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "class", "drm", "card0"));
            Directory.CreateDirectory(devRoot);
            Directory.CreateDirectory(modRoot);

            File.WriteAllText(Path.Combine(sysRoot, "devices", "pci0", "slot01", "modalias"), "pci:v00001AF4d00001050sv00001AF4sd00001100bc03sc00i00\n");
            File.WriteAllText(Path.Combine(sysRoot, "class", "virtio-ports", "vport0p1", "uevent"), "DEVNAME=vport0p1\nMAJOR=249\nMINOR=1\n");
            File.WriteAllText(Path.Combine(sysRoot, "class", "virtio-ports", "vport0p1", "name"), "org.xenoatom.melody.dev.0\n");
            File.WriteAllText(Path.Combine(sysRoot, "class", "drm", "card0", "uevent"), "DEVNAME=dri/card0\nMAJOR=226\nMINOR=0\n");

            File.WriteAllText(Path.Combine(modRoot, "modules.dep"), """
                kernel/drivers/virtio/virtio.ko.gz:
                kernel/drivers/virtio/virtio_pci.ko.gz: kernel/drivers/virtio/virtio.ko.gz
                kernel/drivers/net/virtio_net.ko.gz: kernel/drivers/virtio/virtio.ko.gz
                kernel/crypto/crc32c_generic.ko.gz:
                kernel/fs/ext4/ext4.ko.gz:
                """);
            File.WriteAllText(Path.Combine(modRoot, "modules.alias"), """
                alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci
                alias virtio:d00000001v* virtio_net
                alias fs-ext4 ext4
                alias crc32c crc32c_generic
                """);
            File.WriteAllText(Path.Combine(modRoot, "modules.softdep"), "softdep ext4 pre: crc32c\n");

            var loadedModules = new List<string>();
            var appliedNodes = new Dictionary<string, (uint Mode, uint Uid, uint Gid)>(StringComparer.Ordinal);
            var loader = new ModuleLoader(path =>
            {
                loadedModules.Add(path);
                return LinuxResult.Success;
            });
            var applier = new DeviceNodePolicyApplier((path, mode, uid, gid) =>
            {
                appliedNodes[Path.GetRelativePath(devRoot, path).Replace('\\', '/')] = (mode, uid, gid);
                return LinuxResult.Success;
            });

            using var manager = new DeviceManager(loader, applier);
            DeviceManagerReport report = manager.InitializeAndColdplug(
                modulesRootDirectory: modRoot,
                bootModulesListPath: null,
                sysfsRoot: sysRoot,
                devRoot: devRoot,
                waveSettleDelay: TimeSpan.Zero);

            Assert.AreEqual(2, report.ModulesLoaded, "Coldplug should load virtio.ko.gz then virtio_pci.ko.gz.");
            Assert.AreEqual(0, report.ModulesFailed);
            Assert.IsTrue(appliedNodes.TryGetValue("dri/card0", out var cardAttrs));
            Assert.AreEqual((0x1B0u, 0u, SystemDeviceGroups.Video), cardAttrs);
            Assert.IsTrue(appliedNodes.TryGetValue("vport0p1", out var vportAttrs));
            Assert.AreEqual((0x180u, 0u, SystemDeviceGroups.Root), vportAttrs);

            // Live hotplug ADD uevent for a newly plugged virtio_net NIC triggers automatic module load!
            byte[] hotplugNet = Encoding.UTF8.GetBytes(
                "add@/devices/pci0000:00/virtio9\0ACTION=add\0DEVPATH=/devices/pci0000:00/virtio9\0SUBSYSTEM=virtio\0MODALIAS=virtio:d00000001v00001AF4\0SEQNUM=50\0");
            Assert.IsTrue(UeventMessage.TryParse(hotplugNet, out UeventMessage? netMsg));
            Assert.IsTrue(manager.ProcessHotplugMessage(netMsg!));
            Assert.IsTrue(loadedModules.Any(p => p.EndsWith("virtio_net.ko.gz", StringComparison.Ordinal)));

            // Live hotplug ADD for an input device sets 0660 root:input.
            byte[] hotplugInput = Encoding.UTF8.GetBytes(
                "add@/devices/pci0000:00/input/input5/event5\0ACTION=add\0DEVPATH=/devices/pci0000:00/input/input5/event5\0SUBSYSTEM=input\0DEVNAME=input/event5\0MAJOR=13\0MINOR=69\0SEQNUM=51\0");
            Assert.IsTrue(UeventMessage.TryParse(hotplugInput, out UeventMessage? inputMsg));
            Assert.IsTrue(manager.ProcessHotplugMessage(inputMsg!));
            Assert.IsTrue(appliedNodes.TryGetValue("input/event5", out var evAttrs));
            Assert.AreEqual((0x1B0u, 0u, SystemDeviceGroups.Input), evAttrs);

            // Filesystem autoload resolves fs-ext4 + softdep pre: crc32c!
            ModuleLoadReport fsReport = manager.ModuleLoader.LoadFileSystem("ext4");
            Assert.IsTrue(fsReport.AllSucceeded);
            Assert.AreEqual(2, fsReport.Items.Count);
            Assert.IsTrue(fsReport.Items[0].ModulePath.EndsWith("crc32c_generic.ko.gz", StringComparison.Ordinal));
            Assert.IsTrue(fsReport.Items[1].ModulePath.EndsWith("ext4.ko.gz", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void DeviceManager_LoadDrivers_LoadsThemByNameWithWhatTheyNeed()
    {
        string modules = Directory.CreateTempSubdirectory("melody-drivers-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(modules, "modules.dep"), """
                kernel/drivers/hid/hid.ko.gz:
                kernel/drivers/hid/hid-generic.ko.gz: kernel/drivers/hid/hid.ko.gz
                kernel/drivers/hid/usbhid/usbhid.ko.gz: kernel/drivers/hid/hid.ko.gz
                kernel/drivers/net/virtio_net.ko.gz:

                """);
            var loaded = new List<string>();
            using var manager = new DeviceManager(new ModuleLoader(path =>
            {
                loaded.Add(Path.GetFileName(path));
                return path.Contains("usbhid.ko", StringComparison.Ordinal) ? LinuxResult.Failure(LinuxError.OperationNotPermitted) : LinuxResult.Success;
            }));

            ModuleLoadReport report = manager.LoadDrivers(["hid_generic", "not_there", "usbhid"], modules);

            CollectionAssert.AreEqual(new[] { "hid.ko.gz", "hid-generic.ko.gz", "usbhid.ko.gz" }, loaded.Distinct().ToArray());
            Assert.AreEqual("usbhid.ko.gz", Path.GetFileName(report.Items.Single(static item => !item.Loaded).ModulePath), "One that fails does not end the others, and one that is not there is no failure.");
        }
        finally
        {
            Directory.Delete(modules, recursive: true);
        }
    }

    [TestMethod]
    public void DeviceManager_ReloadModulesAndColdplug_DefersHardwareGpuUntilPostFirmwareDatabase()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-devmgr-postfw-").FullName;
        try
        {
            string sysRoot = Path.Combine(tempRoot, "sys");
            string devRoot = Path.Combine(tempRoot, "dev");
            string bootModRoot = Path.Combine(tempRoot, "boot-modules", "7.3.10-0-lts");
            string osModRoot = Path.Combine(tempRoot, "os-modules", "7.3.10-0-lts");
            Directory.CreateDirectory(Path.Combine(sysRoot, "bus", "pci", "devices", "pci_0000_00_02_0"));
            Directory.CreateDirectory(Path.Combine(sysRoot, "bus", "pci", "devices", "pci_0000_c4_00_0"));
            Directory.CreateDirectory(devRoot);
            Directory.CreateDirectory(bootModRoot);
            Directory.CreateDirectory(osModRoot);

            // Virtio boot device + AMD Radeon 780M (Phoenix) PCI display device present at boot.
            File.WriteAllText(Path.Combine(sysRoot, "bus", "pci", "devices", "pci_0000_00_02_0", "modalias"), "pci:v00001AF4d00001050sv00001AF4sd00001100bc03sc00i00\n");
            File.WriteAllText(Path.Combine(sysRoot, "bus", "pci", "devices", "pci_0000_c4_00_0", "modalias"), "pci:v00001002d000015BFsv00001002sd00000123bc03sc00i00\n");

            // Phase 1 boot initramfs modules omit drm-hw (amdgpu) so it never probes before /lib/firmware is mounted.
            File.WriteAllText(Path.Combine(bootModRoot, "modules.dep"), """
                kernel/drivers/virtio/virtio_pci.ko.gz:
                """);
            File.WriteAllText(Path.Combine(bootModRoot, "modules.alias"), """
                alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci
                """);

            // Phase 2 OS EROFS modules include amdgpu + its dependency once /lib/firmware is bind-mounted.
            File.WriteAllText(Path.Combine(osModRoot, "modules.dep"), """
                kernel/drivers/virtio/virtio_pci.ko.gz:
                kernel/drivers/gpu/drm/ttm/ttm.ko.gz:
                kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko.gz: kernel/drivers/gpu/drm/ttm/ttm.ko.gz
                """);
            File.WriteAllText(Path.Combine(osModRoot, "modules.alias"), """
                alias pci:v00001AF4d*sv*sd*bc*sc*i* virtio_pci
                alias pci:v00001002d*sv*sd*bc03sc00i00* amdgpu
                """);

            var loadedModules = new List<string>();
            var appliedNodes = new Dictionary<string, (uint Mode, uint Uid, uint Gid)>(StringComparer.Ordinal);
            var loader = new ModuleLoader(path =>
            {
                loadedModules.Add(path);
                if (path.EndsWith("amdgpu.ko.gz", StringComparison.Ordinal))
                {
                    // Simulate amdgpu creating primary card0 and renderD128 once loaded with firmware present.
                    Directory.CreateDirectory(Path.Combine(sysRoot, "class", "drm", "card0"));
                    Directory.CreateDirectory(Path.Combine(sysRoot, "class", "drm", "renderD128"));
                    File.WriteAllText(Path.Combine(sysRoot, "class", "drm", "card0", "uevent"), "DEVNAME=dri/card0\nMAJOR=226\nMINOR=0\n");
                    File.WriteAllText(Path.Combine(sysRoot, "class", "drm", "renderD128", "uevent"), "DEVNAME=dri/renderD128\nMAJOR=226\nMINOR=128\n");
                }

                return LinuxResult.Success;
            });
            var applier = new DeviceNodePolicyApplier((path, mode, uid, gid) =>
            {
                appliedNodes[Path.GetRelativePath(devRoot, path).Replace('\\', '/')] = (mode, uid, gid);
                return LinuxResult.Success;
            });

            using var manager = new DeviceManager(loader, applier);

            // Phase 1: early boot coldplug loads virtio_pci, does NOT touch amdgpu.
            DeviceManagerReport phase1 = manager.InitializeAndColdplug(
                modulesRootDirectory: bootModRoot,
                bootModulesListPath: null,
                sysfsRoot: sysRoot,
                devRoot: devRoot,
                waveSettleDelay: TimeSpan.Zero);

            Assert.AreEqual(1, phase1.ModulesLoaded);
            Assert.IsFalse(loadedModules.Any(p => p.Contains("amdgpu", StringComparison.Ordinal)));

            // Phase 2: after bind-mounting /lib/firmware + /lib/modules from melody-os.erofs, reload & coldplug loads amdgpu!
            DeviceManagerReport phase2 = manager.ReloadModulesAndColdplug(
                modulesRootDirectory: osModRoot,
                waveSettleDelay: TimeSpan.Zero);

            Assert.IsTrue(loadedModules.Any(p => p.EndsWith("ttm.ko.gz", StringComparison.Ordinal)));
            Assert.IsTrue(loadedModules.Any(p => p.EndsWith("amdgpu.ko.gz", StringComparison.Ordinal)));
            Assert.AreEqual(0, phase2.ModulesFailed);
            Assert.IsTrue(appliedNodes.TryGetValue("dri/card0", out var cardAttrs));
            Assert.AreEqual((0x1B0u, 0u, SystemDeviceGroups.Video), cardAttrs);
            Assert.IsTrue(appliedNodes.TryGetValue("dri/renderD128", out var renderAttrs));
            Assert.AreEqual((0x1B0u, 0u, SystemDeviceGroups.Render), renderAttrs);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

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
