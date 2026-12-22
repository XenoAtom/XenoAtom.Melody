using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;

namespace XenoAtom.Linux.Tests;

/// <summary>
/// Enforces Landlock rulesets on the running kernel. Each test needs a minimum ABI version and is skipped on an older kernel.
/// </summary>
[TestClass]
public sealed class LandlockIntegrationTests
{
    [TestMethod]
    public void ResolveUnix_RefusesOnlyTheSocketsCreatedOutsideOfTheDomain()
    {
        RequireAbi(9);
        string directory = Directory.CreateTempSubdirectory("melody-landlock-").FullName;
        try
        {
            string outsidePath = Path.Combine(directory, "outside.sock");
            using OwnedFd outside = Listen(outsidePath);
            Assert.AreEqual(LinuxError.None, Connect(outsidePath));

            RunOnRestrictedThread(new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ResolveUnix }, 9, LandlockRestrictSelfFlags.None, () =>
            {
                Assert.AreEqual(LinuxError.PermissionDenied, Connect(outsidePath));
                string insidePath = Path.Combine(directory, "inside.sock");
                using OwnedFd inside = Listen(insidePath);
                Assert.AreEqual(LinuxError.None, Connect(insidePath));
            });

            // The restriction ended with its thread
            Assert.AreEqual(LinuxError.None, Connect(outsidePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void UdpRights_RefuseToBindConnectAndSendExceptToTheGrantedPort()
    {
        RequireAbi(10);
        using var receiver = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ushort grantedPort = (ushort)((IPEndPoint)receiver.LocalEndPoint!).Port;
        EndPoint refused = other.LocalEndPoint!;

        RunOnRestrictedThread(
            new LandlockRulesetAttr { HandledAccessNet = LandlockAccessNet.BindUdp | LandlockAccessNet.ConnectSendUdp },
            10,
            LandlockRestrictSelfFlags.None,
            () =>
            {
                AssertAccessDenied(socket => socket.Bind(new IPEndPoint(IPAddress.Loopback, grantedPort)));
                AssertAccessDenied(socket => socket.Connect(refused));
                AssertAccessDenied(socket => socket.SendTo([1], refused));
                using var sender = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, ProtocolType.Udp);
                Assert.AreEqual(1, sender.SendTo([1], receiver.LocalEndPoint!));
            },
            ruleset =>
            {
                Landlock.AddNetPortRule(ruleset, grantedPort, LandlockAccessNet.ConnectSendUdp).ThrowIfError();
                // Lets the socket that sends get an ephemeral port
                Landlock.AddNetPortRule(ruleset, 0, LandlockAccessNet.BindUdp).ThrowIfError();
            });

        static void AssertAccessDenied(Action<Socket> action)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, ProtocolType.Udp);
            var exception = Assert.ThrowsExactly<SocketException>(() => action(socket));
            Assert.AreEqual(SocketError.AccessDenied, exception.SocketErrorCode);
        }
    }

    [TestMethod]
    public void QuietRule_IsAcceptedWithoutAnyRightAndStillRefusesTheAccess()
    {
        RequireAbi(10);
        using OwnedFd root = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8,
            OpenHow.Create(OpenFlags.Path | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError();
        RunOnRestrictedThread(
            new LandlockRulesetAttr
            {
                HandledAccessFs = LandlockAccessFs.ReadDir,
                HandledAccessNet = LandlockAccessNet.ConnectTcp,
                Scoped = LandlockScope.Signal,
                QuietAccessFs = LandlockAccessFs.ReadDir,
                QuietAccessNet = LandlockAccessNet.ConnectTcp,
                QuietScoped = LandlockScope.Signal,
            },
            10,
            LandlockRestrictSelfFlags.None,
            () => Assert.AreEqual(LinuxError.PermissionDenied, LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8,
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).Error),
            ruleset =>
            {
                using FdLease rootLease = root.Borrow();
                // Without the flag, a rule that allows nothing is an error
                Assert.AreNotEqual(LinuxError.None, Landlock.AddPathBeneathRule(ruleset, rootLease.Fd, LandlockAccessFs.None).Error);
                Landlock.AddPathBeneathRule(ruleset, rootLease.Fd, LandlockAccessFs.None, LandlockAddRuleFlags.Quiet).ThrowIfError();
                Landlock.AddNetPortRule(ruleset, 80, LandlockAccessNet.None, LandlockAddRuleFlags.Quiet).ThrowIfError();
            });
    }

