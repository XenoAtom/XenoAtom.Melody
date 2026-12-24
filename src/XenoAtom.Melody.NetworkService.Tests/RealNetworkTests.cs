// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Tests;
using XenoAtom.Melody.Services.Testing;
using static XenoAtom.Melody.NetworkService.Tests.DhcpServer;
using SocketType = System.Net.Sockets.SocketType;

namespace XenoAtom.Melody.NetworkService.Tests;

/// <summary>The service with a real kernel, a real card, and a DHCP server at the other end of the cable. They need root, so they run on the kernel of Melody.</summary>
[TestClass]
public sealed class RealNetworkTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void A_connection_survives_a_restart_and_the_cable_can_be_pulled() => TestNetwork.Run(() =>
    {
        var server = new DhcpServer { LeaseSeconds = 3600 };
        using var router = new RealRouter(server);
        using OwnedFd network = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/proc/thread-self/ns/net"u8, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError();
        using RtNetlinkConnection rtnetlink = RtNetlinkConnection.Open().ThrowIfError();
        string runDirectory = Directory.CreateTempSubdirectory("melody-run-").FullName;
        var time = new FakeTimeProvider();
        NetworkKernel? kernel = null;

        long start = Stopwatch.GetTimestamp();
        TestMachine machine = TestMachine.StartAsync(new TestMachineOptions { Time = time, Output = TestContext.WriteLine }, context =>
        {
            // The thread of the service, which is another one after each start
            using (FdLease lease = network.Borrow()) LinuxProcess.SetNs(lease.Fd, CloneFlags.NewNet).ThrowIfError();
            kernel?.Dispose();
            kernel = new NetworkKernel(context.Loop);
            return new NetworkService(new NetworkSettings(), context, context.Time) { Kernel = kernel, RunDirectory = runDirectory, HostName = "melody-vm" };
        }).GetAwaiter().GetResult();
        try
        {
            INetwork client = machine.Open<INetwork>();
            machine.WaitForConditionAsync(NetworkService.AddressCondition).GetAwaiter().GetResult();
            TestContext.WriteLine($"The address was there after {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms.");
            NetworkCard card = GetCard(client);
            Assert.AreEqual("eth0", card.Name);
            Assert.Contains("10.0.2.15/24", card.Addresses);
            Assert.AreEqual("10.0.2.2", card.Gateway);
            Assert.AreEqual("dhcp", card.Source);
            Assert.IsNull(card.Problem);
            RtRoute route = GetRoute(rtnetlink);
            Assert.AreEqual(RtProtocol.Dhcp, route.Protocol);
            Assert.IsInRange(3590u, 3600u, GetAddress(rtnetlink).ValidSeconds);

            // Another computer connects to a port of the machine.
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Any, 5000));
            listener.Listen();
            Socket? other = null;
            router.Do(() =>
            {
                other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
                other.Connect(new IPEndPoint(IPAddress.Parse("10.0.2.15"), 5000));
            });
            using Socket connection = listener.Accept();
            connection.ReceiveTimeout = 5000;
            AssertConnected(connection, other!);

            // Nothing in the kernel changes, except the time of the address.
            uint before = GetAddress(rtnetlink).ValidSeconds;
            Thread.Sleep(1100);
            Assert.IsLessThan(before, GetAddress(rtnetlink).ValidSeconds);
            using RtNetlinkEvents events = RtNetlinkEvents.Open(RtNetlinkGroups.IPv4Routes).ThrowIfError();
            machine.RestartAsync().GetAwaiter().GetResult();
            machine.WaitForConditionAsync(NetworkService.AddressCondition).GetAwaiter().GetResult();
            WaitUntil(() => GetAddress(rtnetlink).ValidSeconds >= before);
            AssertConnected(connection, other!);
            Assert.AreEqual(route, GetRoute(rtnetlink));
            using (FdLease lease = events.Socket.Borrow()) Assert.AreEqual(LinuxError.TryAgain, NetlinkSocket.Receive(lease.Fd, new byte[4096], out _).Error);

            router.Do(static () => RealRouter.SetCable(false));
            WaitUntil(() => !GetCard(client).HasCable);
            Assert.IsTrue(client.GetStateAsync().GetAwaiter().GetResult().IsOnline);
            time.Advance(TimeSpan.FromSeconds(10));
            machine.WaitForConditionAsync(NetworkService.AddressCondition, false).GetAwaiter().GetResult();

            router.Do(static () => RealRouter.SetCable(true));
            start = Stopwatch.GetTimestamp();
            machine.WaitForConditionAsync(NetworkService.AddressCondition).GetAwaiter().GetResult();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            TestContext.WriteLine($"With the cable, the network was back after {elapsed.TotalMilliseconds:0} ms.");
            Assert.IsLessThan(TimeSpan.FromSeconds(1), elapsed);
            AssertConnected(connection, other!);
            other!.Dispose();

            // The server takes the address back, and gives another one.
            server.Address = Ip("10.0.2.16");
            time.Advance(TimeSpan.FromSeconds(1800));
            WaitUntil(() => GetCard(client).Addresses.Contains("10.0.2.16/24") && GetCard(client).Gateway == "10.0.2.2");
            Assert.AreEqual(IPAddress.Parse("10.0.2.16"), GetAddress(rtnetlink).Address);
        }
        finally
        {
            machine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            kernel?.Dispose();
            Directory.Delete(runDirectory, recursive: true);
        }
    });

    [TestMethod]
    public void The_first_question_is_not_lost() => TestNetwork.Run(() =>
    {
        var server = new DhcpServer();
        using var router = new RealRouter(server);
        TestNetwork.Ip("link set eth0 up");
        using var kernel = new NetworkKernel(loop: null!);
        using IDhcpSocket socket = kernel.OpenDhcpSocket("eth0");
        byte[] question = new DhcpMessage { Type = DhcpMessageType.Discover, IsBroadcast = true, HardwareAddress = Card }.ToBytes();
        byte[] answer = new byte[1500];

        // This thread looks at the card while the router plugs the cable in.
        for (int i = 0; i < 100; i++)
        {
            router.Do(static () => RealRouter.SetCable(false));
            var plugging = new Thread(() => router.Do(static () => RealRouter.SetCable(true)));
            plugging.Start();
            while (!kernel.Read().ThrowIfError().Links.Single(ManagedCard.IsManaged).Flags.HasFlag(InterfaceFlags.LowerUp))
            {
            }

            socket.Send(question, IPv4.Broadcast);
            plugging.Join();
            Assert.IsTrue(socket.ReceiveAsync(answer, TestContext.CancellationToken).AsTask().Wait(s_timeout), $"Question {i} was lost.");
        }
    });

    [TestMethod]
    public void A_packet_that_is_not_from_a_server_is_given_to_the_caller_as_empty() => TestNetwork.Run(() =>
    {
        using var router = new RealRouter(new DhcpServer());
        TestNetwork.Ip("link set eth0 up");
        using var kernel = new NetworkKernel(loop: null!);
        using IDhcpSocket socket = kernel.OpenDhcpSocket("eth0");

        Assert.AreEqual(0, Receive(() => router.Do(static () => RealRouter.SendFromAnotherPort([1, 2, 3], IPv4.Broadcast))));

        var question = new DhcpMessage { Type = DhcpMessageType.Discover, IsBroadcast = true, HardwareAddress = Card };
        Assert.IsGreaterThan(200, Receive(() => socket.Send(question.ToBytes(), IPv4.Broadcast)));

        int Receive(Action send)
        {
            Task<int> received = socket.ReceiveAsync(new byte[1500], TestContext.CancellationToken).AsTask();
            send();
            return received.Wait(s_timeout) ? received.Result : -1;
        }
    });

    private static NetworkCard GetCard(INetwork client) => client.GetStateAsync().GetAwaiter().GetResult().Cards.Single();

    private static RtAddress GetAddress(RtNetlinkConnection rtnetlink) =>
        rtnetlink.GetAddresses().ThrowIfError().Single(static address => address.Address.AddressFamily == AddressFamily.InterNetwork && address.Scope == 0);

    private static RtRoute GetRoute(RtNetlinkConnection rtnetlink) =>
        rtnetlink.GetRoutes().ThrowIfError().Single(static route => route.IsDefault && route.Destination.AddressFamily == AddressFamily.InterNetwork);

    private static void AssertConnected(Socket one, Socket two)
    {
        byte[] buffer = new byte[1];
        one.Send([1]);
        Assert.AreEqual(1, two.Receive(buffer));
        two.Send([2]);
        Assert.AreEqual(1, one.Receive(buffer));
        Assert.AreEqual(2, buffer[0]);
    }

    private static void WaitUntil(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > s_timeout) Assert.Fail("It did not happen in 10 seconds.");
            Thread.Sleep(5);
        }
    }
}
