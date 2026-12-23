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

        ArgumentException exception = Assert.ThrowsExactly<ArgumentException>(() => DevMachine.Pair("other", Path.Combine(folder, "vm"), store, key));
        Assert.Contains("melody-vm already runs in the folder", exception.Message);

        // Another start from the same folder is the same machine.
        KnownDevice ended = known with { Vm = known.Vm with { ProcessId = int.MaxValue } };
        store.Save(ended);
        using (DevMachine again = DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key))
        {
            again.Configure(options);
            Assert.AreEqual("melody-vm", again.Name);
            Assert.AreEqual(pairing.GetMachineKeyHash(), PairingFile.Parse(File.ReadAllBytes(options.PairingFilePath!)).GetMachineKeyHash());
        }
        Assert.AreEqual(ended, store.Find("melody-vm"), "It has not started a VM, so 'melody vm start' still starts the one from before.");
    });

    [TestMethod]
    public void SeveralAtTheSameMoment_HaveDifferentNames() => WithMachines((folder, store, key) =>
    {
        var machines = new DevMachine[8];
        Parallel.For(0, machines.Length, i => machines[i] = DevMachine.Pair(null, Path.Combine(folder, $"vm{i}"), new DeviceStore(folder), key));
        Assert.HasCount(machines.Length, machines.Select(static machine => machine.Name).Distinct());
        Assert.HasCount(machines.Length, store.List());

        // None of them starts a VM.
        foreach (DevMachine machine in machines) machine.Dispose();
        Assert.IsEmpty(store.List());
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RunningFolder_WithATrailingSeparator_IsStillInUse(bool storedWithSeparator) => WithMachines((folder, store, key) =>
    {
        string vmFolder = Path.Combine(folder, "vm");
        using DevMachine machine = DevMachine.Pair(null, vmFolder, store, key);
        machine.Save(DevMachine.Describe(CreatePlan(storedWithSeparator ? vmFolder + Path.DirectorySeparatorChar : vmFolder), Environment.ProcessId)!);
        Assert.ThrowsExactly<ArgumentException>(() => DevMachine.Pair("other", storedWithSeparator ? vmFolder : vmFolder + Path.DirectorySeparatorChar, store, key));
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InterruptedReservation_KeepsThePreviousVmRestartable(bool registered) => WithMachines((folder, store, key) =>
    {
        var before = new KnownDevice
        {
            Name = "melody-vm", Address = "127.0.0.1", Port = 12345, MachineKey = key.Hash,
            Vm = DevMachine.Describe(CreatePlan(Path.Combine(folder, "old")), Environment.ProcessId)! with { ProcessId = int.MaxValue },
        };
        store.Save(before);
        using DevMachine reservation = DevMachine.Pair(null, Path.Combine(folder, "next"), store, key);
        if (registered) reservation.Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "next")), Environment.ProcessId)!);
        KnownDevice starting = store.Find(reservation.Name)!;
        Assert.IsTrue(starting.IsPossible);

        // Model the launcher ending without Dispose; no VM or process needs to be started or killed.
        KnownDevice ended = starting with { Vm = starting.Vm! with { ProcessId = int.MaxValue } };
        store.Save(ended);
        Assert.AreEqual(registered ? ended : before, new DeviceStore(folder).Find(before.Name), "Until a VM is registered, the old address, key, folder and launch arguments must survive a failed start.");
    });

    [TestMethod]
    public void TwoVms_HaveTwoNames() => WithMachines((folder, store, key) =>
    {
        // A process that runs as long as the test.
        Pair(null, "first").Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "first")), Environment.ProcessId)!);
        DevMachine second = Pair(null, "second");
        Assert.AreEqual("melody-vm-2", second.Name);
        second.Save(DevMachine.Describe(CreatePlan(Path.Combine(folder, "second")), Environment.ProcessId)!);
        using (DevMachine third = Pair(null, "third")) Assert.AreEqual("melody-vm-3", third.Name);
        using (DevMachine kitchen = Pair("kitchen", "third")) Assert.AreEqual("kitchen", kitchen.Name);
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
        using (DevMachine machine = DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key)) Assert.AreEqual("melody-vm", machine.Name);

        store.Save(new KnownDevice { Name = "melody-vm", Address = "192.168.1.20", MachineKey = key.Hash });
        Assert.AreEqual("melody-vm-2", DevMachine.Pair(null, Path.Combine(folder, "vm"), store, key).Name);
    });

    private static QemuLaunchPlan CreatePlan(string folder) => new("qemu", ["-m", "2048M"], "tcg", folder, "127.0.0.1:4444", "127.0.0.1:4445", "serial.log");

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