    [TestMethod]
    [DataRow(7, LandlockRestrictSelfFlags.LogSameExecOff | LandlockRestrictSelfFlags.LogNewExecOn | LandlockRestrictSelfFlags.LogSubdomainsOff)]
    [DataRow(11, LandlockRestrictSelfFlags.NoNewPrivs)]
    public void RestrictSelf_AcceptsTheFlagsOfItsAbi(int abi, LandlockRestrictSelfFlags flags)
    {
        RequireAbi(abi);
        RunOnRestrictedThread(new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ReadDir }, abi, flags, () =>
        {
            Assert.IsTrue(LinuxProcess.GetNoNewPrivs().ThrowIfError());
            Assert.AreEqual(LinuxError.PermissionDenied, LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8,
                OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).Error);
        });
    }

    [TestMethod]
    public void RestrictSelf_ThreadSyncAppliesToEveryThread()
    {
        RequireAbi(8);
        // Without a ruleset, only the log configuration changes: a domain would restrict the whole test process until its end
        RunOnThread(() =>
        {
            LinuxProcess.SetNoNewPrivs().ThrowIfError();
            Landlock.RestrictSelf(BorrowedFd.Invalid, LandlockRestrictSelfFlags.LogSubdomainsOff | LandlockRestrictSelfFlags.ThreadSync).ThrowIfError();
        });
        // The kernel gives no_new_privs of the calling thread to the others with the rest
        Assert.IsTrue(LinuxProcess.GetNoNewPrivs().ThrowIfError());
    }

    private static void RequireAbi(int minimum)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Assert.Inconclusive("Requires Linux.");
        }

        LinuxResult<int> abi = Landlock.ProbeAbiVersion();
        if (!abi.TryGetValue(out int version) || version < minimum)
        {
            Assert.Inconclusive($"Requires Landlock ABI v{minimum}, the kernel has {(abi.IsError ? abi.Error.ToString() : $"v{version}")}.");
        }
    }

    /// <summary>Runs <paramref name="action"/> on a thread of its own, the only one restricted by the ruleset.</summary>
    private static void RunOnRestrictedThread(
        LandlockRulesetAttr attr,
        int abi,
        LandlockRestrictSelfFlags flags,
        Action action,
        Action<BorrowedFd>? addRules = null)
    {
        using OwnedFd ruleset = Landlock.CreateRuleset(in attr, abi).ThrowIfError();
        using FdLease lease = ruleset.Borrow();
        BorrowedFd rulesetFd = lease.Fd;
        addRules?.Invoke(rulesetFd);
        RunOnThread(() =>
        {
            if ((flags & LandlockRestrictSelfFlags.NoNewPrivs) == 0)
            {
                LinuxProcess.SetNoNewPrivs().ThrowIfError();
            }

            Landlock.RestrictSelf(rulesetFd, flags).ThrowIfError();
            action();
        });
    }

    private static void RunOnThread(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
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

    private static OwnedFd Listen(string path)
    {
        OwnedFd socket = UnixSocket.Socket(Net.SocketType.Stream | Net.SocketType.CloExec).ThrowIfError();
        using FdLease lease = socket.Borrow();
        UnixSocket.Bind(lease.Fd, Encoding.UTF8.GetBytes(path)).ThrowIfError();
        UnixSocket.Listen(lease.Fd).ThrowIfError();
        return socket;
    }

    private static LinuxError Connect(string path)
    {
        using OwnedFd socket = UnixSocket.Socket(Net.SocketType.Stream | Net.SocketType.CloExec).ThrowIfError();
        using FdLease lease = socket.Borrow();
        return UnixSocket.Connect(lease.Fd, Encoding.UTF8.GetBytes(path)).Error;
    }
}
