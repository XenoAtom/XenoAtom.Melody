// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What the PC keeps for its user.</summary>
[TestClass]
public sealed class MelodyHomeTests
{
    private readonly string _folder = Directory.CreateTempSubdirectory("melody-home-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task TheKey_IsCreatedOnce_AndOnlyItsUserCanReadIt()
    {
        string home = string.Empty;
        for (int i = 0; i < 20; i++)
        {
            home = Path.Combine(_folder, $"home{i}");
            PcKey[] keys = await RunAtOnceAsync(_ => PcKey.LoadOrCreate(home));
            using PcKey stored = PcKey.LoadOrCreate(home);
            foreach (PcKey key in keys)
            {
                Assert.AreEqual(stored.Hash, key.Hash);
                Assert.IsTrue(key.Certificate.HasPrivateKey);
                key.Dispose();
            }
        }

        string path = Path.Combine(home, PcKey.FileName);
        Assert.IsEmpty(Directory.GetFiles(home, "*.tmp"));
        AssertPrivate(path);
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(home));
    }

    /// <summary>Each connection signs once. In a keychain of macOS, a signature takes 60 ms, one after the other, so that many connections at once took longer than their deadline.</summary>
    [TestMethod]
    public void TheKey_SignsFast()
    {
        using PcKey created = PcKey.LoadOrCreate(_folder), key = PcKey.LoadOrCreate(_folder);
        Assert.AreEqual(created.Hash, key.Hash);
        using ECDsa privateKey = key.Certificate.GetECDsaPrivateKey()!, publicKey = key.Certificate.GetECDsaPublicKey()!;
        byte[] data = [1, 2, 3], signature = [];

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) signature = privateKey.SignData(data, HashAlgorithmName.SHA256);
        clock.Stop();

