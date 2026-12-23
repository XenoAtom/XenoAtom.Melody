// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class SourceTreeTransactionTests
{
    private readonly string _parent = Directory.CreateTempSubdirectory("melody-transaction-").FullName;

    private string Root => Path.Combine(_parent, "src");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_parent, recursive: true);

    [TestMethod]
    public void Changes_ReplaceTheFolder_OnlyWithACommit()
    {
        Directory.CreateDirectory(Path.Combine(Root, "folder"));
        File.WriteAllText(Path.Combine(Root, "folder", "kept"), "kept");
        using (var abandoned = new SourceTreeTransaction(Root)) File.WriteAllText(Path.Combine(abandoned.Folder, "new"), "lost");
        Assert.IsFalse(File.Exists(Path.Combine(Root, "new")));

        using (var transaction = new SourceTreeTransaction(Root))
        {
            File.WriteAllText(Path.Combine(transaction.Folder, "new"), "new");
            Assert.IsFalse(File.Exists(Path.Combine(Root, "new")));
            transaction.Commit();
        }
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(Root, "new")));
        Assert.AreEqual("kept", File.ReadAllText(Path.Combine(Root, "folder", "kept")));
        AssertNothingElse();
    }

    [TestMethod]
    public void MissingFolder_IsCreated()
    {
        using (var transaction = new SourceTreeTransaction(Root))
        {
            File.WriteAllText(Path.Combine(transaction.Folder, "new"), "new");
            transaction.Commit();
        }
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(Root, "new")));
        AssertNothingElse();
    }

    [TestMethod]
    public void RestOfAnInterruptedOne_IsDeleted()
    {
        string folder;
        using (var transaction = new SourceTreeTransaction(Root)) folder = Path.GetFileName(transaction.Folder);
        Directory.CreateDirectory(Path.Combine(_parent, folder, "half"));
        using (var transaction = new SourceTreeTransaction(Root)) transaction.Commit();
        Assert.IsEmpty(Directory.GetFileSystemEntries(Root));
        AssertNothingElse();
    }

    [TestMethod]
    public void InterruptedWindowsExchange_RestoresTheOriginalBeforeCopying()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Linux exchanges the folders in one operation.");
        Directory.CreateDirectory(Root + ".old");
        File.WriteAllText(Path.Combine(Root + ".old", "kept"), "original");
        Directory.CreateDirectory(Root + ".new");
        File.WriteAllText(Path.Combine(Root + ".new", "partial"), "not committed");

        using (var transaction = new SourceTreeTransaction(Root))
        {
            Assert.AreEqual("original", File.ReadAllText(Path.Combine(transaction.Folder, "kept")));
            File.WriteAllText(Path.Combine(transaction.Folder, "added"), "new");
            transaction.Commit();
        }
        Assert.AreEqual("original", File.ReadAllText(Path.Combine(Root, "kept")));
        Assert.AreEqual("new", File.ReadAllText(Path.Combine(Root, "added")));
        Assert.IsFalse(File.Exists(Path.Combine(Root, "partial")));
        AssertNothingElse();
    }

    private void AssertNothingElse() => Assert.AreSequenceEqual([Root], Directory.GetFileSystemEntries(_parent));
}
