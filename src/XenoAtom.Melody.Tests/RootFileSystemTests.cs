// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;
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
        ComponentLaunchSpec worker = BuildWorkerSpec();
        var component = new ComponentLaunchSpec { Grant = worker.Grant, ExecutablePath = "/x", Arguments = [] };
        string[] runtime =
        [
            "/usr/dotnet", "/usr/lib", "/lib", "/etc", "/usr/share/icu", "/usr/share/zoneinfo", "/proc", "/sys/devices/system/cpu",
            "/sys/fs/cgroup", "/dev/null", "/dev/zero", "/dev/urandom",
        ];
        // The runtime finds the framework of an added generation there, over a link in its own folder.
        CollectionAssert.AreEquivalent(runtime.Append("/melody/shared").ToArray(), component.ReadOnlyRuntimePaths.ToArray());
        CollectionAssert.AreEquivalent(new[] { "/melody/src", "/melody/packages" }.Concat(runtime).ToArray(),
            worker.ReadOnlyRuntimePaths.ToArray());
        CollectionAssert.AreEquivalent(new[] { "/melody/obj/work", "/melody/bin/.stage" },
            worker.Grant.Directories.Select(d => d.HostPath).ToArray());
    }

    private static ComponentLaunchSpec BuildWorkerSpec() =>
        LinuxConfinedBuildProcessRunner.CreateConfinementSpec(new BuildProcessInvocation(
            "/usr/dotnet/dotnet", [], new Dictionary<string, string>(), "/melody/src", 65534, 65534,
            ResourceQuota.DefaultBuildWorker, TimeSpan.FromSeconds(1), 1)
        {
            ReadOnlyPaths = ["/melody/src", "/melody/packages"],
            WritablePaths = ["/melody/obj/work", "/melody/bin/.stage"],
        });

    [TestMethod]
    public void BuildWorker_CanReadItsInputsAndWriteItsStageButCannotOpenEitherRoot()
    {
        ComponentFileViewTests.RequireView();
        RunInPrivateMountNamespace(root =>
        {
            Directory.CreateDirectory(root + "/melody/bin");
            MakeReadOnly(root);
            RootEntryResult pivot = RootFileSystem.PivotTo(root);
            Assert.IsTrue(pivot.Succeeded, pivot.Error);
            var mount = EarlySystemInit.MountVirtualFs("/melody", "tmpfs", MountAttrFlags.NoDev | MountAttrFlags.NoSuid);
            Assert.IsTrue(mount.Succeeded);
            foreach (string path in new[] { "/melody/src", "/melody/packages", "/melody/obj/work", "/melody/bin/.stage" })
            {
                Directory.CreateDirectory(path);
            }

            File.WriteAllText("/melody/src/input", "input");
            // Restrict only this disposable thread, using the worker's actual ruleset and a real second root view.
            using var group = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/sys/fs/cgroup"u8,
                OpenHow.Create(OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError();
            using var groupLease = group.Borrow();
            using ComponentFileView view = new ComponentSupervisor().CreateFileView(BuildWorkerSpec(), groupLease.Fd);
            using FdLease lease = view.LandlockRuleset.Borrow();
            Landlock.RestrictSelf(lease.Fd).ThrowIfError("restrict worker test thread");
            Assert.AreEqual("input", File.ReadAllText("/melody/src/input"));
            Assert.IsTrue(CanWrite("/melody/bin/.stage/output"));
            Assert.IsFalse(CanWrite("/melody/src/output"));
            foreach (string path in new[] { "/", "/mnt/os", "/mnt/os/melody/bin", "/melody/bin" })
            {
                var open = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path),
                    OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec));
                if (open.IsSuccess) open.Value.Dispose();
                Assert.AreEqual(LinuxError.PermissionDenied, open.Error, path);
            }
        });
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
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot([Image, Rootfs, Proc]));
        Assert.IsFalse(RootFileSystem.IsInitramfsRoot(["2 1 0:3 /subdir / rw - rootfs rootfs rw"]));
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
            result = RootFileSystem.PivotTo(newRoot);
            if (!result.Succeeded)
            {
                return;
            }

            rootIsWritable = CanWrite("/probe");
            runIsWritable = CanWrite("/run/melody-pivot-probe");
            runIsShared = File.Exists("/run/melody-pivot-test");
            File.Delete("/run/melody-pivot-test");
            // A filesystem on /melody hides the seed of the image there, not in the view of the image.
            Assert.IsTrue(EarlySystemInit.MountVirtualFs("/melody", "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev).Succeeded);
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
    public void EarlyMountRetry_DoesNotCoverAnAlreadyMountedFilesystem()
    {
        RunInPrivateMountNamespace(root =>
        {
            var early = new EarlySystemInit();
            string target = root + "/run";
            var flags = MountAttrFlags.NoDev | MountAttrFlags.NoSuid;
            Assert.IsFalse(early.EnsureVirtualFs(target, "nonexistent-fs", flags).Succeeded);
            Assert.IsTrue(early.EnsureVirtualFs(target, "tmpfs", flags).Succeeded);
            File.WriteAllText(target + "/keep", "keep");
            Assert.IsTrue(early.EnsureVirtualFs(target, "tmpfs", flags).Succeeded);
            Assert.IsTrue(File.Exists(target + "/keep"));
        });
    }

    [TestMethod]
    public void Cleanup_DoesNotFollowLinksOrCrossEvenASameDeviceBindMount()
    {
        RunInPrivateMountNamespace(root =>
        {
            // Exercise the guard with a live bind on the same tmpfs. Never pass the test runner's old root to cleanup.
            string old = root + "/old";
            string other = root + "/other";
            Directory.CreateDirectory(other);
            File.WriteAllText(other + "/keep", "keep");
            Directory.CreateDirectory(old + "/nested/mount");
            Directory.CreateSymbolicLink(old + "/nested/link", other);
            Directory.CreateDirectory(old + "/tmp");
            File.WriteAllText(old + "/tmp/discard", "discard");
            var bind = EarlySystemInit.BindMount(other, old + "/nested/mount", readOnly: false, recursive: false);
            Assert.IsTrue(bind.Succeeded, bind.Error.ToString());

            using OwnedFd fd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(old),
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError("open test tree");
            RootFileSystem.DeleteInitramfsFiles(fd);

            Assert.IsTrue(File.Exists(other + "/keep"));
            Assert.IsFalse(Directory.Exists(old + "/nested/link"));
            Assert.IsFalse(File.Exists(old + "/tmp/discard"));
        });
    }

    [TestMethod]
    [DataRow("/run")]
    [DataRow("/mnt/os")]
    [DataRow("pivot_root")]
    public void FailedPivot_DetachesOnlyTheImageAndItsClones(string failure)
    {
        RootEntryResult? result = null;
        string[] before = [], after = [];
        RunInPrivateMountNamespace(newRoot =>
        {
            if (failure == "pivot_root")
            {
                // A shared parent of new_root makes pivot_root fail after all the clones are in place.
                // This new peer group is confined to the private test namespace.
                var shared = new MountAttr { Propagation = MountPropagation.Shared };
                LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, "/"u8, 0, in shared).ThrowIfError("mark parent shared");
            }
            else if (failure == "/mnt/os")
            {
                // A symlink in a parent component of a mountpoint must not redirect the clone outside the image.
                Directory.CreateDirectory("/run/elsewhere/os");
                Directory.Delete(newRoot + "/mnt", recursive: true);
                Directory.CreateSymbolicLink(newRoot + "/mnt", "/run/elsewhere");
            }
            else
            {
                Directory.Delete(newRoot + "/run");
            }

            before = File.ReadAllLines("/proc/thread-self/mountinfo");
            result = RootFileSystem.PivotTo(newRoot);
            after = File.ReadAllLines("/proc/thread-self/mountinfo");
        });

        Assert.IsFalse(result!.Succeeded);
        StringAssert.Contains(result.Error, failure);
        Assert.HasCount(before.Length - 1, after);
        CollectionAssert.IsSubsetOf(after, before);
    }

    // unshare(2) is per thread: the namespace, the root and the current directory of the other threads do not change.
    private static void RunInPrivateMountNamespace(Action<string> action)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Assert.Inconclusive("Requires Linux.");
        }

        // unshare isolates mounts, not writes to the filesystems they refer to. Cover both paths before writing.
        const string NewRoot = "/mnt";
        if (!Directory.Exists(NewRoot) || !Directory.Exists("/run"))
        {
            Assert.Inconclusive("Requires existing /mnt and /run mountpoints.");
        }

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
                foreach (string path in new[] { "/run", NewRoot })
                {
                    MountStepResult mount = EarlySystemInit.MountVirtualFs(path, "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev);
                    Assert.IsTrue(mount.Succeeded, mount.Error.ToString());
                }

                foreach (string directory in RootFileSystem.RequiredDirectories)
                {
                    Directory.CreateDirectory(NewRoot + directory);
                }

                action(NewRoot);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.Start();
        thread.Join();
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
