// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class RootFileSystemTests
{
    [TestMethod]
    public void BuilderSkeleton_HasEveryDirectoryOfARoot()
    {
        // The skeleton is the base of the initramfs and of the OS image: nothing can be created in a read-only root.
        var image = new InitramfsBuilder().FileSystem;
        foreach (string directory in RootFileSystem.RequiredDirectories)
        {
            Assert.IsTrue(image.TryGetEntry(directory, out var entry) && entry is UnixDirectory, directory);
        }
    }

    [TestMethod]
    public void ComponentGrants_NeverContainTheRootOrTheViewOfTheImage()
    {
        var invocation = new BuildProcessInvocation("/usr/dotnet/dotnet", [], new Dictionary<string, string>(), "/", 1, 1,
            ResourceQuota.DefaultBuildWorker, TimeSpan.FromSeconds(1), 1);
        IReadOnlyList<string> worker = LinuxConfinedBuildProcessRunner.CreateConfinementSpec(invocation).ReadOnlyRuntimePaths;
        IReadOnlyList<string> component = new ComponentLaunchSpec
        {
            Grant = LinuxConfinedBuildProcessRunner.CreateConfinementSpec(invocation).Grant, ExecutablePath = "/x", Arguments = [],
        }.ReadOnlyRuntimePaths;
        foreach (string path in worker.Concat(component))
        {
            Assert.AreNotEqual("/", path);
            Assert.IsFalse(RootFileSystem.ImagePath.StartsWith(path, StringComparison.Ordinal) ||
                           path.StartsWith(RootFileSystem.ImagePath, StringComparison.Ordinal), path);
        }
    }

    [TestMethod]
    public void InitramfsRoot_IsTheVisibleRootfsMountOnly()
    {
        const string Rootfs = "2 1 0:3 / / rw - rootfs rootfs rw,size=1000716k,nr_inodes=250179,inode64";
        const string Image = "35 1 253:0 / / ro,nosuid,nodev,relatime shared:1 - erofs /dev/vda ro,user_xattr,acl";
        const string Proc = "26 2 0:24 / /proc rw,nosuid,nodev,noexec,relatime - proc none rw";
        Assert.IsTrue(RootFileSystem.IsInitramfsRoot([Rootfs, Proc]));
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot([Image, Proc]));
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot([Rootfs, Image, Proc]));
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot([Proc, "", "1 2 3"]));
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot([]));
    }

    [TestMethod]
    public void Pivot_MakesTheImageTheReadOnlyRootAndDetachesTheOldOne()
    {
        bool rootIsWritable = true, melodyIsVisible = true, runIsShared = false, runIsWritable = false;
        string seed = "";
        string[] mounts = [];
        RootEntryResult? result = null;
        RunInPrivateMountNamespace(newRoot =>
        {
            File.WriteAllText("/run/melody-pivot-test", "before");
            File.WriteAllText(newRoot + "/melody/seed", "seed");
            MakeReadOnly(newRoot);
            result = RootFileSystem.PivotTo(newRoot, out OwnedFd? oldRoot);
            oldRoot?.Dispose();
            if (!result.Succeeded)
            {
                return;
            }

            rootIsWritable = CanWrite("/probe");
            runIsWritable = CanWrite("/run/melody-pivot-probe");
            runIsShared = File.Exists("/run/melody-pivot-test");
            File.Delete("/run/melody-pivot-test");
            // A filesystem on /melody hides the seed of the image there, not in the view of the image.
            EarlySystemInit.MountVirtualFs("/melody", "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev);
            melodyIsVisible = File.Exists("/melody/seed");
            seed = File.ReadAllText(RootFileSystem.ImagePath + "/melody/seed");
            mounts = File.ReadAllLines("/proc/thread-self/mountinfo").Select(static line => line.Split(' ')[4]).ToArray();
        });

        Assert.IsTrue(result!.Succeeded, result.Error);
        Assert.IsNull(result.Error);
        Assert.IsFalse(rootIsWritable);
        Assert.IsTrue(runIsWritable);
        Assert.IsTrue(runIsShared);
        Assert.IsFalse(melodyIsVisible);
        Assert.AreEqual("seed", seed);
        Assert.AreEqual(1, mounts.Count(static mount => mount == "/"), string.Join('\n', mounts));
        Assert.IsTrue(mounts.All(static mount => mount == "/" || mount is "/melody" or RootFileSystem.ImagePath ||
            new[] { "/proc", "/sys", "/dev", "/run", "/tmp" }.Any(root => mount == root || mount.StartsWith(root + "/", StringComparison.Ordinal))),
            string.Join('\n', mounts));
    }

    [TestMethod]
    public void Pivot_ToAnIncompleteImageKeepsTheCurrentRoot()
    {
        RootEntryResult? result = null;
        string[] before = [], after = [];
        bool newRootIsMounted = true;
        RunInPrivateMountNamespace(newRoot =>
        {
            before = File.ReadAllLines("/proc/thread-self/mountinfo");
            Directory.Delete(newRoot + "/run");
            result = RootFileSystem.PivotTo(newRoot, out OwnedFd? oldRoot);
            oldRoot?.Dispose();
            after = File.ReadAllLines("/proc/thread-self/mountinfo");
            newRootIsMounted = after.Any(line => line.Split(' ')[4] == newRoot);
        });

        Assert.IsFalse(result!.Succeeded);
        StringAssert.Contains(result.Error, "/run");
        Assert.IsFalse(newRootIsMounted);
        Assert.HasCount(before.Length - 1, after);
    }

    // unshare(2) is per thread: the namespace, the root and the current directory of the other threads do not change.
    private static void RunInPrivateMountNamespace(Action<string> action)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Assert.Inconclusive("Requires Linux.");
        }

        string newRoot = Directory.CreateTempSubdirectory("melody-root-").FullName;
        LinuxError unshareError = LinuxError.None;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                LinuxResult unshare = LinuxProcess.Unshare(CloneFlags.NewMount);
                if (unshare.IsError)
                {
                    unshareError = unshare.Error;
                    return;
                }

                var isPrivate = new MountAttr { Propagation = MountPropagation.Private };
                LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, "/"u8, (uint)OpenTreeFlags.Recursive, in isPrivate).ThrowIfError("make mounts private");
                MountStepResult mount = EarlySystemInit.MountVirtualFs(newRoot, "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev);
                Assert.IsTrue(mount.Succeeded, mount.Error.ToString());
                foreach (string directory in RootFileSystem.RequiredDirectories)
                {
                    Directory.CreateDirectory(newRoot + directory);
                }

                action(newRoot);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.Start();
        thread.Join();
        Directory.Delete(newRoot);
        failure?.Throw();
        if (unshareError != LinuxError.None)
        {
            Assert.Inconclusive($"A private mount namespace needs CAP_SYS_ADMIN: {unshareError}");
        }
    }

    private static void MakeReadOnly(string path)
    {
        var attr = new MountAttr { AttrSet = MountAttrFlags.ReadOnly };
        LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), 0, in attr).ThrowIfError("make read-only");
    }

    private static bool CanWrite(string path)
    {
        try
        {
            File.WriteAllText(path, "");
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
