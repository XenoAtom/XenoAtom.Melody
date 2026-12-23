// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.Melody.Packaging;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>The files of the installed packages, also when the power goes between two writes.</summary>
[TestClass]
public sealed class PackageStoreTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "melody-store-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void NewMachine_HasNoPackages()
    {
        var store = new PackageStore(_root);

        Assert.AreEqual(0, store.ReadCurrentNumber());
        Assert.AreEqual(PackageSet.Empty, store.ReadSet(0));
        Assert.IsEmpty(store.ReadNumbers().Users);
    }

    /// <summary>
    /// The writes of an installation, one after the other, with a start of the machine after each one: a new <see cref="PackageStore"/> on the same folder, which cleans first, as the service does.
    /// </summary>
    [TestMethod]
    public void PowerCutAfterEachWriteOfAnInstallation_LeavesTheOldSetOrTheNewOne()
    {
        var store = new PackageStore(_root);
        PackageSet old = Install(store, Set(1, 0, Entry("sample.old", "1.0.0", 1)));
        PackageEntry entry = Entry("sample.clock", "1.2.0", 2);
        PackageSet set = Set(2, 1, old.Packages[0], entry);

        // 1. Extracted into a temporary folder, a part of a file is on the disk.
        string temporary = store.CreateTemporaryFolder();
        File.WriteAllText(Path.Combine(temporary, "half"), "x");
        AssertRestarted(old, gone: [temporary]);

        // 2. The folder is in its place.
        temporary = store.CreateTemporaryFolder();
        store.Keep(temporary, entry);
        AssertRestarted(old, gone: [store.GetFolder(entry)]);

        // 3. The numbers are written: the number of the set is taken, also when it is never used.
        store.Keep(store.CreateTemporaryFolder(), entry);
        store.WriteNumbers(store.ReadNumbers().GetUser(entry.Id).Numbers with { LastSet = 2 });
        AssertRestarted(old, gone: [store.GetFolder(entry)]);
        Assert.AreEqual(2, new PackageStore(_root).ReadNumbers().LastSet);

        // 4. The set is written, and the power goes before it becomes the current one: the half-written file of "current" stays behind too.
        store.Keep(store.CreateTemporaryFolder(), entry);
        store.WriteSet(set);
        File.WriteAllText(Path.Combine(_root, ".current.tmp.0123"), "2");
        AssertRestarted(old, gone: [store.GetFolder(entry), Path.Combine(_root, "sets", "2.json"), Path.Combine(_root, ".current.tmp.0123")]);

        // 5. The set is the current one.
        store.Keep(store.CreateTemporaryFolder(), entry);
        store.WriteSet(set);
        store.WriteCurrent(2);
        AssertRestarted(set, gone: []);
        Assert.IsTrue(Directory.Exists(store.GetFolder(entry)));
        Assert.IsTrue(Directory.Exists(store.GetFolder(old.Packages[0])), "The set before stays for an undo.");
    }

    [TestMethod]
    public void Clean_KeepsTheLastTenSetsAndTheirPackages()
    {
        var store = new PackageStore(_root);
        for (int number = 1; number <= 12; number++) Install(store, Set(number, number - 1, Entry("sample.clock", $"1.{number}.0", number)));

        store.Clean(12, keepIncoming: null);

        CollectionAssert.AreEquivalent(Enumerable.Range(3, 10).Select(static number => $"{number}.json").ToArray(), Directory.GetFiles(Path.Combine(_root, "sets")).Select(Path.GetFileName).ToArray());
        Assert.IsFalse(Directory.Exists(store.GetFolder(Entry("sample.clock", "1.2.0", 2))));
        Assert.IsTrue(Directory.Exists(store.GetFolder(Entry("sample.clock", "1.3.0", 3))));
    }

    [TestMethod]
    public void Clean_AfterAnUndo_DeletesWhatOnlyTheUndoneSetNeeded()
    {
        var store = new PackageStore(_root);
        Install(store, Set(1, 0, Entry("sample.clock", "1.0.0", 1)));
        Install(store, Set(2, 1, Entry("sample.clock", "1.1.0", 2)));

        store.WriteCurrent(1);
        store.Clean(1, keepIncoming: null);

        Assert.IsFalse(Directory.Exists(store.GetFolder(Entry("sample.clock", "1.1.0", 2))));
        Assert.IsFalse(File.Exists(Path.Combine(_root, "sets", "2.json")));
        Assert.AreEqual(2, store.ReadNumbers().LastSet, "The number 2 is never given again.");
    }

    [TestMethod]
    public void CleanTemporary_KeepsThePackagesOfAllSets()
    {
        var store = new PackageStore(_root);
        PackageEntry entry = Entry("sample.clock", "1.0.0", 1);
        store.Keep(store.CreateTemporaryFolder(), entry);
        string temporary = store.CreateTemporaryFolder();

        store.CleanTemporary(keepIncoming: null);

        Assert.IsTrue(Directory.Exists(store.GetFolder(entry)), "No set names it, but System may run it.");
        Assert.IsFalse(Directory.Exists(temporary));
    }

    [TestMethod]
    public void Clean_DeletesNothingWhenTheCurrentSetIsMissing()
    {
        var store = new PackageStore(_root);
        PackageSet set = Install(store, Set(1, 0, Entry("sample.clock", "1.0.0", 1)));
        File.Delete(Path.Combine(_root, "sets", "1.json"));

        Assert.Throws<InvalidDataException>(() => store.Clean(1, keepIncoming: null));
        Assert.IsTrue(Directory.Exists(store.GetFolder(set.Packages[0])));
    }

    [TestMethod]
    public void DamagedFiles_AreErrors()
    {
        var store = new PackageStore(_root);
        File.WriteAllText(Path.Combine(_root, "current"), "seven");
        Assert.Throws<InvalidDataException>(() => store.ReadCurrentNumber());

        File.WriteAllText(Path.Combine(_root, "sets", "3.json"), "{ \"format\": 1 }");
        Assert.Throws<InvalidDataException>(() => store.ReadSet(3));
        Assert.Throws<FileNotFoundException>(() => store.ReadSet(4));

        File.WriteAllText(Path.Combine(_root, "numbers.json"), """{ "format": 1, "lastSet": 2, "users": { "sample.clock": 0 } }""");
        Assert.Throws<InvalidDataException>(() => store.ReadNumbers());
    }

    [TestMethod]
    public void Users_AreNeverGivenTwice()
    {
        PackageNumbers numbers = PackageNumbers.Empty;
        (numbers, int first) = numbers.GetUser("sample.a");
        (numbers, int second) = numbers.GetUser("sample.b");
        (numbers, int again) = numbers.GetUser("sample.a");

        Assert.AreEqual(PackageEntry.FirstUser, first);
        Assert.AreEqual(PackageEntry.FirstUser + 1, second);
        Assert.AreEqual(first, again);
    }

    [TestMethod]
    public void CopyIncoming_ChecksTheHashAndKeepsOnlyTheLastCopy()
    {
        var store = new PackageStore(_root);
        byte[] first = "first"u8.ToArray(), second = "second"u8.ToArray();
        string firstPath = store.CopyIncoming(new MemoryStream(first), Hash(first), 100, CancellationToken.None);
        string secondPath = store.CopyIncoming(new MemoryStream(second), Hash(second), 100, CancellationToken.None);

        Assert.IsFalse(File.Exists(firstPath));
        CollectionAssert.AreEqual(second, File.ReadAllBytes(secondPath));
        Assert.Contains("does not have the SHA-256", Assert.Throws<InvalidDataException>(() => store.CopyIncoming(new MemoryStream(first), Hash(second), 100, CancellationToken.None)).Message);
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(_root, "incoming")), "A copy that fails leaves nothing.");
        Assert.Contains("more than 3 bytes", Assert.Throws<InvalidDataException>(() => store.CopyIncoming(new MemoryStream(first), Hash(first), 3, CancellationToken.None)).Message);
    }

    private void AssertRestarted(PackageSet expected, string[] gone)
    {
        var store = new PackageStore(_root);
        int current = store.ReadCurrentNumber();
        store.Clean(current, keepIncoming: null);
        Assert.AreEqual(expected.Number, current);
        foreach (PackageEntry package in expected.Packages) Assert.IsTrue(Directory.Exists(store.GetFolder(package)), package.Id);
        foreach (string path in gone) Assert.IsFalse(Path.Exists(path), path);
        Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(_root, "tmp")));
    }

    private static PackageSet Install(PackageStore store, PackageSet set)
    {
        foreach (PackageEntry package in set.Packages)
        {
            string temporary = store.CreateTemporaryFolder();
            File.WriteAllText(Path.Combine(temporary, "service.json"), "{}");
            store.Keep(temporary, package);
        }
        store.WriteNumbers(store.ReadNumbers() with { LastSet = Math.Max(store.ReadNumbers().LastSet, set.Number) });
        store.WriteSet(set);
        store.WriteCurrent(set.Number);
        return set;
    }

    private static PackageSet Set(int number, int previous, params PackageEntry[] packages) => new(PackageSet.KnownFormat, number, previous, DateTimeOffset.UnixEpoch, $"set {number}", packages);

    private static PackageEntry Entry(string id, string version, int seed) =>
        new(id, version, Hash([(byte)seed]), id == "sample.old" ? PackageEntry.FirstUser + 1 : PackageEntry.FirstUser, PackageSource.Pc, []);

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
