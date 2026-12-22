// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;
using Sockets = System.Net.Sockets;

namespace XenoAtom.Melody.Tests;

[TestClass]
[DoNotParallelize] // Other launches would change the namespaces and descriptors that these tests count.
public sealed class ComponentFileViewTests
{
    private const string Cgroup = "/sys/fs/cgroup";

    [TestMethod]
    [DataRow("/")]
    [DataRow("//")]
    [DataRow("/usr/..")]
    [DataRow("/mnt")]
    [DataRow("/mnt/os")]
    [DataRow("/mnt/os/melody/bin")]
    [DataRow("usr/lib")]
    [DataRow("/proc/sys")]
    [DataRow("/sys")]
    [DataRow("/sys/fs")]
    [DataRow("/sys/fs/cgroup/other")]
    public void RelativePathsAndSystemViewsAreRefused(string path)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux paths.");
        Assert.ThrowsExactly<ArgumentException>(() => ComponentFileView.Create(Spec([path]), BorrowedFd.Invalid).Dispose());
        Assert.ThrowsExactly<ArgumentException>(() => ComponentFileView.Create(Spec([], (path, DirectoryRights.Read)), BorrowedFd.Invalid).Dispose());
    }

    [TestMethod]
    [DataRow("/proc")]
    [DataRow(Cgroup)]
    public void DirectoryGrantsCannotReplaceThePrivateFilesystems(string path)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux paths.");
        Assert.ThrowsExactly<ArgumentException>(() => ComponentFileView.Create(Spec([], (path, DirectoryRights.ReadWrite)), BorrowedFd.Invalid).Dispose());
    }

    [TestMethod]
    public void ADirectoryGrantMustOpenAnExistingDirectory()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        WithDirectory(root =>
        {
            string path = root + "/data";
            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, OpenError());
            File.WriteAllText(path, "not a directory");
            Assert.AreEqual(LinuxError.NotADirectory, OpenError());

            LinuxError OpenError() => Assert.ThrowsExactly<LinuxException>(() =>
                ComponentFileView.Create(Spec([], (path, DirectoryRights.ReadWrite)), BorrowedFd.Invalid).Dispose()).Error;
        });
    }

    [TestMethod]
    public void TheViewContainsOnlyTheGrantsWithTheirMountOptions()
    {
        RequireView();
        WithDirectory(root =>
        {
            Directory.CreateDirectory(root + "/runtime/nested");
            Directory.CreateDirectory(root + "/data");
            File.WriteAllText(root + "/runtime/library", "library");
            File.WriteAllText(root + "/config", "config");
            File.WriteAllText(root + "/other", "other");
            File.CreateSymbolicLink(root + "/alias", "runtime");
            string[] hostMounts = Mounts();

            string group = Directory.CreateDirectory(root + "/group").FullName;
            File.WriteAllText(group + "/memory.max", "1234");
            using var cgroup = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(group),
                OpenHow.Create(OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError();
            using var pin = cgroup.Borrow();
            Directory.Move(group, group + "-old");
            Directory.CreateDirectory(group);

            using var view = new ComponentSupervisor().CreateFileView(Spec(
                [root + "/alias", root + "/config", root + "/missing", "/proc", Cgroup, "/dev/null", "/dev/zero"],
                (root + "/data", DirectoryRights.ReadWrite), (root + "/runtime/nested", DirectoryRights.Read | DirectoryRights.Write)), pin.Fd);

            RunInView(view, landlock: false, () =>
            {
                string[] mounts = Mounts();
                CollectionAssert.AreEquivalent(new[]
                {
                    "/ ro,nosuid,nodev,noexec",
                    root + "/config ro,nosuid,nodev",
                    root + "/data rw,nosuid,nodev,noexec",
                    root + "/runtime ro,nosuid,nodev",
                    root + "/runtime/nested rw,nosuid,nodev,noexec",
                    "/dev/null ro,nosuid,noexec",
                    "/dev/zero ro,nosuid,noexec",
                    "/proc ro,nosuid,nodev,noexec",
                    "/sys/fs/cgroup ro,nosuid,nodev,noexec",
                }, mounts, string.Join('\n', mounts));

                CollectionAssert.AreEquivalent(new[] { "/dev", "/proc", "/sys", "/" + root.Split('/')[1] }, Directory.GetFileSystemEntries("/"));
                CollectionAssert.AreEquivalent(new[] { root + "/alias", root + "/config", root + "/data", root + "/runtime" },
                    Directory.GetFileSystemEntries(root));
                Assert.AreEqual("library", File.ReadAllText(root + "/alias/library"));

                // The mounts alone hide what was not granted and refuse writes, also for root.
                CheckOpen(root + "/other", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
                CheckOpen("/mnt/os", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
                CheckOpen("/new", OpenFlags.WriteOnly | OpenFlags.Create, LinuxError.ReadOnlyFileSystem);
                CheckOpen(root + "/config", OpenFlags.WriteOnly, LinuxError.ReadOnlyFileSystem);
                CheckOpen(root + "/runtime/new", OpenFlags.WriteOnly | OpenFlags.Create, LinuxError.ReadOnlyFileSystem);
                CheckOpen(root + "/data/new", OpenFlags.WriteOnly | OpenFlags.Create);
                CheckOpen(root + "/runtime/nested/new", OpenFlags.WriteOnly | OpenFlags.Create);
                CheckOpen("/dev/null", OpenFlags.ReadWrite);
                CheckOpen("/dev/zero", OpenFlags.ReadOnly);
                CheckOpen("/proc/sys", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
                CheckOpen("/proc/self/status", OpenFlags.ReadOnly);
                Assert.AreEqual("1234", File.ReadAllText(Cgroup + "/memory.max"));
            });

            Assert.IsTrue(File.Exists(root + "/data/new"), "The view shows the granted directory itself, not a copy.");
            CollectionAssert.AreEqual(hostMounts, Mounts(), "Nothing is mounted for the supervisor.");
        });
    }

    [TestMethod]
    public void LandlockAllowsTheGrantsThroughTheMountsAndRefusesTheRest()
    {
        RequireView();
        WithDirectory(root =>
        {
            Directory.CreateDirectory(root + "/runtime");
            Directory.CreateDirectory(root + "/data");
            Directory.CreateDirectory(root + "/unlisted");
            File.WriteAllText(root + "/runtime/library", "library");
            File.WriteAllText(root + "/unlisted/file", "file");
            using var view = new ComponentSupervisor().CreateFileView(Spec([root + "/runtime", "/proc", "/dev/null", "/dev/zero"],
                (root + "/data", DirectoryRights.ReadWrite), (root + "/unlisted", DirectoryRights.Read)), BorrowedFd.Invalid);
            RunInView(view, landlock: true, () =>
            {
                CheckOpen(root + "/runtime/library", OpenFlags.ReadOnly);
                CheckOpen(root + "/runtime", OpenFlags.Directory);
                CheckOpen(root + "/unlisted/file", OpenFlags.ReadOnly);
                CheckOpen("/proc/thread-self/status", OpenFlags.ReadOnly);
                CheckOpen("/dev/null", OpenFlags.ReadWrite);
                CheckOpen(root + "/data/new", OpenFlags.WriteOnly | OpenFlags.Create);
                CheckOpen(root + "/data/new", OpenFlags.WriteOnly | OpenFlags.Truncate);
                File.Delete(root + "/data/new");

                // Visible for the mounts, and refused by Landlock alone. The root has no rule, which would cover every entry.
                CheckOpen("/", OpenFlags.Directory, LinuxError.PermissionDenied);
                CheckOpen(root, OpenFlags.Directory, LinuxError.PermissionDenied);
                CheckOpen(root + "/unlisted", OpenFlags.Directory, LinuxError.PermissionDenied);
                CheckOpen("/dev/zero", OpenFlags.WriteOnly, LinuxError.PermissionDenied);
            });
        });
    }

    [TestMethod]
    public void ARuntimePathShowsTheMountsBeneathItAndAGrantDoesNot()
    {
        RequireView();
        WithDirectory(root =>
        {
            RunInPrivateNamespace(() =>
            {
                foreach (string name in new[] { "/runtime", "/data" })
                {
                    var mount = EarlySystemInit.MountVirtualFs(root + name + "/overlay", "tmpfs", MountAttrFlags.NoSuid);
                    Assert.IsTrue(mount.Succeeded, mount.Error.ToString());
                    File.WriteAllText(root + name + "/overlay/file", "file");
                }

                using var view = ComponentFileView.Create(Spec([root + "/runtime"], (root + "/data", DirectoryRights.ReadWrite)), BorrowedFd.Invalid);
                RunInView(view, landlock: false, () =>
                {
                    CheckOpen(root + "/runtime/overlay/file", OpenFlags.ReadOnly);
                    CheckOpen(root + "/runtime/overlay/file", OpenFlags.WriteOnly, LinuxError.ReadOnlyFileSystem);
                    CheckOpen(root + "/data/overlay/file", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
                });
            });
        });
    }

    [TestMethod]
    public void RuntimeAliasesUseTheSameMountsEvenInsideAnotherRuntimePath()
    {
        RequireView();
        WithDirectory(root =>
        {
            string runtime = Directory.CreateDirectory(root + "/runtime").FullName;
            Directory.CreateSymbolicLink(runtime + "/alias", "../target");
            Directory.CreateSymbolicLink(root + "/processes", "/proc");
            Directory.CreateSymbolicLink(root + "/chain", "processes");
            Directory.CreateSymbolicLink(root + "/missing", "nowhere");
            Directory.CreateDirectory(root + "/target");
            File.WriteAllText(root + "/target/file", "file");

            using var view = ComponentFileView.Create(Spec(
                [runtime + "/alias", runtime, root + "/chain", runtime + "/alias", root + "/missing"]), BorrowedFd.Invalid);
            RunInView(view, landlock: true, () =>
            {
                CheckOpen(runtime + "/alias/file", OpenFlags.ReadOnly);
                Assert.IsFalse(Path.Exists(root + "/missing"));
                CheckOpen(root + "/chain/self/status", OpenFlags.ReadOnly);
                CheckOpen(root + "/processes/sys", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
            });
        });
    }

    [TestMethod]
    public void ALoopOrAnAliasForTheImageFailsBeforeTheViewIsPublished()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux paths.");
        WithDirectory(root =>
        {
            string loop = root + "/loop";
            Directory.CreateSymbolicLink(loop, "loop");
            Directory.CreateSymbolicLink(root + "/image", "/mnt/os");
            var error = Assert.ThrowsExactly<LinuxException>(() => ComponentFileView.Create(Spec([loop]), BorrowedFd.Invalid).Dispose());
            Assert.AreEqual(LinuxError.TooManySymbolicLinks, error.Error);
            Assert.ThrowsExactly<ArgumentException>(() => ComponentFileView.Create(Spec([root + "/image"]), BorrowedFd.Invalid).Dispose());
        });
    }

    [TestMethod]
    public void NoCrossMountWinsAtOnePathAndAnExplicitRecursiveGrantIncludesSubmounts()
    {
        RequireView();
        WithDirectory(root => RunInPrivateNamespace(() =>
        {
            string data = root + "/data";
            string overlay = data + "/overlay";
            Assert.IsTrue(EarlySystemInit.MountVirtualFs(overlay, "tmpfs", MountAttrFlags.NoSuid).Succeeded);
            File.WriteAllText(overlay + "/file", "file");
            File.WriteAllText(data + "/local", "file");
            using var merged = ComponentFileView.Create(Spec([data, data + "/."], (data + "/", DirectoryRights.Write)), BorrowedFd.Invalid);
            RunInView(merged, landlock: true, () =>
            {
                CheckOpen(data, OpenFlags.Directory);
                CheckOpen(data + "/local", OpenFlags.ReadWrite);
                CheckOpen(overlay + "/file", OpenFlags.ReadOnly, LinuxError.NoSuchFileOrDirectory);
            });

            // A separate child entry is mounted on the existing directory. The parent's Landlock rule
            // also applies, but the child's read-only mount still refuses writes.
            using var nested = ComponentFileView.Create(Spec([overlay], (data, DirectoryRights.ReadWrite)), BorrowedFd.Invalid);
            RunInView(nested, landlock: true, () =>
            {
                CheckOpen(overlay + "/file", OpenFlags.ReadOnly);
                CheckOpen(overlay + "/file", OpenFlags.WriteOnly, LinuxError.ReadOnlyFileSystem);
            });

            using var recursive = ComponentFileView.Create(Spec([], "/bin/sh", null,
                [(data, DirectoryRights.ReadWrite)], noCrossMount: false), BorrowedFd.Invalid);
            RunInView(recursive, landlock: true, () => CheckOpen(overlay + "/file", OpenFlags.ReadWrite));
        }));
    }

    [TestMethod]
    public void MissingNestedMountpointsAreNotCreatedInTheGrantedDirectory()
    {
        RequireView();
        WithDirectory(root =>
        {
            string data = root + "/data";
            string overlay = data + "/overlay";
            Directory.CreateDirectory(overlay);
            RunInPrivateNamespace(() =>
            {
                Assert.IsTrue(EarlySystemInit.MountVirtualFs(overlay, "tmpfs", MountAttrFlags.NoSuid).Succeeded);
                Directory.CreateDirectory(overlay + "/other");
                Directory.CreateDirectory(root + "/target");
                Directory.CreateSymbolicLink(overlay + "/link", "../../target");
                var alias = Spec([overlay + "/link"], (data, DirectoryRights.ReadWrite));
                var missing = Assert.ThrowsExactly<LinuxException>(() => ComponentFileView.Create(alias, BorrowedFd.Invalid).Dispose());
                Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, missing.Error);

                var spec = Spec([overlay + "/other"], (data, DirectoryRights.ReadWrite));
                var error = Assert.ThrowsExactly<LinuxException>(() => ComponentFileView.Create(spec, BorrowedFd.Invalid).Dispose());
                Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, error.Error);
            });
            Assert.IsEmpty(Directory.GetFileSystemEntries(overlay));
        });
    }

    [TestMethod]
    public void AProbeSocketCanBeMountedAloneAndOnlyLandlockRefusesTheConnection()
    {
        RequireView();
        WithDirectory(root =>
        {
            string path = root + "/host.sock";
            using var listener = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
            listener.Bind(new Sockets.UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            using var view = ComponentFileView.Create(Spec([path]), BorrowedFd.Invalid);
            RunInView(view, landlock: false, () => Assert.AreEqual(LinuxError.None, Connect()));
            RunInView(view, landlock: true, () => Assert.AreEqual(LinuxError.PermissionDenied, Connect()));

            LinuxError Connect()
            {
                using var client = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError();
                using var lease = client.Borrow();
                return UnixSocket.Connect(lease.Fd, Encoding.UTF8.GetBytes(path)).Error;
            }
        });
    }

    [TestMethod]
    public void TheNamespaceEndsWithTheComponent()
    {
        RequireView();
        string? parent = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT");
        if (string.IsNullOrEmpty(parent)) Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM.");
        WithDirectory(root =>
        {
            Directory.CreateDirectory(root + "/data");
            LinuxFs.FchownAt(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(root + "/data"), 65534, 65534).ThrowIfError();
            var manager = new CgroupManager(Path.Combine(parent, $"view-test-{Guid.NewGuid():N}"));
            var supervisor = new ComponentSupervisor(manager);
            string[] hostMounts = Mounts();
            ulong[] before = ListMountNamespaces();

            ComponentLaunchSpec Component(string executable) =>
                Spec(["/bin", "/usr/bin", "/lib", "/usr/lib", "/proc", Cgroup], executable, workingDirectory: root + "/data", [(root + "/data", DirectoryRights.ReadWrite)]);

            using (SupervisedProcess process = supervisor.Launch(Component("/bin/sh")))
            {
                // The shell writes in its working directory, so it started where it was told.
                string marker = root + "/data/started";
                Assert.IsTrue(SpinWait.SpinUntil(() => process.TryPollExit(out _) || File.Exists(marker), 10_000));
                Assert.IsTrue(File.Exists(marker), "The component did not start.");
                Assert.HasCount(before.Length + 1, ListMountNamespaces());
                Assert.IsEmpty(NamespaceDescriptors(), "Only the component keeps its namespace.");
                process.StopAndReap(TimeSpan.Zero);
            }
            CollectionAssert.AreEquivalent(before, ListMountNamespaces(), "after a stop");

            using (SupervisedProcess process = supervisor.Launch(Component("/bin/true")))
            {
                Assert.IsFalse(process.WaitForReadiness(TimeSpan.FromSeconds(2)));
                Assert.IsTrue(SpinWait.SpinUntil(() => process.TryPollExit(out _), 2_000));
                process.StopAndReap(TimeSpan.Zero);
            }
            CollectionAssert.AreEquivalent(before, ListMountNamespaces(), "after exit before readiness");

            var error = Assert.ThrowsExactly<LinuxException>(() => supervisor.Launch(Component("/bin/missing")).Dispose());
            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, error.Error);
            StringAssert.Contains(error.Message, "Exec");
            Assert.IsEmpty(NamespaceDescriptors());
            CollectionAssert.AreEquivalent(before, ListMountNamespaces(), "after a failed start");
            CollectionAssert.AreEqual(hostMounts, Mounts());
            Directory.Delete(manager.RootPath);
        });
    }

    internal static string[] NamespaceDescriptors() =>
        Directory.GetFiles("/proc/self/fd").Select(static fd =>
        {
            try { return File.ResolveLinkTarget(fd, false)?.Name ?? ""; }
            catch (IOException) { return ""; } // The descriptor of the enumeration
        }).Where(static name => name.StartsWith("mnt:", StringComparison.Ordinal)).ToArray();

    // listns(2) lists the namespaces that are in use, and not only those of the visible processes.
    private static ulong[] ListMountNamespaces()
    {
        // struct ns_id_req { u32 size; u32 spare; u64 ns_id; u32 ns_type; u32 spare2; u64 user_ns_id; }
        byte[] request = GC.AllocateArray<byte>(32, pinned: true);
        BinaryPrimitives.WriteInt32LittleEndian(request, request.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), (uint)CloneFlags.NewMount);
        ulong[] ids = GC.AllocateArray<ulong>(256, pinned: true);
        nint count = LinuxSyscall.Syscall4(LinuxSyscallId.ListNs, Marshal.UnsafeAddrOfPinnedArrayElement(request, 0),
            Marshal.UnsafeAddrOfPinnedArrayElement(ids, 0), ids.Length, 0);
        LinuxResult.FromRaw(count).ThrowIfError("listns");
        return ids[..(int)count];
    }

    private static string[] Mounts() => File.ReadLines("/proc/thread-self/mountinfo").Select(static line =>
    {
        string[] fields = line.Split(' ');
        Assert.AreEqual("-", fields[6], $"The mount must be private: {line}");
        return $"{fields[4]} {fields[5].Replace(",relatime", "", StringComparison.Ordinal)}";
    }).ToArray();

    private static void CheckOpen(string path, OpenFlags flags, LinuxError expected = default)
    {
        var how = OpenHow.Create(flags | OpenFlags.CloExec, mode: flags.HasFlag(OpenFlags.Create) ? 0x180u : 0u);
        var result = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        if (result.IsSuccess) result.Value.Dispose();
        Assert.AreEqual(expected, result.Error, $"{path} ({flags})");
    }

    // setns(2) and Landlock are per thread, and unshare gives the thread a root and a current directory of its own.
    private static void RunInView(ComponentFileView view, bool landlock, Action action) => RunInPrivateNamespace(() =>
    {
        using FdLease mounts = view.MountNamespace.Borrow();
        using FdLease ruleset = view.LandlockRuleset.Borrow();
        LinuxProcess.SetNs(mounts.Fd, CloneFlags.NewMount).ThrowIfError("setns");
        if (landlock) Landlock.RestrictSelf(ruleset.Fd).ThrowIfError("landlock_restrict_self");
        action();
    });

    private static void RunInPrivateNamespace(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                LinuxProcess.Unshare(CloneFlags.NewMount).ThrowIfError("unshare");
                var isPrivate = new MountAttr { Propagation = MountPropagation.Private };
                LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, "/"u8, (uint)OpenTreeFlags.Recursive, in isPrivate).ThrowIfError("make mounts private");
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void WithDirectory(Action<string> action)
    {
        var root = Directory.CreateTempSubdirectory("melody-view-");
        try
        {
            LinuxFs.FchmodAt(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(root.FullName), 0x1ED /* 0755 */).ThrowIfError();
            action(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    internal static void RequireView()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || LinuxProcess.GetEuid() != 0) Assert.Inconclusive("Requires Linux and root.");
        KernelFeatures features = KernelFeatureProbe.Probe();
        if (!features.OpenTreeNamespaceSupported || features.LandlockAbiVersion < ComponentSupervisor.RequiredLandlockAbi)
            Assert.Inconclusive($"Requires Linux 7.0 and Landlock ABI {ComponentSupervisor.RequiredLandlockAbi}.");
    }

    private static ComponentLaunchSpec Spec(string[] runtime, params (string Path, DirectoryRights Rights)[] grants) =>
        Spec(runtime, "/bin/sh", null, grants);

    private static ComponentLaunchSpec Spec(
        string[] runtime, string executable, string? workingDirectory, (string Path, DirectoryRights Rights)[] grants, bool noCrossMount = true) => new()
    {
        Grant = new CapabilityGrant("app", "gen", "App.dll", IsolationProfile.App, NetworkIsolationMode.None, ResourceQuota.DefaultApp, true,
            grants.ToDictionary(static grant => grant.Path, grant => new ResolvedDirectoryGrant(grant.Path, grant.Path, grant.Rights, true, noCrossMount)),
            new Dictionary<string, ResolvedDeviceGrant>(), new HashSet<string>()),
        ExecutablePath = executable,
        Arguments = [executable, "-c", "echo > started; exec sleep 60"],
        Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" },
        ReadOnlyRuntimePaths = runtime,
        WorkingDirectory = workingDirectory,
    };
}
