// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class ComponentLandlockTests
{
    [TestMethod]
    [DataRow(DirectoryRights.None, LandlockAccessFs.None)]
    [DataRow(DirectoryRights.Read, LandlockAccessFs.ReadFile)]
    [DataRow(DirectoryRights.List, LandlockAccessFs.ReadDir)]
    [DataRow(DirectoryRights.Execute, LandlockAccessFs.Execute)]
    [DataRow(DirectoryRights.Write, LandlockAccessFs.WriteFile | LandlockAccessFs.Truncate)]
    [DataRow(DirectoryRights.Create, LandlockAccessFs.MakeReg | LandlockAccessFs.MakeDir | LandlockAccessFs.Refer)]
    [DataRow(DirectoryRights.Delete, LandlockAccessFs.RemoveFile | LandlockAccessFs.RemoveDir)]
    public void DirectoryRightsGrantOnlyTheRequestedOperations(DirectoryRights rights, LandlockAccessFs access)
    {
        Assert.AreEqual(access, ComponentSupervisor.MapDirectoryRightsToLandlock(rights));
    }

    [TestMethod]
    public void ADirectoryGrantMustOpenAnExistingDirectory()
    {
        RequireLandlock();
        var supervisor = new ComponentSupervisor();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, "data");
            var spec = Spec(path);
            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, OpenError());
            File.WriteAllText(path, "not a directory");
            Assert.AreEqual(LinuxError.NotADirectory, OpenError());

            LinuxError OpenError() => Assert.ThrowsExactly<LinuxException>(() =>
            {
                using var ruleset = supervisor.CreateLandlockRuleset(spec);
            }).Error;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void SupervisorEnforcesTheRuntimeAndDataGrantsWithoutGivingSocketOrPortRights()
    {
        RequireLandlock();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string data = root.CreateSubdirectory("data").FullName;
            string runtime = root.CreateSubdirectory("runtime").FullName;
            string alias = Path.Combine(root.FullName, "alias");
            Directory.CreateSymbolicLink(alias, runtime);
            string library = Path.Combine(runtime, "library");
            string config = Path.Combine(root.FullName, "config");
            string other = Path.Combine(root.FullName, "other");
            File.WriteAllText(library, "library");
            File.WriteAllText(config, "config");
            File.WriteAllText(other, "other");
            using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var endpoint = new UnixDomainSocketEndPoint(Path.Combine(data, "host.sock"));
            server.Bind(endpoint);
            server.Listen();
            using var ruleset = new ComponentSupervisor().CreateLandlockRuleset(
                Spec(data, alias, config, "/dev/null", "/dev/zero", "/proc", Path.Combine(root.FullName, "optional")));
            using var pin = ruleset.Pin();
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    LinuxProcess.SetNoNewPrivs().ThrowIfError();
                    Landlock.RestrictSelf(pin.Fd).ThrowIfError();
                    CheckOpen(library, OpenFlags.ReadOnly);
                    CheckOpen(config, OpenFlags.ReadOnly);
                    CheckOpen("/dev/null", OpenFlags.ReadWrite);
                    CheckOpen("/dev/zero", OpenFlags.ReadOnly);
                    CheckOpen("/dev/zero", OpenFlags.WriteOnly, LinuxError.PermissionDenied);
                    CheckOpen(data, OpenFlags.Directory);
                    CheckOpen("/proc/self/status", OpenFlags.ReadOnly);
                    CheckOpen(config, OpenFlags.WriteOnly, LinuxError.PermissionDenied);
                    CheckOpen(library, OpenFlags.WriteOnly, LinuxError.PermissionDenied);
                    CheckOpen(other, OpenFlags.ReadOnly, LinuxError.PermissionDenied);
                    CheckOpen(root.FullName, OpenFlags.Directory, LinuxError.PermissionDenied);
                    string file = Path.Combine(data, "file");
                    CheckOpen(file, OpenFlags.Create | OpenFlags.ReadWrite);
                    CheckOpen(file, OpenFlags.WriteOnly | OpenFlags.Truncate);
                    File.Delete(file);
                    using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    AssertDenied(() => client.Connect(endpoint));
                    // DirectoryRights.Create does not grant MAKE_SOCK.
                    AssertDenied(() => client.Bind(new UnixDomainSocketEndPoint(Path.Combine(data, "app.sock"))));
                    var port = new IPEndPoint(IPAddress.Loopback, 4623);
                    foreach (var protocol in new[] { ProtocolType.Tcp, ProtocolType.Udp })
                    {
                        using var socket = new Socket(AddressFamily.InterNetwork,
                            protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);
                        AssertDenied(() => socket.Bind(port));
                        AssertDenied(() => socket.Connect(port));
                        if (protocol == ProtocolType.Udp) AssertDenied(() => socket.SendTo([1], port));
                    }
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
        finally
        {
            root.Delete(recursive: true);
        }

        static void AssertDenied(Action action) =>
            Assert.AreEqual(SocketError.AccessDenied, Assert.ThrowsExactly<SocketException>(action).SocketErrorCode);

        static void CheckOpen(string path, OpenFlags flags, LinuxError expected = default)
        {
            var how = OpenHow.Create(flags | OpenFlags.CloExec, mode: flags.HasFlag(OpenFlags.Create) ? 0x180u : 0u);
            var result = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
            if (result.IsSuccess) result.Value.Dispose();
            Assert.AreEqual(expected, result.Error, $"{path} ({flags})");
        }
    }

    private static void RequireLandlock()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || !Landlock.ProbeAbiVersion().TryGetValue(out int abi) ||
            abi < ComponentSupervisor.RequiredLandlockAbi)
        {
            Assert.Inconclusive($"Requires Landlock ABI v{ComponentSupervisor.RequiredLandlockAbi}.");
        }
    }

    private static ComponentLaunchSpec Spec(string data, params string[] runtime) => new()
    {
        Grant = new CapabilityGrant("app", "gen", "App.dll", IsolationProfile.App,
            NetworkIsolationMode.None, ResourceQuota.DefaultApp, true,
            new Dictionary<string, ResolvedDirectoryGrant> { ["data"] = new("data", data, DirectoryRights.ReadWrite, true, true) },
            new Dictionary<string, ResolvedDeviceGrant>(), new HashSet<string>()),
        ExecutablePath = "/usr/dotnet/dotnet",
        Arguments = ["/usr/dotnet/dotnet"],
        ReadOnlyRuntimePaths = runtime,
    };
}
