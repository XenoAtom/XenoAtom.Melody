// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Text;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using ProcessExitStatus = XenoAtom.Melody.Linux.Process.ProcessExitStatus;
using Sockets = System.Net.Sockets;

namespace XenoAtom.Melody.Tests;

/// <summary>
/// The sandbox of a service on Melody's kernel. <see cref="SandboxProbe"/> runs in it and tries what a service must not do.
/// An answer is an error number: which one tells what part of the sandbox has refused.
/// </summary>
[TestClass]
[DoNotParallelize] // The tests share the devices, the ports and a setting of the kernel.
public sealed partial class ServiceSandboxTests
{
    private const string Allowed = "0", NotPermitted = "1" /* EPERM */, NotFound = "2" /* ENOENT */, BadDescriptor = "9" /* EBADF */, Denied = "13" /* EACCES */, NoTerminal = "25" /* ENOTTY */, ReadOnlyFiles = "30" /* EROFS */, NoOption = "92" /* ENOPROTOOPT */;
    private const int WriteOnly = 1, CreateFile = 0x40 | WriteOnly; // O_CREAT
    private const int Unix = 1, Inet = 2, Inet6 = 10, Netlink = 16, Stream = 1, Datagram = 2, Raw = 3;
    private const string Id = "test.probe", Group = "system/" + Id;
    private const uint UserId = 900;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private string _cgroups = null!, _state = null!;
    private ComponentSupervisor _supervisor = null!;

    public required TestContext TestContext { get; init; }

    [TestInitialize]
    public void Create()
    {
        string? parent = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT");
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || string.IsNullOrEmpty(parent) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");

        // The sandbox does not pass on where the library is, so the probe has its own.
        string library = Path.Combine(AppContext.BaseDirectory, "libxenoatom_melody_linux.so");
        if (!File.Exists(library)) File.Copy(Environment.GetEnvironmentVariable("XENOATOM_MELODY_LINUX_SHIM_PATH")!, library);

        string name = $"sandbox-{Guid.NewGuid():N}";
        _cgroups = $"{parent}/{name}";
        _state = $"/{name}";
        _supervisor = new ComponentSupervisor(new CgroupManager(_cgroups)) { LastCgroups = new CgroupManager($"{parent}/last-{name}"), StateRoot = _state };
    }

    [TestCleanup]
    public void Remove()
    {
        if (_supervisor is null) return;
        foreach (CgroupManager groups in new[] { new CgroupManager(_cgroups), _supervisor.LastCgroups })
        {
            groups.KillAndRemoveAllCgroups();
            if (Directory.Exists(groups.RootPath)) Directory.Delete(groups.RootPath);
        }

        if (Directory.Exists(_state)) Directory.Delete(_state, recursive: true);
    }

    [TestMethod]
    public void Service_HasOnlyItsDescriptors()
    {
        // System opens everything with O_CLOEXEC. These two are mistakes.
        using OwnedFd memory = MemFd.Create("leaked"u8, MemFdFlags.None).ThrowIfError();
        (OwnedFd first, OwnedFd second) = UnixSocket.SocketPair(SocketType.Stream).ThrowIfError();
        using (first)
        using (second)
        {
            string[] here = [.. Links("/proc/self/fd").Values.Where(static target => target.StartsWith("socket:", StringComparison.Ordinal) || target.StartsWith("pipe:", StringComparison.Ordinal))];
            using Service service = Start(new());
            Dictionary<int, string> links = Parse(service.Ask("links /proc/self/fd"));
            TestContext.WriteLine(string.Join('\n', links.Select(static link => $"{link.Key} {link.Value}")));

            for (int i = 0; i <= 2; i++) Assert.AreEqual("/dev/null", links[i]);
            Assert.AreEqual(Links("/proc/self/fd")[service.ControlOfService.DangerousGetRawFd()], links[3]);
            Assert.AreEqual(Links("/proc/self/fd")[service.LogOfService.DangerousGetRawFd()], links[4]);
            // The rest is what the runtime opened after the start.
            foreach ((int number, string target) in links.Where(static link => link.Key > 4))
            {
                CollectionAssert.DoesNotContain(here, target, $"{number}");
                Assert.IsFalse(target.Contains("leaked", StringComparison.Ordinal), $"{number}: {target}");
            }
        }

        static Dictionary<int, string> Parse(string text) => text.Split('\n').Select(static line => line.Split(' ', 2)).ToDictionary(static pair => int.Parse(pair[0]), static pair => pair[1]);

        static Dictionary<int, string> Links(string directory) => Directory.GetFileSystemEntries(directory)
            .Select(static path => (Number: int.Parse(Path.GetFileName(path)), new FileInfo(path).LinkTarget)).Where(static link => link.LinkTarget is not null).ToDictionary(static link => link.Number, static link => link.LinkTarget!);
    }

