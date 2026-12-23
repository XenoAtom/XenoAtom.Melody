// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using Sockets = System.Net.Sockets;

namespace XenoAtom.Melody.Tests;

// What development opens, and that nothing else is open then.
public sealed partial class ServiceSandboxTests
{
    private const string Diagnostics = $"{ComponentSupervisor.DiagnosticsDirectory}/{Id}";
    private const string OtherFamily = "socket " + NotPermitted;

    private static readonly DevelopmentLaunch s_hotReload = new(HotReload: new("XenoAtom.Melody.Tests.dll", "MIIB"));

    [TestMethod]
    public void NormalStart_HasNoOpening()
    {
        foreach (NetworkRequest? network in new[] { null, new NetworkRequest() })
        {
            using Service service = Start(new() { Network = network });
            Assert.IsNull(service.Process.SandboxAccess);
            Assert.AreEqual("False", service.Ask("has-run-hook"));
            CollectionAssert.AreEqual(Array.Empty<string>(), service.Mounts(ComponentSupervisor.DiagnosticsDirectory));
            Assert.AreEqual(NotFound, service.Ask($"open {ComponentSupervisor.DiagnosticsDirectory} 0"));
            Assert.AreEqual("", service.Ask("list /tmp"));
            AssertTemporaryFilesAreOnlyFiles(service);
            Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Listen} 4 1"));
        }
    }

    [TestMethod]
    public void Development_OpensOnlyTheFolderForDiagnostics()
    {
        string[] mounts;
        using (Service service = Start(new())) mounts = service.Mounts("/");

        using (Service service = Start(new(), development: new()))
        {
            CollectionAssert.AreEqual((string[])[.. mounts.Append(Diagnostics).Order(StringComparer.Ordinal)], service.Mounts("/"));
            StringAssert.Matches(service.Ask("read /proc/self/mountinfo"), new($@" {Diagnostics} rw,nosuid,nodev,noexec.*[ ,]size=65536k,mode=700,uid=900,gid=900"));

            // What .NET itself creates there: the socket for profilers, and two pipes for a debugger.
            int pid = service.Process.Pid;
            StringAssert.Matches(service.Ask($"list {Diagnostics}"), new($@"^clr-debug-pipe-{pid}-\d+-in clr-debug-pipe-{pid}-\d+-out dotnet-diagnostic-{pid}-\d+-socket$"));
            Assert.AreEqual(Allowed, service.Ask($"make-socket {Diagnostics}/socket"));
            Assert.AreEqual(Allowed, service.Ask($"make-pipe {Diagnostics}/pipe"));
            Assert.AreEqual(Denied, service.Ask($"execute {Diagnostics}/program"));
            Assert.AreEqual(Denied, service.Ask($"link /etc/passwd {Diagnostics}/link"));
            Assert.AreEqual(Denied, service.Ask($"make-device {Diagnostics}/device"));

            // Everything else is as in an installed service.
            Assert.AreEqual("False", service.Ask("has-run-hook"));
            AssertTemporaryFilesAreOnlyFiles(service);
            Assert.AreNotEqual(new FileInfo("/proc/self/ns/net").LinkTarget, GetNetwork(service));
            foreach (int family in new[] { Inet, Inet6, Netlink }) Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {family} {Stream} 0"), $"family {family}");
            AssertRefusedForAll(service, listens: true);
        }

        using (Service service = Start(new() { Network = new() }, development: new()))
        {
            foreach (int family in new[] { Inet, Inet6 })
            {
                foreach (int port in new[] { 0, 80, 40000 }) Assert.AreEqual(Denied, service.Ask($"bind {family} {Stream} {port}"), $"TCP {port}");
            }
            AssertRefusedForAll(service, listens: true);
        }
    }

    [TestMethod]
    public void System_ConnectsToTheDiagnosticsOfTheProcess()
    {
        using Service service = Start(new(), development: new(WaitForDebugger: true));
        Assert.AreEqual("", service.Ask("list /tmp"));

        // Others in the folder: of a program that the service has started, and one that is no socket.
        Assert.AreEqual(Allowed, service.Ask($"make-socket {Diagnostics}/dotnet-diagnostic-1-1-socket"));
        Assert.AreEqual(Allowed, service.Ask($"open {Diagnostics}/dotnet-diagnostic-{service.Process.Pid}0-1-socket {CreateFile}"));
        using OwnedFd connection = service.Process.SandboxAccess!.ConnectDiagnostics(service.Process.Pid);

        // ProcessInfo of the IPC protocol of .NET. The answer has the same header, and begins with the number of the process.
        byte[] request = [.. "DOTNET_IPC_V1\0"u8, 20, 0, 4, 0, 0, 0];
        Write(connection, request);
        byte[] answer = Read(connection, 28);
        CollectionAssert.AreEqual(request[..14], answer[..14]);
        Assert.AreEqual(service.Process.Pid, BinaryPrimitives.ReadInt64LittleEndian(answer.AsSpan(20)));

        // It ends with the process, and nobody can connect any more.
        service.Process.KillGroup();
        Assert.IsTrue(service.Process.WaitForExit(s_timeout));
        Assert.ThrowsExactly<LinuxException>(() => service.Process.SandboxAccess.ConnectDiagnostics(service.Process.Pid).Dispose());
        service.Process.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => service.Process.SandboxAccess.ConnectDiagnostics(service.Process.Pid).Dispose());
    }

    [TestMethod]
    public void System_FollowsNoLinkOfAService()
    {
        // A service cannot make a link today. This is the second line.
        string directory = Directory.CreateTempSubdirectory("melody-").FullName;
        try
        {
            using var system = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
            system.Bind(new Sockets.UnixDomainSocketEndPoint($"{directory}/system"));
            system.Listen();
            string folder = Directory.CreateDirectory($"{directory}/folder").FullName;
            using var access = new SandboxAccess(LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(folder), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError(), null, null);
            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, Assert.ThrowsExactly<LinuxException>(() => access.ConnectDiagnostics(5).Dispose()).Error);
            foreach (string target in new[] { "../system", $"{directory}/system" })
            {
                File.CreateSymbolicLink($"{folder}/dotnet-diagnostic-5-1-socket", target);
                Assert.AreEqual(LinuxError.TooManySymbolicLinks, Assert.ThrowsExactly<LinuxException>(() => access.ConnectDiagnostics(5).Dispose()).Error);
                File.Delete($"{folder}/dotnet-diagnostic-5-1-socket");
            }
            Assert.ThrowsExactly<InvalidOperationException>(() => access.AcceptHotReload());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void HotReload_ReachesOnlyItsPort()
    {
        using var other = new Sockets.TcpListener(IPAddress.Loopback, 0);
        other.Start();
        using Service service = Start(new(), development: s_hotReload);
        Assert.AreEqual("True", service.Ask("has-run-hook"));
        int port = service.Process.SandboxAccess!.HotReloadPort;
        CollectionAssert.Contains(service.Ask("environment").Split('\n'), $"DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT=ws://127.0.0.1:{port}");
        Assert.AreEqual(LinuxError.TryAgain, service.Process.SandboxAccess.AcceptHotReload().Error);

        // Connections that have ended already are not given to anybody.
        for (int i = 0; i < 3; i++) Assert.AreEqual(Allowed, service.Ask($"connect-loopback {port}"));
        Assert.AreEqual(Allowed, service.Ask($"keep-connection hello {port}"));
        using (OwnedFd connection = service.Process.SandboxAccess.AcceptHotReload().ThrowIfError()) Assert.AreEqual("hello", Encoding.UTF8.GetString(Read(connection, 5)));
        Assert.AreEqual(LinuxError.TryAgain, service.Process.SandboxAccess.AcceptHotReload().Error);

        // It is alone in its network, in which only System listens, and cannot connect to another port there either.
        Assert.AreNotEqual(new FileInfo("/proc/self/ns/net").LinkTarget, GetNetwork(service));
        foreach (int refused in new[] { ((IPEndPoint)other.LocalEndpoint).Port, 7700, 53 }) Assert.AreEqual(Denied, service.Ask($"connect-loopback {refused}"), $"{refused}");
        foreach (int family in new[] { Inet, Inet6 })
        {
            Assert.AreEqual(OtherFamily, service.Ask($"bind {family} {Datagram} 0"), "UDP");
            foreach (int refused in new[] { 0, port, 40000 }) Assert.AreEqual(Denied, service.Ask($"bind {family} {Stream} {refused}"), $"{refused}");
        }
        Assert.AreEqual(OtherFamily, service.Ask($"connect {Datagram} 53"));
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {Netlink} {Raw} 0"));
        Assert.AreEqual(NotFound, service.Ask("open /run/melody/network 0"));
        AssertTemporaryFilesAreOnlyFiles(service);
        AssertRefusedForAll(service, listens: true);
        Assert.IsFalse(other.Pending());
    }

    [TestMethod]
    public void HotReload_OnTheNetworkOfTheMachine_TakesOnlyTheService()
    {
        using Service service = Start(new() { Network = new() }, development: s_hotReload);
        Assert.AreEqual(new FileInfo("/proc/self/ns/net").LinkTarget, GetNetwork(service));
        SandboxAccess access = service.Process.SandboxAccess!;

        // Another service on the same network, and System itself: they come first, and are refused.
        using Service stranger = Start(new() { Network = new() }, userId: 901, group: Group + "-stranger");
        Assert.AreEqual(Allowed, stranger.Ask($"keep-connection stranger {access.HotReloadPort}"));
        using var system = new Sockets.TcpClient();
        system.Connect(IPAddress.Loopback, access.HotReloadPort);
        Assert.AreEqual(Allowed, service.Ask($"keep-connection service {access.HotReloadPort}"));
        using (OwnedFd connection = access.AcceptHotReload().ThrowIfError()) Assert.AreEqual("service", Encoding.UTF8.GetString(Read(connection, 7)));
        Assert.AreEqual(LinuxError.TryAgain, access.AcceptHotReload().Error);
        Assert.AreEqual(0, system.GetStream().Read(new byte[1]), "The connection of the other one was closed.");

        // Somebody who connects all the time keeps the caller only for a moment.
        for (int i = 0; i < 6; i++) Assert.AreEqual(Allowed, stranger.Ask($"keep-connection stranger {access.HotReloadPort}"));
        Assert.AreEqual(LinuxError.TryAgain, access.AcceptHotReload().Error);
    }

    [TestMethod]
    public void Development_LeavesNothingAfterTheProcess()
    {
        using (Start(new(), development: s_hotReload)) { }
        int descriptors = CountDescriptors();
        int networks = Count(CloneFlags.NewNet), views = Count(CloneFlags.NewMount);
        for (int i = 0; i < 5; i++)
        {
            using Service service = Start(new(), development: s_hotReload);
            Assert.AreEqual(Allowed, service.Ask($"keep-connection hello {service.Process.SandboxAccess!.HotReloadPort}"));
            using OwnedFd connection = service.Process.SandboxAccess.AcceptHotReload().ThrowIfError();
            using OwnedFd diagnostics = service.Process.SandboxAccess.ConnectDiagnostics(service.Process.Pid);
            Assert.AreEqual(networks + 1, Count(CloneFlags.NewNet));
            Assert.IsGreaterThan(descriptors + 1, CountDescriptors(), "At least the process and the folder for diagnostics.");

            // Once by its own end, and otherwise as after a crash.
            if (i == 0) service.Process.StopAndReap(s_timeout);
            else service.Process.KillGroup();
            Assert.IsTrue(service.Process.WaitForExit(s_timeout));
        }

        Assert.AreEqual(descriptors, CountDescriptors());
        // The kernel removes an empty network a moment after its last user.
        Assert.IsTrue(SpinWait.SpinUntil(() => Count(CloneFlags.NewNet) == networks && Count(CloneFlags.NewMount) == views, s_timeout), $"{Count(CloneFlags.NewNet)} networks and {Count(CloneFlags.NewMount)} views, before {networks} and {views}");

        // The next start for the machine is a normal one again.
        using Service next = Start(new());
        Assert.IsNull(next.Process.SandboxAccess);
        CollectionAssert.AreEqual(Array.Empty<string>(), next.Mounts(ComponentSupervisor.DiagnosticsDirectory));

        static int Count(CloneFlags type) => ComponentFileViewTests.ListNamespaces(type).Length;

        // Processes, namespaces and the roots of detached mounts. The test runner has others, which come and go. A socket of Hot Reload would keep its network.
        static int CountDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd").Select(static path => new FileInfo(path).LinkTarget ?? "")
            .Count(static target => target == "/" || target.Contains("pidfd", StringComparison.Ordinal) || target.StartsWith("net:", StringComparison.Ordinal) || target.StartsWith("mnt:", StringComparison.Ordinal));
    }

    [TestMethod]
    public void WrongDevelopment_StartsNoProcess()
    {
        int networks = ComponentFileViewTests.ListNamespaces(CloneFlags.NewNet).Length;
        Assert.ThrowsExactly<ArgumentException>(() => Start(new(), development: new(HotReload: new("../agent.dll", "MIIB"))));
        Assert.AreEqual(string.Empty, File.ReadAllText($"{_cgroups}/{Group}/cgroup.procs"));
        Assert.IsTrue(SpinWait.SpinUntil(() => ComponentFileViewTests.ListNamespaces(CloneFlags.NewNet).Length == networks, s_timeout));
    }

    // Sockets and pipes are only for the folder of .NET. A service that needs them in /tmp has to fail during development too.
    private static void AssertTemporaryFilesAreOnlyFiles(Service service)
    {
        Assert.AreEqual(Denied, service.Ask("make-socket /tmp/socket"));
        Assert.AreEqual(Denied, service.Ask("make-pipe /tmp/pipe"));
        Assert.AreEqual(Denied, service.Ask("execute /tmp/program"));
    }

    private static string GetNetwork(Service service) => service.Ask("links /proc/self/ns").Split('\n').Single(static line => line.StartsWith("net ", StringComparison.Ordinal))["net ".Length..];

    private static void Write(OwnedFd socket, byte[] data)
    {
        using FdLease lease = socket.Borrow();
        Assert.AreEqual(data.Length, (int)UnixSocket.SendMsg(lease.Fd, data).ThrowIfError());
    }

    private static byte[] Read(OwnedFd socket, int count)
    {
        using FdLease lease = socket.Borrow();
        byte[] data = new byte[count];
        for (int read = 0; read < count;)
        {
            Assert.AreEqual(1, Poll.Wait([new PollFd(lease.Fd, PollEvents.In)], s_timeout).ThrowIfError(), "No answer");
            using UnixRecvResult part = UnixSocket.RecvMsg(lease.Fd, data.AsSpan(read), maxFds: 0, MsgFlags.None).ThrowIfError();
            Assert.AreNotEqual(0, part.BytesReceived, "The other side has closed the connection.");
            read += part.BytesReceived;
        }
        return data;
    }
}
