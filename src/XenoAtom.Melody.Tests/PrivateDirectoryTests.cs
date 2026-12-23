// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class PrivateDirectoryTests
{
    [TestMethod]
    public void Links_AreRejectedBeforeTheOwnerChanges()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.Inconclusive("Requires Linux descriptor-relative directory setup.");
        string root = Directory.CreateTempSubdirectory("melody-private-").FullName;
        try
        {
            var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
            using var rootFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(root), in how).ThrowIfError("open fixture");
            using var lease = rootFd.Borrow();
            LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var before).ThrowIfError("stat fixture");
            if (before.Uid != 0) Assert.Inconclusive("Root-owned fixture is required for supervisor setup.");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            string link = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(link, target);
            Assert.ThrowsExactly<LinuxException>(() => PrivateDirectory.OpenOrCreate(link, 65534, 65534));
            using var targetFd = LinuxFs.OpenAt2(lease.Fd, "target"u8, in how).ThrowIfError("open target");
            using var targetLease = targetFd.Borrow();
            LinuxFs.Statx(targetLease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var after).ThrowIfError("stat target");
            Assert.AreEqual(0u, after.Uid);

            using var created = PrivateDirectory.OpenOrCreate(Path.Combine(root, "private"), 65534, 65534);
            using var createdLease = created.Borrow();
            LinuxFs.Statx(createdLease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var owner).ThrowIfError("stat private");
            Assert.AreEqual(65534u, owner.Uid);
            Assert.AreEqual(0x1C0, owner.Mode & 0x1FF); // 0700
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void UnsafeParents_AreRejected()
    {
        Assert.IsTrue(PrivateDirectory.IsTrustedParent(0, 0x1ED)); // 0755
        Assert.IsTrue(PrivateDirectory.IsTrustedParent(0, 0x3FF)); // 01777
        Assert.IsFalse(PrivateDirectory.IsTrustedParent(0, 0x1FF)); // 0777 without sticky
        Assert.IsFalse(PrivateDirectory.IsTrustedParent(65534, 0x1ED));
        Assert.ThrowsExactly<ArgumentException>(() => PrivateDirectory.OpenOrCreate("/tmp/../other"));
        Assert.ThrowsExactly<ArgumentException>(() => PrivateDirectory.OpenOrCreate("relative"));
    }
}