    [TestMethod]
    public void Service_HasOnlyTheEnvironmentOfTheSandbox()
    {
        using Service service = Start(new(), environment: new() { ["MELODY_GENERATION"] = "gen-1", ["MELODY_BOOT_ID"] = "boot-1", ["HOME"] = "/root", ["MELODY_LOG_FD"] = "9" });
        Assert.AreEqual("""
            DOTNET_CrashReportRootPath=/run/melody/crash
            DOTNET_CrashReportTimeoutSeconds=5
            DOTNET_EnableCrashReportOnly=1
            DOTNET_EnableDiagnostics=0
            DOTNET_EnableWriteXorExecute=1
            DOTNET_ROOT=/usr/dotnet
            HOME=/tmp
            MELODY_BOOT_ID=boot-1
            MELODY_COMPONENT=test.probe
            MELODY_GENERATION=gen-1
            MELODY_LOG_FD=4
            TMPDIR=/tmp
            """.ReplaceLineEndings("\n"), service.Ask("environment"));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Start(new(), environment: new() { ["LD_PRELOAD"] = "/tmp/a.so" }));
    }

    [TestMethod]
    public void Service_HasExactlyTheCapabilitiesAndTheGroupsOfItsRights()
    {
        using (Service service = Start(new()))
        {
            AssertStatus(service, "0000000000000000", "");
            Assert.AreEqual($"{NotPermitted} {NotPermitted}", service.Ask("set-time"));
            Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.SetHostName} 0 0"));
        }

        using (Service service = Start(new() { Kernel = [KernelRight.SetTime], Devices = [new() { Class = "input" }, new() { Class = "display", ReadWrite = true }, new() { Class = "gpu", ReadWrite = true }] }))
        {
            AssertStatus(service, "0000000002000000", "27 97 98"); // Only CAP_SYS_TIME
            Assert.AreEqual($"{Allowed} {Allowed}", service.Ask("set-time"));
            Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.SetHostName} 0 0"));
        }

        foreach (KernelRight right in new[] { KernelRight.ReadKernelLog, KernelRight.ReceiveCrashDumps, KernelRight.ReadKernelCrashes })
        {
            using Service service = Start(new() { Kernel = [right] });
            AssertStatus(service, "0000000000000000", "");
        }

        using (Service service = Start(new() { Kernel = [KernelRight.LoadModules] })) AssertStatus(service, "0000000000010000", "");
        using (Service service = Start(new() { Kernel = [KernelRight.ManageDevices] })) AssertStatus(service, "000000000000000b", ""); // CAP_CHOWN, CAP_DAC_OVERRIDE, CAP_FOWNER
        using (Service service = Start(new() { Devices = [new() { Class = "disks", ReadWrite = true }] })) AssertStatus(service, "0000000000000000", "6");
        using (Service service = Start(new() { Kernel = [KernelRight.ManageNetwork], Network = new() })) AssertStatus(service, "0000000000001000", ""); // Only CAP_NET_ADMIN

        static void AssertStatus(Service service, string capabilities, string groups)
        {
            Dictionary<string, string> status = service.Ask("read /proc/self/status").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line.Split(':', 2)).ToDictionary(static pair => pair[0], static pair => pair[1].Trim());
            foreach (string set in new[] { "CapEff", "CapPrm", "CapInh", "CapBnd", "CapAmb" }) Assert.AreEqual(capabilities, status[set], set);
            Assert.AreEqual(groups, status["Groups"]);
            Assert.AreEqual("900\t900\t900\t900", status["Uid"]);
            Assert.AreEqual("900\t900\t900\t900", status["Gid"]);
            Assert.AreEqual("1", status["NoNewPrivs"]);
            Assert.AreEqual("2", status["Seccomp"]);
        }
    }

    [TestMethod]
    public void ServiceAsRoot_IsRefused() =>
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Start(new(), userId: 0));

    [TestMethod]
    public void ServiceWithoutNetwork_IsAlone()
    {
        using Service service = Start(new());
        Assert.AreNotEqual(new FileInfo("/proc/self/ns/net").LinkTarget, service.Ask("links /proc/self/ns").Split('\n').Single(static line => line.StartsWith("net ", StringComparison.Ordinal))["net ".Length..]);
        foreach (int family in new[] { Inet, Inet6, Netlink, 17, 38, 40, 43 }) Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {family} {Datagram} 0"), $"family {family}");
        AssertRefusedForAll(service);
    }

    [TestMethod]
    public void ServiceWithNetwork_ConnectsButOpensNoPort()
    {
        ServiceNetwork.AllowLowPorts();
        using Service service = Start(new() { Network = new() });
        Assert.AreEqual(new FileInfo("/proc/self/ns/net").LinkTarget, service.Ask("links /proc/self/ns").Split('\n').Single(static line => line.StartsWith("net ", StringComparison.Ordinal))["net ".Length..]);
        AssertRefusedForAll(service);

        using var listener = new Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Assert.AreEqual(Allowed, service.Ask($"connect {Stream} {((IPEndPoint)listener.LocalEndpoint).Port}"));
        Assert.AreEqual(Allowed, service.Ask($"connect {Datagram} 53"));
        Assert.AreEqual(Allowed, service.Ask($"bind {Inet} {Datagram} 0"), "The resolver binds to any free port.");
        Assert.AreEqual(Allowed, service.Ask($"bind {Inet6} {Datagram} 0"));
        Assert.AreEqual(Allowed, service.Ask($"call {LinuxSyscallId.Socket} {Netlink} {Raw} 0"), "The list of the addresses");

        foreach (int family in new[] { Inet, Inet6 })
        {
            foreach (int port in new[] { 0, 53, 80, 8080, 40000 }) Assert.AreEqual(Denied, service.Ask($"bind {family} {Stream} {port}"), $"TCP {port}");
            foreach (int port in new[] { 53, 68, 5353, 40000 }) Assert.AreEqual(Denied, service.Ask($"bind {family} {Datagram} {port}"), $"UDP {port}");
            Assert.AreEqual("1001", service.Ask($"listen {family} {Stream} -1"), "listen without bind");
        }
    }

    [TestMethod]
    public void ServiceWithPorts_OpensOnlyThese()
    {
        ServiceNetwork.AllowLowPorts();
        Assert.AreEqual("0", File.ReadAllText("/proc/sys/net/ipv4/ip_unprivileged_port_start").Trim());
        using Service service = Start(new() { Network = new() { Listen = [80, 7700] } });
        foreach (int family in new[] { Inet, Inet6 })
        {
            foreach (int port in new[] { 80, 7700 })
            {
                Assert.AreEqual(Allowed, service.Ask($"listen {family} {Stream} {port}"), $"TCP {port}");
                Assert.AreEqual(Allowed, service.Ask($"bind {family} {Datagram} {port}"), $"UDP {port}");
            }

            foreach (int port in new[] { 0, 81, 443, 7701, 40000 }) Assert.AreEqual(Denied, service.Ask($"listen {family} {Stream} {port}"), $"TCP {port}");
            foreach (int port in new[] { 81, 7701, 40000 }) Assert.AreEqual(Denied, service.Ask($"bind {family} {Datagram} {port}"), $"UDP {port}");
        }

        AssertRefusedForAll(service, listens: true);
        TestContext.WriteLine($"listen without bind, with granted ports: {service.Ask($"listen {Inet} {Stream} -1")}");
    }

    /// <summary>What waits in a socket counts for the process that sends. A client creates both ends of its connections, so it must not decide how much that is.</summary>
    [TestMethod]
    public void SendBufferOfASocket_GrowsOnlyWithARight()
    {
        const string Setting = "/proc/sys/net/core/wmem_max", Default = "/proc/sys/net/core/wmem_default";
        const int None = 0, SendBuffer = 7 /* SO_SNDBUF */, SendBufferForce = 32; // SO_SNDBUFFORCE
        string before = File.ReadAllText(Setting), standard = File.ReadAllText(Default).Trim();
        try
        {
            using Service service = Start(new());
            using Service manager = Start(new() { Kernel = [KernelRight.ManageNetwork] }, group: Group + "-manager");
            File.WriteAllText(Setting, "4194304"); // The default since Linux 6.18.
            Assert.AreEqual("8388608", service.Ask($"send-buffer {SendBuffer}"), "Without the setting of System");

            ServiceNetwork.LimitSendBuffers();
            TestContext.WriteLine($"{Setting}: {before.Trim()}, then {File.ReadAllText(Setting).Trim()}. {Default}: {standard}, then {File.ReadAllText(Default).Trim()}.");
            Assert.AreEqual(standard, File.ReadAllText(Default).Trim());
            Assert.AreEqual(standard, service.Ask($"send-buffer {None}"));
            Assert.AreEqual(standard, service.Ask($"send-buffer {SendBuffer}"));
            Assert.AreEqual("error " + NotPermitted, service.Ask($"send-buffer {SendBufferForce}"));

            Assert.AreEqual("8388608", manager.Ask($"send-buffer {SendBufferForce}"), "The service of the network");

            // System needs it for the messages that wait for the log service.
            (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError();
            using (own)
            using (other)
            using (FdLease lease = own.Borrow())
            using (var view = new Sockets.Socket(new Sockets.SafeSocketHandle(lease.RawFd, ownsHandle: false)))
            {
                UnixSocket.SetSendBufferSize(lease.Fd, 1 << 20).ThrowIfError();
                byte[] size = new byte[sizeof(int)];
                view.GetRawSocketOption(1, SendBuffer, size);
                Assert.AreEqual(2 << 20, BitConverter.ToInt32(size));
            }
        }
        finally
        {
            File.WriteAllText(Setting, before);
        }
    }

    [TestMethod]
    public void OptionThatLetsACloseWait_IsRefused()
    {
        foreach (NetworkRequest? network in new[] { null, new NetworkRequest(), new NetworkRequest { Listen = [80] } })
        {
            using Service service = Start(new() { Network = network });
            // Descriptor -1: the kernel answers EBADF to what passes the filter. It ignores the upper half of an int, and so must the filter.
            const long Rubbish = 0x7EADBEEF_00000000;
            foreach (long upper in new[] { 0, Rubbish })
            {
                Assert.AreEqual(NoOption, service.Ask($"call {LinuxSyscallId.SetSockOpt} -1 {upper | 1} {upper | 13} 0 0"), "SO_LINGER");
                Assert.AreEqual(NoOption, service.Ask($"call {LinuxSyscallId.SetSockOpt} -1 {upper | 6} {upper | 31} 0 0"), "TCP_ULP");
                Assert.AreEqual(BadDescriptor, service.Ask($"call {LinuxSyscallId.SetSockOpt} -1 {upper | 1} {upper | 9} 0 0"), "SO_KEEPALIVE");
                Assert.AreEqual(BadDescriptor, service.Ask($"call {LinuxSyscallId.SetSockOpt} -1 {upper | 6} {upper | 13} 0 0"), "TCP_CONGESTION");
            }

            // The other way to set an option.
            foreach (LinuxSyscallId ring in new[] { LinuxSyscallId.IoUringSetup, LinuxSyscallId.IoUringEnter, LinuxSyscallId.IoUringRegister }) Assert.AreEqual(NotPermitted, service.Ask($"call {ring} 0 0 0 0"));
        }
    }

    [TestMethod]
    public void ConnectionThatIsAborted_LeavesNoDescriptor()
    {
        // .NET sets a linger of 0 before such a close. For an answer that it does not know, it does not close the descriptor.
        using Service service = Start(new() { Network = new() });
        using var listener = new Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Assert.AreEqual("0", service.Ask($"abort-connections {((IPEndPoint)listener.LocalEndpoint).Port}"));
    }

    [TestMethod]
    public void OpenFilesOfSystem_AreNotTheOnesOfAService()
    {
        ProcessLimits.RaiseOpenFiles(65536);
        StringAssert.Matches(File.ReadAllText("/proc/self/limits"), new(@"Max open files +65536 +\d+ "));
        ProcessLimits.RaiseOpenFiles(1000); // Never lower.
        StringAssert.Matches(File.ReadAllText("/proc/self/limits"), new(@"Max open files +65536 +\d+ "));
        Assert.ThrowsExactly<LinuxException>(() => ProcessLimits.RaiseOpenFiles(int.MaxValue));

        using Service service = Start(new(), limits: new() { OpenFiles = 200 });
        StringAssert.Matches(service.Ask("read /proc/self/limits"), new(@"Max open files +200 +200 "));
    }

    // What no service can do, whatever its rights to the network are.
    private static void AssertRefusedForAll(Service service, bool listens = false)
    {
        // Every other family, and what is not TCP or UDP. EPERM comes from seccomp: a family that the kernel does not have would be EAFNOSUPPORT.
        for (int family = 0; family < 64; family++)
        {
            if (family is Unix or Inet or Inet6 or Netlink) continue;
            foreach (int type in new[] { Stream, Datagram, Raw, 5 }) Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {family} {type} 0"), $"family {family}");
        }

        foreach (int family in new[] { Inet, Inet6 })
        {
            foreach ((int type, int protocol) in new[] { (Raw, 1), (Raw, 6), (Raw, 255), (10 /* SOCK_PACKET */, 3), (Datagram, 1 /* ICMP */), (Datagram, 58), (Datagram, 136 /* UDP-Lite */), (Stream, 132 /* SCTP */), (5, 132), (Stream, 262 /* MPTCP */), (Stream, 256 /* SMC */), (Stream | 0x800, 262) })
                Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {family} {type} {protocol}"), $"type {type}, protocol {protocol}");
        }

        for (int protocol = 1; protocol < 23; protocol++) Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Socket} {Netlink} {Raw} {protocol}"), $"netlink {protocol}");
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.SocketPair} 30 {Datagram} 0 0"), "TIPC");
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.IoUringSetup} 8 0"));
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Unshare} {0x40000000}"));
        if (!listens) Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Listen} 4 1"));

        // Sockets of System: with an abstract name, and with a file even where the service can see it.
        string name = $"sandbox-{Guid.NewGuid():N}";
        foreach (Sockets.SocketType type in new[] { Sockets.SocketType.Stream, Sockets.SocketType.Seqpacket })
        {
            using var system = new Sockets.Socket(Sockets.AddressFamily.Unix, type, Sockets.ProtocolType.Unspecified);
            system.Bind(new Sockets.UnixDomainSocketEndPoint('\0' + name));
            system.Listen();
            string answer = service.Ask($"connect-unix {(type == Sockets.SocketType.Stream ? 1 : 5)} @{name}");
            Assert.IsTrue(answer is NotPermitted or "111" /* ECONNREFUSED: another namespace */, answer);
        }

        using var datagrams = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Dgram, Sockets.ProtocolType.Unspecified);
        datagrams.Bind(new Sockets.UnixDomainSocketEndPoint('\0' + name));
        Assert.IsTrue(service.Ask($"send-unix @{name}") is NotPermitted or "111");
    }

    [TestMethod]
    public void AbstractSocketOfSystem_IsRefusedOnTheSameNetwork()
    {
        using Service service = Start(new() { Network = new() });
        using var system = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
        system.Bind(new Sockets.UnixDomainSocketEndPoint("\0sandbox-same-network"));
        system.Listen();
        Assert.AreEqual(NotPermitted, service.Ask($"connect-unix {Stream} @sandbox-same-network"));
    }

    [TestMethod]
    public void SocketFileOfSystem_IsRefusedInTheStateDirectory()
    {
        using Service service = Start(new() { State = true, Network = new() });
        string path = $"{_state}/{Id}/system.sock";
        using var system = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
        system.Bind(new Sockets.UnixDomainSocketEndPoint(path));
        system.Listen();
        Shell($"chmod 666 {path}");
        Assert.AreEqual(Denied, service.Ask($"connect-unix {Stream} {path}"));
    }

    [TestMethod]
    public void EveryKernelRight_HasOneRow()
    {
        CollectionAssert.AreEqual(Enum.GetValues<KernelRight>(), KernelRights.All.Select(static row => row.Right).ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => KernelRights.Get((KernelRight)1000));
        foreach (KernelRight right in Enum.GetValues<KernelRight>())
        {
            (string Name, OwnedFd Descriptor)[] opened = KernelRights.OpenDescriptors([right]);
            foreach ((_, OwnedFd descriptor) in opened) descriptor.Dispose();
            // The kernel that runs these tests has no pairing file. That is no failure: the service starts without the descriptor.
            string? name = right switch { KernelRight.ReadKernelLog => "kernel-log", KernelRight.ReceiveCrashDumps => "coredump-socket", KernelRight.ManageDevices => "uevents", KernelRight.LoadModules => "kernel-command-line", _ => null };
            CollectionAssert.AreEqual(name is null ? [] : new[] { name }, opened.Select(static item => item.Name).ToArray());
        }
    }

    [TestMethod]
    public void CrashDumps_AreReceivedByEachInstanceInTurn()
    {
        ServiceRequests use = new() { Kernel = [KernelRight.ReceiveCrashDumps] };
        long memory;
        using (Service service = Start(new())) memory = long.Parse(service.Ask("available-memory"));

        using (Service service = Start(use))
        {
            using OwnedFd socket = KernelRights.OpenDescriptors(use.Kernel).Single().Descriptor;
            Assert.AreEqual("11" /* EAGAIN */, service.Ask("received-accept", socket));
            using Sockets.Socket first = Connect();
            Assert.AreEqual(Allowed, service.Ask("received-accept"));

            // Another crash, while the service starts again: it waits for the next instance.
            using Sockets.Socket second = Connect();
            using Service next = Start(use);
            using OwnedFd again = KernelRights.OpenDescriptors(use.Kernel).Single().Descriptor;
            Assert.AreEqual(Allowed, next.Ask("received-accept", again));

            // It sees all groups, to find the one of the process that crashed, and changes none.
            string own = $"{_cgroups}/{Group}";
            Assert.AreEqual(Shell($"stat -c %i {own}"), next.Ask($"inode {own}"));
            CollectionAssert.IsSubsetOf(new[] { Path.GetFileName(_cgroups) }, next.Ask("list /sys/fs/cgroup").Split(' '));
            Assert.AreNotEqual(Allowed, next.Ask($"open {own}/cgroup.kill {WriteOnly}"));
            Assert.AreNotEqual(Allowed, next.Ask($"open {own}/memory.max {WriteOnly}"));
            Assert.AreNotEqual(Allowed, next.Ask("mkdir /sys/fs/cgroup/new"));
            Assert.AreEqual(NotFound, next.Ask("open /sys/kernel 0"));
            Assert.AreEqual(memory, long.Parse(next.Ask("available-memory")), "The runtime still finds its own limit among all groups.");
        }

        Assert.AreEqual("700 0 0", Shell("stat -c '%a %u %g' /run/melody-crash"));

        static Sockets.Socket Connect()
        {
            var socket = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
            socket.Connect(new Sockets.UnixDomainSocketEndPoint(CoreDumpSocket.SocketPath));
            return socket;
        }
    }

    [TestMethod]
    public void ReportOfACrash_CanBeReadAfterTheEnd()
    {
        using (Service service = Start(new()))
        {
            // The kernel writes no file with a limit of 0, and a file of a service would only fill the disk.
            StringAssert.Matches(service.Ask("read /proc/self/limits"), new($"Max core file size +{CoreDumpFiles.MaxBytes} +{CoreDumpFiles.MaxBytes} "));
            Assert.AreNotEqual(Allowed, service.Ask($"open {CoreDumpFiles.Directory} 0"));
            Assert.AreEqual(".dotnet", service.Ask($"list {DotnetCrashFiles.ServiceFolder}"), ".NET prepares it at the start.");
            service.Send("throw the test");
            Assert.IsTrue(service.Process.WaitForExit(s_timeout));
            using OwnedFd folder = service.Process.TakeReportFolder()!;
            Assert.IsNull(service.Process.TakeReportFolder());
            using OwnedFd report = DotnetCrashFiles.Open(folder)!;
            StringAssert.Contains(File.ReadAllText($"/proc/self/fd/{report.DangerousGetRawFd()}"), "System.InvalidOperationException");
        }

        // The next process has a folder of its own, and can leave there whatever it wants.
        const string Reports = $"{DotnetCrashFiles.ServiceFolder}/.dotnet/crash-reports";
        using (Service service = Start(new()))
        {
            Assert.AreEqual("", service.Ask($"list {Reports}"));
            using OwnedFd folder = service.Process.TakeReportFolder()!;
            Assert.IsNull(DotnetCrashFiles.Open(folder));

            // It cannot make a link there. Nobody would follow one either.
            Assert.AreEqual(Denied, service.Ask($"link /etc/passwd {Reports}/a.crashreport.json"));
            string reports = $"/proc/self/fd/{folder.DangerousGetRawFd()}/.dotnet/crash-reports";
            File.CreateSymbolicLink($"{reports}/a.crashreport.json", "/etc/passwd");
            Assert.ThrowsExactly<LinuxException>(() => DotnetCrashFiles.Open(folder)?.Dispose());
            Assert.AreEqual(Allowed, service.Ask($"delete {Reports}/a.crashreport.json"));
            Assert.AreEqual(Allowed, service.Ask($"delete-directory {Reports}"));
            Assert.IsNull(DotnetCrashFiles.Open(folder));
            Directory.CreateSymbolicLink(reports, "/");
            Assert.ThrowsExactly<LinuxException>(() => DotnetCrashFiles.Open(folder)?.Dispose());
        }
    }

    [TestMethod]
    public void KernelCrashes_CanBeReadAndDeletedWithTheRight()
    {
        const string Directory = "/sys/fs/pstore";
        using (Service service = Start(new() { Kernel = [KernelRight.ReadKernelCrashes] })) Assert.AreEqual(NotFound, service.Ask($"open {Directory} 0"), "The service also starts without it.");

        // A panic would end the machine of the tests. The files of its log belong to root, and anybody could read them in a directory that is open.
        Shell($"mount -t tmpfs -o mode=750 tmpfs {Directory} && echo -n panic > {Directory}/dmesg-efi-1 && chmod 444 {Directory}/dmesg-efi-1");
        try
        {
            using (Service service = Start(new())) Assert.AreEqual(NotFound, service.Ask($"open {Directory} 0"));
            using (Service service = Start(new() { Kernel = [KernelRight.ReadKernelCrashes] }))
            {
                Assert.AreEqual($"770 0 {UserId}", Shell($"stat -c '%a %u %g' {Directory}"));
                Assert.AreEqual("dmesg-efi-1", service.Ask($"list {Directory}"));
                Assert.AreEqual("panic", service.Ask($"read {Directory}/dmesg-efi-1"));
                foreach (string request in new[] { $"open {Directory}/new {CreateFile}", $"mkdir {Directory}/new", $"link target {Directory}/new" }) Assert.AreEqual(Denied, service.Ask(request), request);
                Assert.AreEqual(Allowed, service.Ask($"delete {Directory}/dmesg-efi-1"));
                Assert.AreEqual("", Shell($"ls {Directory}"));
            }
        }
        finally { Shell($"umount {Directory}"); }
    }

    [TestMethod]
    public void Modules_AreLoadedOnlyWithTheRightAndTheSignature()
    {
        string module = Shell("find /lib/modules -name 'psmouse.ko*'");
        Shell($"mkdir -p {_state}/{Id} && (rmmod psmouse 2>/dev/null; gzip -dc {module} > {_state}/{Id}/original.ko && chown -R {UserId}:{UserId} {_state}/{Id} && chmod 700 {_state}/{Id})");
        using (Service service = Start(new() { State = true }))
        {
            Assert.AreEqual(NotPermitted, service.Ask($"load-file {_state}/{Id}/original.ko"));
            Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.InitModule} 0 0 0"));
            Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.DeleteModule} 0 0"));
        }

        // The package of the kernel has signed the content without the compression.
        Shell($"cd {_state}/{Id} && cp original.ko changed.ko && printf x | dd of=changed.ko bs=1 seek=4096 conv=notrunc 2>/dev/null && head -c $(($(stat -c %s original.ko) - 600)) original.ko > unsigned.ko && chown {UserId}:{UserId} *.ko");
        using (Service service = Start(new() { State = true, Kernel = [KernelRight.LoadModules] }))
        {
            Assert.AreEqual("129" /* EKEYREJECTED */, service.Ask($"load-file {_state}/{Id}/changed.ko"));
            Assert.AreEqual("129", service.Ask($"load-file {_state}/{Id}/unsigned.ko"));
            Assert.IsFalse(Directory.Exists("/sys/module/psmouse"));

            // From the image, with everything that it needs, as the service for devices does it.
            string report = service.Ask("load-module psmouse");
            TestContext.WriteLine(report);
            StringAssert.Contains(report, "psmouse.ko");
            Assert.IsFalse(report.Contains("False", StringComparison.Ordinal), report);
            Assert.IsTrue(Directory.Exists("/sys/module/psmouse"));
        }

        Shell("rmmod psmouse");
    }

    [TestMethod]
    public void Devices_AreManagedWithoutOpeningOne()
    {
        MakeDevice("/dev/melody-test", 0);
        try
        {
            using Service service = Start(new() { Kernel = [KernelRight.ManageDevices] });
            CollectionAssert.AreEqual(new[] { "/dev", "/dev/null", "/dev/urandom", "/dev/zero" }, service.Mounts("/dev"));
            Assert.AreEqual(Allowed, service.Ask("chown /dev/melody-test 97"));
            Assert.AreEqual(Allowed, service.Ask("chmod /dev/melody-test 640"));
            Assert.AreEqual("640 0 97", Shell("stat -c '%a %u %g' /dev/melody-test"));
            Assert.AreEqual(Allowed, service.Ask("mkdir /dev/melody-links"));
            Assert.AreEqual(Allowed, service.Ask("link ../melody-test /dev/melody-links/one"));
            Assert.AreEqual("../melody-test", Shell("readlink /dev/melody-links/one"));
            Assert.AreEqual(Allowed, service.Ask("delete /dev/melody-links/one"));
            Assert.AreEqual(Allowed, service.Ask("delete-directory /dev/melody-links"));

            // Its capabilities open no device: not one of the machine, and not one that it creates.
            foreach (string device in new[] { "/dev/melody-test", "/dev/kmsg", "/dev/console", "/dev/tty0" })
            {
                foreach (int access in new[] { 0, WriteOnly }) Assert.AreEqual(Denied, service.Ask($"open {device} {access}"), device);
            }

            Assert.AreEqual(Denied, service.Ask("make-device /dev/melody-new"));
            Assert.AreNotEqual(Allowed, service.Ask("make-device /tmp/new"), "It cannot create a device anywhere.");
            Assert.AreEqual(Denied, service.Ask($"open /dev/melody-new {CreateFile}"));
            Assert.AreEqual(Allowed, service.Ask($"open /dev/null {WriteOnly}"));

            // All of /sys can be read, and nothing changed.
            Assert.AreEqual(Allowed, service.Ask("open /sys/devices 0"));
            Assert.AreEqual(Shell("cat /sys/class/tty/tty0/dev"), service.Ask("read /sys/class/tty/tty0/dev").Trim());
            foreach (string file in new[] { "/sys/class/tty/tty0/uevent", "/sys/module/watchdog/parameters/stop_on_reboot" }) Assert.IsTrue(service.Ask($"open {file} {WriteOnly}") is Denied or ReadOnlyFiles, file);
            Assert.AreEqual((128L * 1024 * 1024).ToString(), service.Ask("read /sys/fs/cgroup/memory.max").Trim(), "Its own group is still where the runtime looks for it.");

            // The socket of System also works in the network of the service, which is an empty one.
            using OwnedFd socket = KernelRights.OpenDescriptors([KernelRight.ManageDevices]).Single().Descriptor;
            Shell("echo change > /sys/class/tty/tty1/uevent");
            Assert.AreEqual("change tty", service.Ask("received-events tty/tty1", socket));
        }
        finally { Shell("rm -rf /dev/melody-test /dev/melody-links /dev/melody-new"); }
    }

    [TestMethod]
    public void Disks_AreTheOnlyDevicesOfTheirClass()
    {
        MakeDevice("/dev/melody-disk", 6);
        MakeDevice("/dev/melody-other", 0);
        MakeDevice("/dev/input/melody-input", 97);
        try
        {
            using (Service service = Start(new() { Devices = [new() { Class = "disks", ReadWrite = true }] }))
            {
                Assert.AreEqual(Allowed, service.Ask("open /dev/melody-disk 2"));
                Assert.AreEqual(NoTerminal, service.Ask("ioctl /dev/melody-disk"));
                foreach (string device in new[] { "/dev/melody-other", "/dev/input/melody-input", "/dev/console" }) Assert.AreEqual(Denied, service.Ask($"open {device} 0"), device);
                MakeDevice("/dev/melody-later", 6);
                Assert.AreEqual(Allowed, service.Ask("open /dev/melody-later 2"));
                foreach (string request in new[] { "chmod /dev/melody-disk 666", "mkdir /dev/new", $"open /dev/new {CreateFile}", "delete /dev/melody-disk", "make-device /dev/new" }) Assert.AreNotEqual(Allowed, service.Ask(request), request);
                Assert.IsFalse(File.Exists("/dev/.keep"));
            }

            using (Service service = Start(new() { Devices = [new() { Class = "disks" }, new() { Class = "input", ReadWrite = true }] }))
            {
                Assert.AreEqual(Allowed, service.Ask("open /dev/melody-disk 0"));
                Assert.AreEqual(Denied, service.Ask($"open /dev/melody-disk {WriteOnly}"));
                Assert.AreEqual(Allowed, service.Ask($"open /dev/input/melody-input {WriteOnly}"));
            }

            // The rule for /dev is also one for /dev/input.
            Assert.ThrowsExactly<ArgumentException>(() => Start(new() { Devices = [new() { Class = "input" }, new() { Class = "disks", ReadWrite = true }] }));
            Assert.ThrowsExactly<ArgumentException>(() => Start(new() { Kernel = [KernelRight.ManageDevices], Devices = [new() { Class = "disks" }] }));
        }
        finally { Shell("rm -f /dev/melody-disk /dev/melody-other /dev/melody-later /dev/input/melody-input"); }
    }

    [TestMethod]
    public void Program_IsStartedOnlyWithTheRight()
    {
        using (Service service = Start(new())) Assert.AreEqual("not started: 2", service.Ask("run /sbin/mke2fs -V"));

        using (Service service = Start(new() { Programs = ["mke2fs"], State = true }))
        {
            StringAssert.StartsWith(service.Ask("run /sbin/mke2fs -V"), "0 mke2fs 1.");
            Assert.AreEqual("not started: 2", service.Ask("run /sbin/mkfs.fat"));
            Assert.AreEqual(NotFound, service.Ask("open /sbin/mkfs.fat 0"));
            Assert.AreNotEqual(Allowed, service.Ask($"open /sbin/mke2fs {WriteOnly}"));

            // It has the sandbox of the service.
            string file = $"{_state}/{Id}/disk";
            Shell($"truncate -s 16M {file} && chown {UserId}:{UserId} {file}");
            StringAssert.StartsWith(service.Ask($"run /sbin/mke2fs -q -t ext4 -F {file}"), "0");
            StringAssert.StartsWith(service.Ask("run /sbin/mke2fs -q -t ext4 -F /etc/passwd"), "1");
        }

        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, Assert.ThrowsExactly<LinuxException>(() => Start(new() { Programs = ["no-such-program"] })).Error);
        Assert.AreEqual(string.Empty, File.ReadAllText($"{_cgroups}/{Group}/cgroup.procs"), "No process is left of a start that failed.");
    }

    [TestMethod]
    public void KernelLog_CanOnlyBeRead()
    {
        using Service service = Start(new() { Kernel = [KernelRight.ReadKernelLog] });
        (string name, OwnedFd descriptor) = KernelRights.OpenDescriptors([KernelRight.ReadKernelLog]).Single();
        Assert.AreEqual("kernel-log", name);
        using (descriptor) Assert.AreEqual(Allowed, service.Ask("received-read", descriptor));
        Assert.AreEqual(BadDescriptor, service.Ask("received-write"));
        Assert.AreEqual(Denied, service.Ask($"received-reopen {WriteOnly}"));
        Assert.AreEqual(Denied, service.Ask("received-reopen 0"));
        Assert.AreEqual(NotFound, service.Ask("open /dev/kmsg 0"));
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Syslog} 3 0 0"));
    }

    [TestMethod]
    public void LogService_WritesItsErrorsToTheKernelLog()
    {
        string name = Guid.NewGuid().ToString("N");
        using (Service service = Start(new(), isLogService: true))
        {
            string[] links = service.Ask("links /proc/self/fd").Split('\n');
            foreach (string link in new[] { "0 /dev/null", "1 /dev/null", "2 /dev/kmsg" }) CollectionAssert.Contains(links, link);
            CollectionAssert.DoesNotContain(service.Ask("environment").Split('\n'), "MELODY_LOG_FD=4");
            Assert.AreEqual(Allowed, service.Ask($"print {name}: the disk is full."));
            // The kernel takes 1024 bytes at once, and .NET writes at most 256 characters.
            Assert.AreEqual(Allowed, service.Ask($"print {name}: {new string('x', 2000)}"));
            Assert.AreEqual(Allowed, service.Ask($"print {name}: {new string('é', 200)}"));
            Assert.AreEqual(Denied, service.Ask("open /proc/self/fd/2 0"));
            // The last words of the runtime.
            Assert.AreEqual(Allowed, service.Ask($"throw {name} has ended."));
            using FdLease lease = service.Process.PidFdHandle!.Borrow();
            Assert.AreEqual(6, PidFd.WaitForExit(lease.Fd, s_timeout).ThrowIfError()!.Value.Signal);
        }

        string[] lines = ReadKernelLog();
        CollectionAssert.Contains(lines, $"{name}: the disk is full.");
        CollectionAssert.Contains(lines, $"{name}: {new string('é', 200)}");
        int first = Array.FindIndex(lines, line => line.StartsWith($"{name}: x", StringComparison.Ordinal));
        Assert.AreEqual(2000, lines[first..].TakeWhile(static line => line.EndsWith("xx", StringComparison.Ordinal)).Sum(static line => line.Count(static c => c == 'x')));
        TestContext.WriteLine(string.Join('\n', lines[first..].SkipWhile(static line => line.EndsWith("xx", StringComparison.Ordinal))));
        string end = string.Concat(lines[first..]);
        StringAssert.Contains(end, "Unhandled exception. ");
        StringAssert.Contains(end, $"System.InvalidOperationException: {name} has ended.");
        StringAssert.Contains(end, "   at XenoAtom.Melody.Tests.");

        // Another service must not write there, also not in an image without a log service.
        foreach (bool hasLog in new[] { true, false })
        {
            using Service service = Start(new(), hasLog: hasLog);
            CollectionAssert.Contains(service.Ask("links /proc/self/fd").Split('\n'), "2 /dev/null");
            Assert.AreEqual(Allowed, service.Ask($"print {name}: from a stranger"));
        }
        CollectionAssert.DoesNotContain(ReadKernelLog(), $"{name}: from a stranger");

        static string[] ReadKernelLog()
        {
            var lines = new List<string>();
            using OwnedFd log = KernelLog.OpenReader();
            using FdPin pin = log.Pin();
            KernelLog.Read(pin.Fd, data =>
            {
                if (KernelRecord.TryParse(data, out KernelRecord record)) lines.Add(record.Text);
            });
            return [.. lines];
        }
    }

    [TestMethod]
    public void EarlyKernelLog_CanOnlyBeReadWithTheRight()
    {
        const string Directory = KernelLogCopyHeader.DirectoryPath;
        ServiceRequests use = new() { Kernel = [KernelRight.ReadKernelLog] };
        Shell($"rm -rf {Directory}");
        using (Service service = Start(use)) Assert.AreEqual(NotFound, service.Ask($"open {Directory} 0"), "The service also starts without it.");

        // As PID 1 creates it. The service is in the group of the files, and even an open mode gives it no right to write.
        Shell($"mkdir -p {Directory} && echo -n early > {Directory}/boot && echo -n secret > {Directory}/other && chown -R 0:{UserId} {Directory} && chmod 770 {Directory} && chmod 660 {Directory}/* && chown 0:0 {Directory}/other");
        try
        {
            using (Service service = Start(use))
            {
                Assert.AreEqual("boot other", service.Ask($"list {Directory}"));
                Assert.AreEqual("early", service.Ask($"read {Directory}/boot"));
                Assert.AreEqual(Denied, service.Ask($"open {Directory}/other 0"), "The group decides.");
                foreach (string path in new[] { $"{Directory}/boot {WriteOnly}", $"{Directory}/new {CreateFile}" }) Assert.IsTrue(service.Ask($"open {path}") is Denied or ReadOnlyFiles, path);
                Assert.IsTrue(service.Ask($"mkdir {Directory}/new") is Denied or ReadOnlyFiles);
                StringAssert.Matches(service.Ask("read /proc/self/mountinfo"), new($" {Directory} ro,nosuid,nodev,noexec"));
            }

            using (Service service = Start(new() { State = true, Kernel = [KernelRight.SetTime] }))
            {
                Assert.AreEqual(NotFound, service.Ask($"open {Directory} 0"));
                Assert.AreEqual(NotFound, service.Ask($"open {Directory}/boot 0"));
            }

            // A link in its place is not followed.
            Shell($"rm -rf {Directory} && ln -s /etc {Directory}");
            Assert.ThrowsExactly<LinuxException>(() => Start(use));
        }
        finally { Shell($"rm -rf {Directory}"); }
    }

    [TestMethod]
    public void NameServers_AreWrittenByOneServiceAndSeenByThoseWithANetwork()
    {
        const string Directory = ServiceNetwork.DirectoryPath, File = $"{Directory}/resolv.conf";
        const uint Manager = 905;
        ServiceRequests manages = new() { Kernel = [KernelRight.ManageNetwork], Network = new() };
        Shell($"rm -rf {Directory}");
        try
        {
            // A service that starts before the one that writes the file.
            using Service reader = Start(new() { Network = new() }, group: Group + "-reader");
            Assert.AreEqual("", reader.Ask($"list {Directory}"));
            Assert.AreEqual(NotFound, reader.Ask($"open {File} 0"));

            using (Service manager = Start(manages, userId: Manager))
            {
                Assert.AreEqual(Allowed, manager.Ask($"open {File} {CreateFile}"));
                Assert.AreEqual($"{Manager} 755", Shell($"stat -c '%u %a' {Directory}").Trim());
            }
            Shell($"echo -n 'nameserver 10.0.2.3' > {File}.new && chmod 644 {File}.new && mv {File}.new {File}");

            Assert.AreEqual("nameserver 10.0.2.3", reader.Ask($"read {File}"), "The new file is there without a restart.");
            foreach (string path in new[] { $"{File} {WriteOnly}", $"{Directory}/new {CreateFile}" }) Assert.IsTrue(reader.Ask($"open {path}") is Denied or ReadOnlyFiles, path);
            StringAssert.Matches(reader.Ask("read /proc/self/mountinfo"), new($" {Directory} ro,nosuid,nodev,noexec"));

            // The next process of the same service, and the owner stays when another service starts.
            using (Service next = Start(new() { Network = new() }, group: Group + "-next")) Assert.AreEqual("nameserver 10.0.2.3", next.Ask($"read {File}"));
            using (Service manager = Start(manages, userId: Manager)) Assert.AreEqual(Allowed, manager.Ask($"open {Directory}/other {CreateFile}"));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Start(manages, userId: Manager + 1), "Two services cannot manage the network.");

            using (Service service = Start(new() { State = true })) Assert.AreEqual(NotFound, service.Ask($"open {Directory} 0"));

            // A link in its place is not followed.
            Shell($"rm -rf {Directory} && ln -s /etc {Directory}");
            Assert.ThrowsExactly<LinuxException>(() => Start(manages, userId: Manager));
        }
        finally { Shell($"rm -rf {Directory}"); }
    }

    [TestMethod]
    public void Device_IsReadOrWrittenAsGranted()
    {
        MakeDevice("/dev/input/before", 97);
        try
        {
            using (Service service = Start(new()))
            {
                CollectionAssert.AreEqual(new[] { "/dev/null", "/dev/urandom", "/dev/zero" }, service.Mounts("/dev"));
                Assert.AreEqual(NotFound, service.Ask("open /dev/input/before 0"));
            }

            using (Service service = Start(new() { Devices = [new() { Class = "input" }] }))
            {
                CollectionAssert.AreEqual(new[] { "/dev/input", "/dev/null", "/dev/urandom", "/dev/zero" }, service.Mounts("/dev"));
                CollectionAssert.IsSubsetOf(new[] { "before" }, service.Ask("list /dev/input").Split(' '));
                Assert.AreEqual(Allowed, service.Ask("open /dev/input/before 0"));
                Assert.AreEqual(NoTerminal, service.Ask("ioctl /dev/input/before"), "The driver gets the call.");
                Assert.AreEqual(Denied, service.Ask($"open /dev/input/before {WriteOnly}"));
                Assert.AreEqual(NotPermitted, service.Ask($"ioctl /dev/input/before {Evdev.EviocGrab}"));

                // Plugged in later.
                MakeDevice("/dev/input/after", 97);
                Assert.AreEqual(Allowed, service.Ask("open /dev/input/after 0"));
                MakeDevice("/dev/input/other", 0);
                Assert.AreEqual(Denied, service.Ask("open /dev/input/other 0"), "The group decides.");

                Assert.AreNotEqual(Allowed, service.Ask("mkdir /dev/input/new"));
                Assert.AreNotEqual(Allowed, service.Ask($"open /dev/input/new {CreateFile}"));
                Assert.AreEqual(NotFound, service.Ask("open /dev/dri 0"));
            }

            using (Service service = Start(new() { Devices = [new() { Class = "input", ReadWrite = true }] }))
            {
                Assert.AreEqual(Allowed, service.Ask($"open /dev/input/before {WriteOnly}"));
                Assert.AreEqual(NoTerminal, service.Ask($"ioctl /dev/input/before {Evdev.EviocGrab}"));
                Assert.AreEqual(Denied, service.Ask("ioctl /dev/null"), "Only the classes that were granted.");
            }
        }
        finally { Shell("rm -f /dev/input/before /dev/input/after /dev/input/other"); }
    }

    [TestMethod]
    public void Gpu_OpensOnlyTheRenderNodes()
    {
        MakeDevice("/dev/dri/card7", 27);
        MakeDevice("/dev/dri/renderD135", 98);
        Shell("modprobe vgem");
        try
        {
            string gpu = Shell("readlink -f /sys/class/drm/renderD*/device");
            string[] forAll = ["/usr/share/vulkan/icd.d", "/sys/dev/char", $"{gpu}/uevent"], forDisplay = ["/sys/class/drm", "/sys/devices/virtual"];
            using (Service service = Start(new() { Devices = [new() { Class = "gpu", ReadWrite = true }] }))
            {
                Assert.AreEqual(Allowed, service.Ask("open /dev/dri/renderD135 2"));
                Assert.AreEqual(Denied, service.Ask("open /dev/dri/card7 0"));
                foreach (string path in forAll) Assert.AreEqual(Allowed, service.Ask($"open {path} 0"), path);
                foreach (string path in forDisplay) Assert.AreEqual(NotFound, service.Ask($"open {path} 0"), path);
                Assert.AreNotEqual(Allowed, service.Ask($"open {gpu}/uevent {WriteOnly}"));
            }

            using (Service service = Start(new() { Devices = [new() { Class = "display", ReadWrite = true }] }))
            {
                foreach (string path in forAll.Concat(forDisplay)) Assert.AreEqual(Allowed, service.Ask($"open {path} 0"), path);
                Assert.AreNotEqual(Allowed, service.Ask($"open {gpu}/uevent {WriteOnly}"));
            }

            using (Service service = Start(new() { Devices = [new() { Class = "gpu", ReadWrite = true }, new() { Class = "display", ReadWrite = true }] }))
            {
                foreach (string device in new[] { "/dev/dri/renderD135", "/dev/dri/card7" }) Assert.AreEqual(Allowed, service.Ask($"open {device} 2"));
            }

            // A card that is opened to read also draws and shows pictures.
            Assert.ThrowsExactly<ArgumentException>(() => Start(new() { Devices = [new() { Class = "gpu" }] }));
            Assert.ThrowsExactly<ArgumentException>(() => Start(new() { Devices = [new() { Class = "gpu", ReadWrite = true }, new() { Class = "display" }] }));
        }
        finally { Shell("rm -f /dev/dri/card7 /dev/dri/renderD135 && rmmod vgem"); }
    }

    [TestMethod]
    public void KeyboardThatIsConnectedAgain_AppearsInARunningService()
    {
        if (!Directory.Exists("/sys/bus/serio/devices/serio0")) Assert.Inconclusive("Needs a PS/2 keyboard, which an Arm machine does not have.");
        const string Connect = "echo -n atkbd > /sys/bus/serio/devices/serio0/drvctl", Remove = "echo -n none > /sys/bus/serio/devices/serio0/drvctl";
        Shell("rm -rf /dev/input && modprobe evdev");
        try
        {
            // The reason for the file in DeviceClass.OpenDirectory: the directory of the kernel goes with its last device.
            Assert.AreEqual("event0", Shell("ls -A /dev/input"));
            Shell(Remove);
            Assert.IsFalse(Directory.Exists("/dev/input"));
            Shell(Connect);

            using Service service = Start(new() { Devices = [new() { Class = "input" }] });
            foreach (string keyboard in Directory.GetFiles("/dev/input", "event*")) Shell($"chown 0:97 {keyboard} && chmod 660 {keyboard}");
            StringAssert.Contains(service.Ask("list /dev/input"), "event");
            Shell(Remove);
            Assert.AreEqual(".keep", service.Ask("list /dev/input"));
            Shell(Connect);
            string again = Directory.GetFiles("/dev/input", "event*").Single();
            Assert.AreEqual(Denied, service.Ask($"open {again} 0"), "System has not given it to the group yet.");
            Shell($"chown 0:97 {again} && chmod 660 {again}");
            Assert.AreEqual(Allowed, service.Ask($"open {again} 0"));

            // The driver itself does not ask how the keyboard was opened.
            const uint SetKeyCode = 0x40084504; // EVIOCSKEYCODE, for all who use the keyboard
            foreach (uint change in new[] { Evdev.EviocGrab, SetKeyCode }) Assert.AreEqual(NotPermitted, service.Ask($"ioctl {again} {change}"), $"{change:x}");
            foreach (uint question in new[] { Evdev.EviocGId, Evdev.EviocGBit(0, 8) }) Assert.AreEqual(Allowed, service.Ask($"ioctl {again} {question}"), $"{question:x}");
        }
        finally { Shell("rmmod evdev"); }
    }

    [TestMethod]
    public void UnknownDevice_IsRefused() =>
        Assert.ThrowsExactly<ArgumentException>(() => Start(new() { Devices = [new() { Class = "disk" }] }));

    [TestMethod]
    public void Service_RunsInItsGroupWithItsLimits()
    {
        using Service service = Start(new(), limits: new() { MemoryMiB = 100, Processes = 40, CpuPercent = 150, OpenFiles = 200 });
        string group = $"{_cgroups}/{Group}";
        Assert.AreEqual(group, service.Process.CgroupPath);
        Assert.AreEqual(service.Process.Pid.ToString(), File.ReadAllText($"{group}/cgroup.procs").Trim());
        Assert.AreEqual((100L * 1024 * 1024).ToString(), File.ReadAllText($"{group}/memory.max").Trim());
        Assert.AreEqual("40", File.ReadAllText($"{group}/pids.max").Trim());
        Assert.AreEqual("150000 100000", File.ReadAllText($"{group}/cpu.max").Trim());
        StringAssert.Matches(service.Ask("read /proc/self/limits"), new(@"Max open files +200 +200 "));
        Assert.AreEqual((100L * 1024 * 1024).ToString(), service.Ask("read /sys/fs/cgroup/memory.max").Trim(), "The runtime reads its limits here.");
        Assert.AreNotEqual(Allowed, service.Ask($"open /sys/fs/cgroup/memory.max {WriteOnly}"));
        Assert.AreNotEqual(Allowed, service.Ask("mkdir /sys/fs/cgroup/new"));
    }

    [TestMethod]
    public void ServiceStarts_WhenSystemHasMoreOpenFilesThanTheServiceMayHave()
    {
        const int Limit = 100;
        OwnedFd[] open = [.. Enumerable.Range(0, 4 * Limit).Select(static _ => MemFd.Create("open"u8).ThrowIfError())];
        try
        {
            using Service service = Start(new(), limits: new() { MemoryMiB = 128, OpenFiles = Limit });
            StringAssert.Matches(service.Ask("read /proc/self/limits"), new($@"Max open files +{Limit} +{Limit} "));
        }
        finally { foreach (OwnedFd file in open) file.Dispose(); }
    }

    [TestMethod]
    public void MemoryThatOutlivesTheProcess_CountsForTheNextOne()
    {
        // As a service that gives System a file to keep and starts again: with a new group each time, it would have more than its limit.
        const int Size = 40;
        using OwnedFd kept = MemFd.Create("kept"u8).ThrowIfError();
        using (Service service = Start(new()))
        {
            Assert.AreEqual(Allowed, service.Ask($"received-fill {Size}", kept));
            Assert.IsGreaterThanOrEqualTo(Size, GetShared());
            service.Process.KillGroup();
            Assert.IsTrue(service.Process.WaitForExit(s_timeout));
        }
        Assert.IsGreaterThanOrEqualTo(Size, GetShared(), "Between two processes.");
        using (Start(new())) Assert.IsGreaterThanOrEqualTo(Size, GetShared());
        using (Start(new())) Assert.IsGreaterThanOrEqualTo(Size, GetShared());

        // In MiB.
        long GetShared() => long.Parse(File.ReadLines($"{_cgroups}/{Group}/memory.stat").Single(static line => line.StartsWith("shmem ", StringComparison.Ordinal))["shmem ".Length..]) >> 20;
    }

    [TestMethod]
    public void ProcessThatUsesTooMuchMemory_IsToldFromOthers()
    {
        // The group stays, and with it the count of its kernel. Only the end of this process matters.
        using (Service service = Start(new()))
        {
            service.Send("fill 200");
            Assert.IsTrue(service.Process.WaitForExit(s_timeout));
            Assert.IsTrue(service.Process.HasUsedAllMemory());
        }
        using (Service service = Start(new()))
        {
            service.Process.KillGroup();
            Assert.IsTrue(service.Process.WaitForExit(s_timeout));
            Assert.IsFalse(service.Process.HasUsedAllMemory());
        }
    }

    [TestMethod]
    public void NextStart_EndsThePreviousInstance()
    {
        using Service previous = Start(new());
        using Service next = Start(new());
        Assert.IsTrue(previous.Process.TryPollExit(out ProcessExitStatus status));
        Assert.AreEqual(9, status.Signal);
        Assert.AreEqual(next.Process.Pid.ToString(), File.ReadAllText($"{_cgroups}/{Group}/cgroup.procs").Trim());

        next.Process.StopAndReap(TimeSpan.Zero);
        Assert.IsFalse(Directory.Exists($"{_cgroups}/{Group}"));
    }

    [TestMethod]
    public void ServiceThatOutlivesSystem_HasAGroupOfItsOwn()
    {
        Service service = Start(new(), group: Id + "-12", outlivesParent: true);
        string group = $"{_supervisor.LastCgroups.RootPath}/{Id}-12";
        Assert.AreEqual(group, service.Process.CgroupPath);
        using OwnedFd observer = PidFd.Open(service.Process.Pid).ThrowIfError();
        using FdLease lease = observer.Borrow();

        // System ends: the service sees the end of its connection, and nothing else ends it.
        service.Process.Dispose();
        Assert.AreEqual(Allowed, service.Ask("bind 1 1 -1"));
        service.Dispose();
        Assert.AreEqual(0, PidFd.WaitForExit(lease.Fd, s_timeout).ThrowIfError()!.Value.ExitCode);

        using Service other = Start(new());
        using OwnedFd second = PidFd.Open(other.Process.Pid).ThrowIfError();
        using FdLease secondLease = second.Borrow();
        other.Process.Dispose();
        Assert.AreEqual(9, PidFd.WaitForExit(secondLease.Fd, s_timeout).ThrowIfError()!.Value.Signal);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/")]
    [DataRow("system/")]
    [DataRow("/test.probe")]
    [DataRow("system/../other")]
    [DataRow("../other")]
    [DataRow("system/..")]
    [DataRow("a/b/c")]
    public void WrongNameOfAGroup_IsRefused(string group)
    {
        Assert.ThrowsExactly<ArgumentException>(() => new CgroupManager(_cgroups).CreateAndConfigureCgroup(group, new(1, 1, 1, 1), out _));
        Assert.ThrowsExactly<ArgumentException>(() => Start(new(), group: group));
        Assert.IsFalse(Directory.Exists(_cgroups));
    }

    [TestMethod]
    public void Service_SeesOnlyItsFiles()
    {
        File.WriteAllText("/tmp/of-the-machine", "");
        using Service service = Start(new());
        const string folder = $"/melody/services/{Id}";
        // Everything that is mounted. The directories above are empty, and cannot be listed either.
        string[] mounts = service.Mounts("/");
        TestContext.WriteLine(string.Join(' ', mounts));
        CollectionAssert.IsSubsetOf(mounts, (string[])["/", folder, "/usr/dotnet", MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, "/tmp", DotnetCrashFiles.ServiceFolder, .. ComponentLaunchSpec.RuntimeDependencies]);
        CollectionAssert.IsSubsetOf(new[] { folder, "/usr/dotnet", "/tmp", DotnetCrashFiles.ServiceFolder, "/proc" }, mounts);
        foreach (string directory in new[] { "/", "/dev", "/sys" }) Assert.AreEqual(Denied, service.Ask($"open {directory} 0"), directory);
        Assert.AreEqual("", service.Ask("list /tmp"));
        foreach (string path in new[] { "/melody/bin", "/mnt", AppContext.BaseDirectory }) Assert.AreEqual(NotFound, service.Ask($"open {path} 0"), path);
        Assert.AreEqual(Denied, service.Ask("open /melody/services 0"));
        Assert.AreEqual(NotFound, service.Ask($"open {_state} 0"), "Without the right there is no state directory.");
        Assert.IsFalse(Directory.Exists($"{_state}/{Id}"));

        // Its folder and .NET cannot be changed.
        Assert.AreEqual(Allowed, service.Ask($"open {folder}/XenoAtom.Melody.dll 0"));
        foreach (string directory in new[] { folder, "/usr/dotnet", "/etc", "/lib" })
        {
            Assert.AreNotEqual(Allowed, service.Ask($"open {directory}/new {CreateFile}"), directory);
            Assert.AreNotEqual(Allowed, service.Ask($"mkdir {directory}/new"), directory);
        }

        Assert.AreNotEqual(Allowed, service.Ask($"open {folder}/XenoAtom.Melody.dll {WriteOnly}"));
        Assert.AreNotEqual(Allowed, service.Ask($"open /usr/dotnet/dotnet {WriteOnly}"));

        // Its /tmp can be written, but not executed, and has a size.
        Assert.AreEqual(Allowed, service.Ask($"open /tmp/own {CreateFile}"));
        Assert.IsFalse(File.Exists("/tmp/own"));
        Assert.AreEqual(Denied, service.Ask("execute /tmp/program"));
        StringAssert.Matches(service.Ask("read /proc/self/mountinfo"), new(@" /tmp rw,nosuid,nodev,noexec.*[ ,]size=65536k,mode=700,uid=900,gid=900"));

        // Only its own process, and nothing of the kernel.
        Assert.AreEqual(service.Process.Pid.ToString(), string.Join(' ', service.Ask("list /proc").Split(' ').Where(static name => char.IsDigit(name[0]))));
        Assert.AreEqual(NotFound, service.Ask("open /proc/sys 0"));
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Mount} 0 0 0 0 0"));
        File.Delete("/tmp/of-the-machine");
    }

    [TestMethod]
    [DataRow("../XenoAtom.Melody.Tests.dll")]
    [DataRow("/usr/dotnet/other.dll")]
    [DataRow("program")]
    [DataRow("")]
    public void WrongEntry_IsRefused(string entry) => Assert.ThrowsExactly<ArgumentException>(() => Start(new(), entry: entry));

    [TestMethod]
    [DataRow("/")]
    [DataRow("/mnt")]
    [DataRow("/mnt/os")]
    [DataRow("/mnt/os/")]
    [DataRow("/usr/..")]
    [DataRow("tests")]
    [DataRow("")]
    public void WrongFolder_IsRefused(string folder) => Assert.ThrowsExactly<ArgumentException>(() => Start(new(), folder: folder));

    [TestMethod]
    public void FolderBehindALink_IsRefused()
    {
        string link = $"/link-{Guid.NewGuid():N}";
        Directory.CreateSymbolicLink(link, AppContext.BaseDirectory);
        try
        {
            Assert.AreEqual(LinuxError.TooManySymbolicLinks, Assert.ThrowsExactly<LinuxException>(() => Start(new(), folder: link)).Error);
        }
        finally { Directory.Delete(link); }
    }

    [TestMethod]
    public void State_StaysAndBelongsToTheService()
    {
        using (Service service = Start(new() { State = true }))
        {
            CollectionAssert.AreEqual(new[] { $"{_state}/{Id}" }, service.Mounts(_state));
            Assert.AreEqual(Allowed, service.Ask($"open {_state}/{Id}/kept {CreateFile}"));
            Assert.AreEqual(Denied, service.Ask($"execute {_state}/{Id}/program"));
            Assert.AreNotEqual(Allowed, service.Ask($"mkdir {_state}/test.other"));
        }

        Assert.AreEqual("700 900 900", Shell($"stat -c '%a %u %g' {_state}/{Id}"));
        Directory.CreateDirectory($"{_state}/test.other");
        Shell($"chmod 755 {_state}/{Id}");
        using Service next = Start(new() { State = true });
        Assert.AreEqual("kept program", next.Ask($"list {_state}/{Id}"));
        Assert.AreEqual(NotFound, next.Ask($"open {_state}/test.other 0"), "Another state directory is not visible.");
        Assert.AreEqual("700 900 900", Shell($"stat -c '%a %u %g' {_state}/{Id}"));
    }

    [TestMethod]
    public void StateOfAnotherService_IsNotGivenAway()
    {
        Directory.CreateDirectory($"{_state}/{Id}");
        Shell($"chown 901:901 {_state}/{Id} && chmod 700 {_state}/{Id}");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Start(new() { State = true }));
        Assert.AreEqual("700 901 901", Shell($"stat -c '%a %u %g' {_state}/{Id}"));

        // A link to it, and a link instead of the root of all.
        Shell($"mv {_state}/{Id} {_state}/test.other && ln -s test.other {_state}/{Id}");
        Assert.ThrowsExactly<LinuxException>(() => Start(new() { State = true }));
        Shell($"rm {_state}/{Id} && ln -s /etc {_state}/{Id}");
        Assert.ThrowsExactly<LinuxException>(() => Start(new() { State = true }));
        Assert.AreEqual("0 0", Shell("stat -c '%u %g' /etc"));
        Shell($"rm {_state}/{Id} && touch {_state}/{Id}");
        Assert.ThrowsExactly<LinuxException>(() => Start(new() { State = true }));
        Shell($"mv {_state} {_state}-real && ln -s {_state}-real {_state}");
        Assert.ThrowsExactly<LinuxException>(() => Start(new() { State = true }));
        Assert.AreEqual("700 901 901", Shell($"stat -c '%a %u %g' {_state}-real/test.other"));
        Shell($"rm {_state} && mv {_state}-real {_state}");

        // A directory that anyone can change could be replaced at any time.
        Shell($"rm {_state}/{Id} && chmod 777 {_state}");
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => Start(new() { State = true }));
    }

    [TestMethod]
    public void ProviderThatIsKilled_EndsItsConnections()
    {
        using Service service = Start(new());
        (OwnedFd client, OwnedFd provider) = UnixSocket.SocketPair().ThrowIfError();
        (OwnedFd waitingClient, OwnedFd waitingProvider) = UnixSocket.SocketPair().ThrowIfError();
        using (client)
        using (waitingClient)
        {
            // The provider has the first connection. The second one is still in its socket when it ends.
            using (provider) Assert.AreEqual("", service.Ask("list /tmp", provider));
            Assert.AreEqual("0", service.Ask("hang"));
            using (waitingProvider) service.Send("list /tmp", waitingProvider);
            service.ControlOfService.Dispose(); // System has no copy either.
            Assert.IsFalse(HasEnded(client, TimeSpan.Zero));
            Assert.IsFalse(HasEnded(waitingClient, TimeSpan.Zero));

            service.Process.KillGroup();

            Assert.IsTrue(HasEnded(client, s_timeout));
            Assert.IsTrue(HasEnded(waitingClient, s_timeout));
        }

        static bool HasEnded(OwnedFd socket, TimeSpan timeout)
        {
            using FdLease lease = socket.Borrow();
            Span<PollFd> descriptors = [new PollFd(lease.Fd, PollEvents.None)];
            return Poll.Wait(descriptors, timeout).ThrowIfError() == 1 && (descriptors[0].ReturnedEvents & PollEvents.HangUp) != 0;
        }
    }

    [TestMethod]
    public void Abort_EndsAProcessThatHangs()
    {
        using Service service = Start(new());
        Assert.AreEqual("0", service.Ask("hang"));
        Thread.Sleep(100);
        long start = Stopwatch.GetTimestamp();
        service.Process.Abort();
        Assert.IsLessThan(TimeSpan.FromMilliseconds(200), Stopwatch.GetElapsedTime(start), "It returns at once.");
        service.Process.Abort(); // Does nothing.
        Thread.Sleep(250);
        Assert.IsFalse(service.Process.TryPollExit(out _), "The runtime catches the first signal, and the process goes on.");

        using FdLease lease = service.Process.PidFdHandle!.Borrow();
        Assert.AreEqual(6, PidFd.WaitForExit(lease.Fd, s_timeout).ThrowIfError()!.Value.Signal);
        TestContext.WriteLine($"The process ended after {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms.");
    }

    [TestMethod]
    public void Abort_OfAProcessThatEnds_IsQuiet()
    {
        // Between the two signals.
        using (Service service = Start(new()))
        {
            service.Process.Abort();
            service.Process.StopAndReap(TimeSpan.Zero);
            service.Process.Dispose();
        }

        // Before the first one, with and without the handle.
        using (Service service = Start(new()))
        {
            service.Process.StopAndReap(TimeSpan.Zero);
            service.Process.Abort();
        }

        using (Service service = Start(new()))
        {
            service.Process.Dispose();
            service.Process.Abort();
        }

        using (Service service = Start(new())) service.Process.Abort();
        Thread.Sleep(SupervisedProcess.AbortInterval + TimeSpan.FromMilliseconds(200));
        GC.Collect();
        GC.WaitForPendingFinalizers(); // An exception in the second part would be reported here.
    }

    [TestMethod]
    public void Start_IsMeasured()
    {
        foreach ((string name, ServiceRequests use) in new (string, ServiceRequests)[]
        {
            ("no rights", new()),
            ("every right", new() { State = true, Network = new() { Listen = [80] }, Kernel = Enum.GetValues<KernelRight>(), Programs = ["mke2fs", "mkfs.fat"], Devices = [new() { Class = "input" }, new() { Class = "gpu", ReadWrite = true }] }),
        })
        {
            var first = new List<double>();
            var again = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                long start = Stopwatch.GetTimestamp();
                using Service service = Start(use);
                first.Add(service.StartTime.TotalMilliseconds);
                Assert.AreEqual("", service.Ask("list /tmp"));
                using Service next = Start(use); // Ends the previous instance first.
                again.Add(next.StartTime.TotalMilliseconds);
                Assert.AreEqual("", next.Ask("list /tmp"));
                next.Process.StopAndReap(TimeSpan.Zero);
            }

            TestContext.WriteLine($"StartService with {name}: {Describe(first)}, and {Describe(again)} when the previous instance still runs.");
        }

        static string Describe(List<double> times)
        {
            times.Sort();
            return $"{times[times.Count / 2]:0.0} ms ({times[0]:0.0} to {times[^1]:0.0} ms)";
        }
    }

    private Service Start(ServiceRequests use, uint userId = UserId, string? folder = null, string? entry = null, string group = Group, bool outlivesParent = false, Dictionary<string, string>? environment = null, ResourceLimits? limits = null, bool hasLog = true, bool isLogService = false, DevelopmentLaunch? development = null)
    {
        // The rights of the image, computed as System does it.
        entry ??= "XenoAtom.Melody.Tests.dll";
        var manifest = new ServiceManifest { Id = Id, Version = "1.0.0", Entry = entry, Start = ServiceStart.Demand, Use = use };
        var rule = new ServiceRule
        {
            Id = Id, Uid = (int)userId, Network = use.Network is not null, ListenPorts = use.Network?.Listen ?? [], KernelRights = use.Kernel, Programs = use.Programs,
            Devices = [.. use.Devices.Select(static device => device.ReadWrite ? $"{device.Class}{ServiceRule.AccessSeparator}{ServiceRule.WriteAccess}" : device.Class)],
            Limits = limits ?? new() { MemoryMiB = 128 },
        };
        BootPlan plan = BootPlanBuilder.Build(new ImageDeclaration { Grants = [new() { Id = "a.other", Uid = 950 }], Targets = [new("main", ["a.other"]) { IsDefault = true }] },
            [new() { Path = "services/a.other", Manifest = manifest with { Id = "a.other", Entry = "other.dll", Use = new() } }]).Plan!;
        ServiceRights rights = ServiceRights.Compute(plan, manifest, rule);

        (OwnedFd control, OwnedFd controlOfService) = UnixSocket.SocketPair().ThrowIfError();
        (OwnedFd log, OwnedFd logOfService) = UnixSocket.SocketPair().ThrowIfError();
        try
        {
            long start = Stopwatch.GetTimestamp();
            SupervisedProcess process = _supervisor.StartService(new()
            {
                Id = Id, Folder = folder ?? AppContext.BaseDirectory.TrimEnd('/'), Entry = entry, Rights = rights, Control = controlOfService, Log = hasLog && !isLogService ? logOfService : null,
                WritesErrorsToKernelLog = isLogService, Group = group, Environment = environment ?? [], OutlivesParent = outlivesParent, Development = development,
            });
            return new Service(process, control, controlOfService, log, logOfService, Stopwatch.GetElapsedTime(start));
        }
        catch
        {
            foreach (OwnedFd descriptor in new[] { control, controlOfService, log, logOfService }) descriptor.Dispose();
            throw;
        }
    }

    // As the kernel and System create it. The device is /dev/null.
    private static void MakeDevice(string path, int group) => Shell($"mkdir -p {Path.GetDirectoryName(path)} && mknod {path} c 1 3 && chown 0:{group} {path} && chmod 660 {path}");

    private static string Shell(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, command);
        return output.Trim();
    }

    /// <summary>A probe in the sandbox, and the ends of its sockets.</summary>
    private sealed class Service(SupervisedProcess process, OwnedFd control, OwnedFd controlOfService, OwnedFd log, OwnedFd logOfService, TimeSpan startTime) : IDisposable
    {
        internal SupervisedProcess Process { get; } = process;

        internal TimeSpan StartTime { get; } = startTime;

        // Kept open, so that the tests can compare them.
        internal OwnedFd ControlOfService { get; } = controlOfService;

        internal OwnedFd LogOfService { get; } = logOfService;

        internal void Send(string request, OwnedFd? descriptor = null)
        {
            using FdLease lease = control.Borrow();
            using FdPin? pin = descriptor?.Pin();
            UnixSocket.SendMsg(lease.Fd, Encoding.UTF8.GetBytes(request), pin is null ? [] : [pin.Fd]).ThrowIfError(request);
        }

        internal string Ask(string request, OwnedFd? descriptor = null)
        {
            Send(request, descriptor);
            using FdLease lease = control.Borrow();
            if (Poll.Wait([new PollFd(lease.Fd, PollEvents.In)], s_timeout).ThrowIfError(request) == 0)
                Assert.Fail($"No answer to '{request}'. {(Process.TryPollExit(out ProcessExitStatus status) ? $"The process ended: exit code {status.ExitCode}, signal {status.Signal}." : "The process runs.")}");
            using UnixRecvResult answer = UnixSocket.RecvMsg(lease.Fd, _buffer, maxFds: 0, MsgFlags.None).ThrowIfError(request);
            return Encoding.UTF8.GetString(_buffer, 0, answer.BytesReceived);
        }

        // The paths that are mounted in the view of the service, beneath a directory.
        internal string[] Mounts(string directory) => [.. Ask("read /proc/self/mountinfo").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Split(' ')[4]).Where(path => path.StartsWith(directory, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

        private readonly byte[] _buffer = new byte[64 * 1024];

        public void Dispose()
        {
            Process.Dispose();
            foreach (OwnedFd descriptor in new[] { control, ControlOfService, log, LogOfService }) descriptor.Dispose();
        }
    }
}
