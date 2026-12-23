// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Tests;

namespace XenoAtom.Melody.NetworkService.Tests;

/// <summary>
/// The other end of a real cable, in a network of its own: a router with a DHCP server. The card <c>eth0</c> is in the network of the thread that creates it.
/// </summary>
internal sealed class RealRouter : IDisposable
{
    private readonly BlockingCollection<Action> _actions = [];
    private readonly CancellationTokenSource _end = new();
    private readonly Thread _thread;
    private readonly DhcpServer _server;
    private string? _threadId;

    public RealRouter(DhcpServer server)
    {
        _server = server;
        _thread = new Thread(Run) { IsBackground = true, Name = "router" };
        _thread.Start();
        Do(() =>
        {
            LinuxProcess.Unshare(CloneFlags.NewNet).ThrowIfError();
            _threadId = File.ReadAllText("/proc/thread-self/stat").Split(' ')[0];
        });

        // The kernel gives the other card the name veth0.
        TestNetwork.Ip("link add eth0 type veth");
        TestNetwork.Ip($"link set veth0 netns {_threadId}");
        Do(() =>
        {
            TestNetwork.Ip($"addr add {server.Router}/24 dev veth0");
            SetCable(true);
        });
        var answering = new Thread(Answer) { IsBackground = true, Name = "DHCP server" };
        Do(answering.Start); // A new thread is in the network of the one that starts it.
    }

    /// <summary>Runs code in the network of the router.</summary>
    public void Do(Action action)
    {
        using var done = new ManualResetEventSlim();
        Exception? failure = null;
        _actions.Add(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                done.Set();
            }
        });
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)));
        if (failure is not null) throw new InvalidOperationException("The router failed.", failure);
    }

    /// <summary>Plugs the cable in or pulls it. Without the card at one end, the other one has no cable.</summary>
    public static void SetCable(bool hasCable) => TestNetwork.Ip($"link set veth0 {(hasCable ? "up" : "down")}");

    /// <summary>Sends a packet to the port of DHCP clients, as any program of any computer can do. It has to run in the network of the router.</summary>
    public static void SendFromAnotherPort(byte[] packet, IPv4 destination)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        socket.SetRawSocketOption(1, 25, "veth0"u8);
        socket.SendTo(packet, new IPEndPoint(destination.ToIPAddress(), 68));
    }

    public void Dispose()
    {
        _end.Cancel();
        _actions.CompleteAdding();
        _thread.Join();
    }

    private void Run()
    {
        foreach (Action action in _actions.GetConsumingEnumerable()) action();
    }

    private void Answer()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true, ReceiveTimeout = 100 };
        socket.SetRawSocketOption(1, 25, Encoding.ASCII.GetBytes("veth0"));
        socket.Bind(new IPEndPoint(IPAddress.Any, 67));
        byte[] buffer = new byte[2000];
        while (!_end.IsCancellationRequested)
        {
            try
            {
                int length = socket.Receive(buffer);
                if (!DhcpMessage.TryParse(buffer.AsSpan(0, length), out DhcpMessage? request) || _server.Answer(request) is not { } answer) continue;
                IPv4 destination = request.IsBroadcast || answer.Type == DhcpMessageType.Nak ? IPv4.Broadcast : request.ClientAddress;
                socket.SendTo(answer.ToBytes(), new IPEndPoint(destination.ToIPAddress(), 68));
            }
            catch (SocketException)
            {
                // Nothing has arrived in 100 ms, or the cable is out.
            }
        }
    }
}
