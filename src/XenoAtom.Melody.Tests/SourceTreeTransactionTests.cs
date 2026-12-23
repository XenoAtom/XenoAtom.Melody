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

    private void AssertNothingElse() => Assert.AreSequenceEqual([Root], Directory.GetFileSystemEntries(_parent));
}
