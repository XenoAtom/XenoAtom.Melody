// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>
/// The VM of <c>dev</c> as the command <c>melody</c> knows it.
/// </summary>
[TestClass]
public sealed class DevMachineTests
{
    [TestMethod]
    public void AVm_IsPaired_AndKeepsItsKey() => WithMachines((folder, store, key) =>
    {
        DevMachine machine = DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key);
        Assert.AreEqual("melody-vm", machine.Name);
        Assert.IsNull(store.Find("melody-vm"), "QEMU does not run yet.");

        var options = new QemuProfileOptions { VmStateDirectory = Path.Combine(folder, "vm"), ForwardedPorts = [new ForwardedPort(8080, 80)] };
        machine.Configure(options);
        Assert.AreEqual(2, options.ForwardedPorts.Count);
        PairingFile pairing = PairingFile.Parse(File.ReadAllBytes(options.PairingFilePath!));
        Assert.AreEqual(("melody-vm", key.Hash), (pairing.Name, pairing.PcKey));

        machine.Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "vm")), Environment.ProcessId)!);
        KnownDevice known = store.Find("melody-vm")!;
        Assert.AreEqual((pairing.GetMachineKeyHash(), options.ForwardedPorts[1].PcPort, 7700), (known.MachineKey, known.Port, options.ForwardedPorts[1].VmPort));
        Assert.IsTrue(known.Vm!.IsRunning);
        Assert.AreEqual(("qemu", "127.0.0.1:4444", "serial.log"), (known.Vm.Program, known.Vm.Qmp, known.Vm.Console));
        CollectionAssert.AreEqual(new[] { "-m", "2048M" }, known.Vm.Arguments);

        // Another start from the same folder is the same machine.
        DevMachine again = DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key);
        again.Configure(options);
        Assert.AreEqual("melody-vm", again.Name);
        Assert.AreEqual(pairing.GetMachineKeyHash(), PairingFile.Parse(File.ReadAllBytes(options.PairingFilePath!)).GetMachineKeyHash());
    });

    [TestMethod]
    public void TwoVms_HaveTwoNames() => WithMachines((folder, store, key) =>
    {
        // A process that runs as long as the test.
        Pair(null, "first").Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "first")), Environment.ProcessId)!);
        DevMachine second = Pair(null, "second");
        Assert.AreEqual("melody-vm-2", second.Name);
        second.Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "second")), Environment.ProcessId)!);
        Assert.AreEqual("melody-vm-3", Pair(null, "third").Name);

        Assert.AreEqual("kitchen", Pair("kitchen", "third").Name);
        ArgumentException exception = Assert.ThrowsExactly<ArgumentException>(() => Pair("melody-vm-2", "third"));
        Assert.Contains("--name", exception.Message);
        Assert.ThrowsExactly<ArgumentException>(() => Pair("Not a name", "third"));

        DevMachine Pair(string? name, string vm) => DevMachine.Pair(name, Path.Combine(folder, vm), store, key);
    });

    [TestMethod]
    public void TheName_OfAVmThatHasEnded_IsFree_ButNotTheOneOfARealMachine() => WithMachines((folder, store, key) =>
    {
        string other = Path.Combine(folder, "other");
        store.Save(new KnownDevice
        {
            Name = "melody-vm", Address = "127.0.0.1", MachineKey = key.Hash,
            Vm = new VirtualMachine { ProcessId = Environment.ProcessId, Started = DateTimeOffset.UnixEpoch, Folder = other },
        });
        Assert.AreEqual("melody-vm", DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key).Name);

        store.Save(new KnownDevice { Name = "melody-vm", Address = "192.168.1.20", MachineKey = key.Hash });
        Assert.AreEqual("melody-vm-2", DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key).Name);
    });

    private static QemuLaunchPlan CreatePlan(string folder) => new("qemu", ["-m", "2048M"], "tcg", folder, "127.0.0.1:4444", "127.0.0.1:4445", null, "serial.log");

    private static void WithMachines(Action<string, DeviceStore, PcKey> test)
    {
        string folder = Directory.CreateTempSubdirectory("melody-dev-").FullName;
        try
        {
            using PcKey key = PcKey.LoadOrCreate(folder);
            test(folder, new DeviceStore(folder), key);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