        Assert.IsTrue(publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256));
        Assert.IsLessThan(TimeSpan.FromSeconds(1), clock.Elapsed);
    }

    [TestMethod]
    public void AKeyThatOthersCanRead_IsTakenFromThem()
    {
        string keyPath = Path.Combine(_folder, PcKey.FileName), pairingPath = Path.Combine(_folder, "vm", PairingFile.FileName);
        using PcKey key = PcKey.LoadOrCreate(_folder);
        PairingFile pairing = VmPairing.Prepare(pairingPath, "melody-vm", key);
        foreach (string path in (string[])[keyPath, pairingPath])
        {
            if (OperatingSystem.IsWindows())
            {
                // As after a copy: the file has the rights of its folder.
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }

        using PcKey again = PcKey.LoadOrCreate(_folder);
        Assert.AreEqual(key.Hash, again.Hash);
        Assert.AreEqual(pairing.GetMachineKeyHash(), VmPairing.Prepare(pairingPath, "melody-vm", again).GetMachineKeyHash());
        AssertPrivate(keyPath);
        AssertPrivate(pairingPath);
    }

    private static void AssertPrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity user = WindowsIdentity.GetCurrent();
            AuthorizationRuleCollection rules = new FileInfo(path).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            Assert.AreEqual(user.User, rules.Cast<FileSystemAccessRule>().Single().IdentityReference);
        }
        else
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [TestMethod]
    public void ADamagedKey_IsNotReplaced()
    {
        string path = Path.Combine(_folder, PcKey.FileName);
        File.WriteAllText(path, "nonsense");
        MelodyDeviceException exception = Assert.ThrowsExactly<MelodyDeviceException>(() => PcKey.LoadOrCreate(_folder));
        Assert.Contains(path, exception.Message);
        Assert.Contains("each machine has to be paired again", exception.NextStep);
        Assert.AreEqual("nonsense", File.ReadAllText(path));
    }

    [TestMethod]
    public void AVirtualMachine_KeepsItsKey_UntilAnotherPCStartsIt()
    {
        string path = Path.Combine(_folder, "vm", PairingFile.FileName);
        using PcKey key = PcKey.LoadOrCreate(_folder), other = PcKey.LoadOrCreate(Path.Combine(_folder, "other"));
        PairingFile first = VmPairing.Prepare(path, "melody-vm", key);
        Assert.AreEqual(key.Hash, first.PcKey);
        Assert.AreEqual(first.GetMachineKeyHash(), PairingFile.Parse(File.ReadAllBytes(path)).GetMachineKeyHash());
        Assert.AreEqual(first.GetMachineKeyHash(), VmPairing.Prepare(path, "melody-vm", key).GetMachineKeyHash());

        PairingFile second = VmPairing.Prepare(path, "melody-vm", other);
        Assert.AreEqual(other.Hash, second.PcKey);
        Assert.AreNotEqual(first.GetMachineKeyHash(), second.GetMachineKeyHash());
        File.WriteAllText(path, "{");
        Assert.AreEqual("melody-vm-2", VmPairing.Prepare(path, "melody-vm-2", key).Name);
    }

    [TestMethod]
    public async Task AVirtualMachine_HasOneKey_AlsoWhenTwoProgramsPrepareIt()
    {
        using PcKey key = PcKey.LoadOrCreate(_folder);
        for (int i = 0; i < 20; i++)
        {
            string path = Path.Combine(_folder, $"vm{i}", PairingFile.FileName);
            PairingFile[] pairings = await RunAtOnceAsync(_ => VmPairing.Prepare(path, "melody-vm", key));
            string stored = PairingFile.Parse(File.ReadAllBytes(path)).GetMachineKeyHash();
            foreach (PairingFile pairing in pairings) Assert.AreEqual(stored, pairing.GetMachineKeyHash());
        }
    }

    [TestMethod]
    public async Task Machines_AreReadWhileOtherProgramsChangeThem()
    {
        var store = new DeviceStore(_folder);
        store.Save(Create("melody-vm"));
        await RunAtOnceAsync(number =>
        {
            var own = new DeviceStore(_folder);
            for (int i = 0; i < 25; i++)
            {
                if (number % 2 == 0) own.Save(Create("melody-vm") with { Port = 50000 + i });
                else Assert.IsNotNull(own.Find("melody-vm"));
                own.Save(Create($"vm-{number}"));
                Assert.IsTrue(own.Remove($"vm-{number}"));
            }
            return true;
        });
        Assert.AreEqual("melody-vm", store.List().Single().Name);
    }

    [TestMethod]
    public void Machines_AreFoundByTheirName()
    {
        var store = new DeviceStore(_folder);
        Assert.IsEmpty(store.List());
        Assert.AreEqual("No machine runs.", Assert.ThrowsExactly<MelodyDeviceException>(() => store.Choose(null)).Message);

        using Process process = Process.GetCurrentProcess();
        KnownDevice running = Create("melody-vm") with { Vm = VirtualMachine.Create(process, _folder) with { Qmp = "127.0.0.1:4444" } };
        KnownDevice ended = Create("old-vm") with { Vm = running.Vm! with { Started = running.Vm.Started.AddMinutes(-1) } };
        store.Save(ended);
        store.Save(running);
        Assert.AreSequenceEqual([running, ended], store.List());
        Assert.AreEqual(running, store.Choose(null));
        Assert.AreEqual(ended, store.Choose("old-vm"));

        KnownDevice real = Create("kitchen") with { Address = "kitchen.local", Port = KnownDevice.DefaultPort };
        store.Save(real);
        MelodyDeviceException exception = Assert.ThrowsExactly<MelodyDeviceException>(() => store.Choose(null));
        Assert.AreEqual("There is more than one machine: kitchen, melody-vm.", exception.Message);
        Assert.Contains("--device kitchen", exception.NextStep);
        exception = Assert.ThrowsExactly<MelodyDeviceException>(() => store.Choose("garden"));
        Assert.AreEqual("This PC does not know the machine 'garden'. It knows: kitchen, melody-vm, old-vm.", exception.Message);

        Assert.IsTrue(store.Remove("kitchen"));
        Assert.IsFalse(store.Remove("kitchen"));
        Assert.IsNull(store.Find("kitchen"));
        Assert.IsNull(store.Find("../pc-key"));
        Assert.ThrowsExactly<ArgumentException>(() => store.Save(Create("../x")));

        File.WriteAllText(Path.Combine(_folder, "devices", "broken.json"), "{");
        Assert.HasCount(2, store.List());
    }

    /// <summary>Does something in eight programs that begin at the same moment.</summary>
    private static async Task<T[]> RunAtOnceAsync<T>(Func<int, T> action)
    {
        using var start = new Barrier(8);
        return await Task.WhenAll(Enumerable.Range(0, start.ParticipantCount).Select(number => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return action(number);
        }, TaskCreationOptions.LongRunning)));
    }

    private static KnownDevice Create(string name) => new() { Name = name, Address = "127.0.0.1", Port = 50000, MachineKey = PairingFile.Create("x", new string('0', 64)).GetMachineKeyHash() };
}
