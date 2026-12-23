using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class NetworkNamespaceTests
{
    [TestMethod]
    public void Linux_NetworkNamespace_ReachesOnlyItsOwnLoopback()
    {
        using NetworkNamespace network = Create();
        using OwnedFd listener = network.Run(static () => LoopbackSocket.Listen().ThrowIfError());
        using FdLease lease = listener.Borrow();
        ushort port = LoopbackSocket.GetPort(lease.Fd).ThrowIfError();
        Assert.AreNotEqual(0, port);

        // From this thread, the same port is one of the machine.
        Assert.AreEqual(SocketError.ConnectionRefused, Connect(port, out _));
        using var machine = new TcpListener(IPAddress.Loopback, 0);
        machine.Start();
        Assert.AreEqual(SocketError.ConnectionRefused, network.Run(() => Connect((ushort)((IPEndPoint)machine.LocalEndpoint).Port, out _)));
        Assert.AreEqual(LinuxError.TryAgain, UnixSocket.Accept4(lease.Fd).Error);

        Socket? client = null;
        Assert.AreEqual(SocketError.Success, network.Run(() => Connect(port, out client)));
        using (client)
        using (OwnedFd accepted = UnixSocket.Accept4(lease.Fd).ThrowIfError())
        using (FdLease acceptedLease = accepted.Borrow())
        {
            Assert.AreEqual(((IPEndPoint)client!.LocalEndPoint!).Port, LoopbackSocket.GetPeerPort(acceptedLease.Fd).ThrowIfError());
            Assert.AreEqual(port, LoopbackSocket.GetPort(acceptedLease.Fd).ThrowIfError());

            // The connection works from any thread, because a socket keeps its namespace.
            client.Send("hello"u8);
            byte[] buffer = new byte[16];
            Assert.AreEqual(5, LinuxIO.Read(acceptedLease.Fd, buffer).ThrowIfError());
            Assert.IsFalse(UnixSocket.HasPeerClosed(acceptedLease.Fd));
            client.Shutdown(SocketShutdown.Both);
            Assert.IsTrue(UnixSocket.HasPeerClosed(acceptedLease.Fd));
        }
    }

    [TestMethod]
    public void Linux_NetworkNamespace_LeavesAllOtherThreadsWhereTheyAre()
    {
        string here = GetNamespace("self");
        using NetworkNamespace network = Create();
        string there = network.Run(static () => GetNamespace("thread-self"));
        Assert.AreNotEqual(here, there);

        // Many at the same time, from threads of the pool.
        Parallel.For(0, 100, _ =>
        {
            Assert.AreEqual(there, network.Run(static () => GetNamespace("thread-self")));
            Assert.AreEqual(here, GetNamespace("thread-self"));
        });
        foreach (string thread in Directory.GetDirectories("/proc/self/task"))
        {
            // A thread can end meanwhile.
            if (new FileInfo($"{thread}/ns/net").LinkTarget is { } link) Assert.AreEqual(here, link);
        }
    }

    [TestMethod]
    public void Linux_NetworkNamespace_GivesTheExceptionOfTheActionToTheCaller()
    {
        NetworkNamespace network = Create();
        Assert.AreEqual("from the thread", Assert.ThrowsExactly<InvalidDataException>(() => network.Run<int>(static () => throw new InvalidDataException("from the thread"))).Message);
        network.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => network.Run(static () => 1));
    }

    [TestMethod]
    public void Linux_LoopbackSocket_ListensOnlyOnThisMachine()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux live integration test skipped on non-Linux host platform.");
        using OwnedFd listener = LoopbackSocket.Listen().ThrowIfError();
        using FdLease lease = listener.Borrow();
        ushort port = LoopbackSocket.GetPort(lease.Fd).ThrowIfError();
        StringAssert.Contains(File.ReadAllText("/proc/net/tcp"), $" 0100007F:{port:X4} 00000000:0000 0A ");
        Assert.AreEqual(LinuxError.AddressInUse, LoopbackSocket.Listen(port).Error);
        Assert.AreEqual(LinuxError.NotConnected, LoopbackSocket.GetPeerPort(lease.Fd).Error);

        // Another address of the same device can have the port of somebody else, so the port alone does not tell who connects.
        using var client = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, ProtocolType.Tcp);
        client.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        client.Connect(IPAddress.Loopback, port);
        using OwnedFd accepted = UnixSocket.Accept4(lease.Fd).ThrowIfError();
        using FdLease acceptedLease = accepted.Borrow();
        Assert.AreEqual(LinuxError.AddressNotAvailable, LoopbackSocket.GetPeerPort(acceptedLease.Fd).Error);
        Assert.AreEqual(port, LoopbackSocket.GetPort(acceptedLease.Fd).ThrowIfError());

        using OwnedFd unix = UnixSocket.Socket().ThrowIfError();
        using FdLease unixLease = unix.Borrow();
        Assert.AreEqual(LinuxError.InvalidArgument, LoopbackSocket.GetPort(unixLease.Fd).Error);
    }

    private static NetworkNamespace Create()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Linux live integration test skipped on non-Linux host platform.");
        if (LinuxProcess.GetEuid() != 0) Assert.Inconclusive("A network namespace needs the rights of root.");
        return NetworkNamespace.Create();
    }

    private static string GetNamespace(string process) => new FileInfo($"/proc/{process}/ns/net").LinkTarget!;

    private static SocketError Connect(ushort port, out Socket? socket)
    {
        socket = new Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Connect(IPAddress.Loopback, port);
            return SocketError.Success;
        }
        catch (SocketException exception)
        {
            socket.Dispose();
            return exception.SocketErrorCode;
        }
    }
}
