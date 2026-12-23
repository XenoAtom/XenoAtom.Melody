// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Who gets the connection of the agent of Hot Reload, and when its port closes. The port is a real one of this machine, as for a service with the network.</summary>
[TestClass]
public sealed class LinuxDevelopmentAccessTests
{
    private static readonly TimeSpan s_never = TimeSpan.FromHours(1);

    private readonly List<Socket> _clients = [];
    private ServiceLoop _loop = null!;

    [TestInitialize]
    public void RequireLinux()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
        _loop = ServiceLoop.Start("development");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        foreach (Socket client in _clients) client.Dispose();
        if (_loop is null) return;
        _loop.Stop();
        await _loop.Ended;
    }

    [TestMethod]
    public async Task OneCallGetsTheAgent_AndThePortCloses()
    {
        using Opening opening = await OpenAsync();
        Task<OwnedFd?> call = await AcceptAsync(opening);
        Connect(opening, "agent");
        await AssertGetsAsync("agent", call);
        await AssertGetsNothingAsync(await AcceptAsync(opening));
        AssertIsClosed(opening);
    }

    [TestMethod]
    public async Task WithoutATunnel_ThePortClosesAfterTheStart()
    {
        using Opening opening = await OpenAsync(startTimeout: TimeSpan.FromMilliseconds(200));

        // The agent has a connection that nobody takes, and System holds nothing of it any more.
        Socket agent = Connect(opening, "agent");
        await Task.Run(() => Assert.ThrowsExactly<SocketException>(() => agent.Receive(new byte[1]))).WaitAsync(ManagerHarness.Timeout);
        AssertIsClosed(opening);
        await AssertGetsNothingAsync(await AcceptAsync(opening));

        // One that waits for it ends as well.
        using Opening next = await OpenAsync(startTimeout: TimeSpan.FromMilliseconds(200));
        await AssertGetsNothingAsync(await AcceptAsync(next));
    }

    [TestMethod]
    public async Task CallThatWasCancelled_LeavesTheAgentToTheNextOne()
    {
        using Opening opening = await OpenAsync();
        Connect(opening, "agent");
        await AssertIsCancelledAsync(await AcceptAsync(opening, new CancellationToken(canceled: true)));

        // It was already waiting, and another tool takes its place when the agent has just connected.
        using var cancellation = new CancellationTokenSource();
        using Opening other = await OpenAsync();
        Task<OwnedFd?> first = await AcceptAsync(other, cancellation.Token), second = null!;
        await RunWhenTheAgentConnectsAsync(other, "other", () =>
        {
            cancellation.Cancel();
            second = other.Access.AcceptHotReloadAsync(CancellationToken.None);
        });
        await AssertIsCancelledAsync(first);
        await AssertGetsAsync("other", second);
        await AssertGetsAsync("agent", await AcceptAsync(opening));
    }

    [TestMethod]
    public async Task EndOfTheProcess_EndsTheCall_WhenTheAgentConnectsAtTheSameTime()
    {
        using Opening opening = await OpenAsync();
        Task<OwnedFd?> call = await AcceptAsync(opening);
        await RunWhenTheAgentConnectsAsync(opening, "agent", opening.Dispose);
        await AssertGetsNothingAsync(call);
    }

    /// <summary>The network of the machine has others. They reach the port, but not the tool.</summary>
    [TestMethod]
    public async Task OnlyTheUserOfTheService_IsTheAgent()
    {
        uint user = (uint)LinuxProcess.GetEuid();
        using (Opening opening = await OpenAsync(expectedUser: user + 1))
        {
            using var cancellation = new CancellationTokenSource();
            Task<OwnedFd?> call = await AcceptAsync(opening, cancellation.Token);
            for (int i = 0; i < 3; i++)
            {
                Socket stranger = Connect(opening, "stranger");
                await Task.Run(() => Assert.ThrowsExactly<SocketException>(() => stranger.Receive(new byte[1]))).WaitAsync(ManagerHarness.Timeout);
            }
            Assert.IsFalse(call.IsCompleted);
            await cancellation.CancelAsync();
            await AssertIsCancelledAsync(call);
        }

        // .NET connects with a socket of IPv6 to an address of IPv4 too.
        foreach (AddressFamily family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
        {
            using Opening opening = await OpenAsync(expectedUser: user);

            // Somebody with the port of the agent, but on another address of the same device.
            Socket agent = Create(family), stranger = Create(AddressFamily.InterNetwork);
            agent.Bind(new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.Loopback.MapToIPv6(), 0));
            stranger.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), ((IPEndPoint)agent.LocalEndPoint!).Port));
            Connect(opening, "stranger", stranger);
            Connect(opening, "agent", agent);
            await AssertGetsAsync("agent", await AcceptAsync(opening));
        }
    }

    private async Task<Opening> OpenAsync(uint? expectedUser = null, TimeSpan? startTimeout = null)
    {
        // Nobody reads the diagnostics here, so any descriptor is good enough.
        var sandbox = new SandboxAccess(UnixSocket.Socket().ThrowIfError(), LoopbackSocket.Listen().ThrowIfError(), expectedUser);
        LinuxDevelopmentAccess access = null!;
        await _loop.InvokeAsync(() =>
        {
            access = new LinuxDevelopmentAccess(_loop, sandbox, processId: 1, startTimeout ?? s_never);
            return Task.CompletedTask;
        });
        return new Opening(_loop, access, sandbox);
    }

    private async Task<Task<OwnedFd?>> AcceptAsync(Opening opening, CancellationToken cancellationToken = default)
    {
        Task<OwnedFd?> call = null!;
        await _loop.InvokeAsync(() =>
        {
            call = opening.Access.AcceptHotReloadAsync(cancellationToken);
            return Task.CompletedTask;
        });
        return call;
    }

    /// <summary>Runs an action after the kernel has reported the connection of the agent to the loop, and before the call that waits for it goes on.</summary>
    private async Task RunWhenTheAgentConnectsAsync(Opening opening, string text, Action action)
    {
        (OwnedFd own, OwnedFd end) = UnixSocket.SocketPair().ThrowIfError();
        using (own)
        using (end)
        {
            await _loop.InvokeAsync(async () =>
            {
                // The kernel reports both in one answer, in the order in which they happen, and the loop goes on with the code that waits in the same order.
                using LoopWatch watch = _loop.Watch(end);
                ValueTask<EpollEvents> isClosed = watch.WaitAsync(EpollEvents.In);
                own.Dispose();
                Connect(opening, text);
                await isClosed;
                action();
            });
        }
    }

    private Socket Create(AddressFamily family)
    {
        var client = new Socket(family, global::System.Net.Sockets.SocketType.Stream, ProtocolType.Tcp);
        _clients.Add(client);
        if (family == AddressFamily.InterNetworkV6) client.DualMode = true;
        return client;
    }

    private Socket Connect(Opening opening, string text, Socket? client = null)
    {
        client ??= Create(AddressFamily.InterNetwork);
        client.Connect(client.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.Loopback.MapToIPv6(), opening.Port);
        client.Send(Encoding.ASCII.GetBytes(text));
        return client;
    }

    private void AssertIsClosed(Opening opening) =>
        Assert.AreEqual(SocketError.ConnectionRefused, Assert.ThrowsExactly<SocketException>(() => Connect(opening, "late")).SocketErrorCode);

    private static async Task AssertGetsAsync(string text, Task<OwnedFd?> call)
    {
        using OwnedFd? connection = await call.WaitAsync(ManagerHarness.Timeout);
        Assert.IsNotNull(connection);
        using FdLease lease = connection.Borrow();
        byte[] buffer = new byte[16];
        Assert.AreEqual(text, Encoding.ASCII.GetString(buffer, 0, (int)LinuxIO.Read(lease.Fd, buffer).ThrowIfError()));
    }

    private static async Task AssertGetsNothingAsync(Task<OwnedFd?> call) => Assert.IsNull(await call.WaitAsync(ManagerHarness.Timeout));

    private static async Task AssertIsCancelledAsync(Task<OwnedFd?> call) => await Assert.ThrowsAsync<OperationCanceledException>(() => call.WaitAsync(ManagerHarness.Timeout));

    /// <summary>A process with Hot Reload. It ends as a real one: first the waits, then the descriptors.</summary>
    private sealed class Opening(ServiceLoop loop, LinuxDevelopmentAccess access, SandboxAccess sandbox) : IDisposable
    {
        internal LinuxDevelopmentAccess Access => access;

        internal int Port => sandbox.HotReloadPort;

        public void Dispose()
        {
            if (loop.IsCurrent) End();
            else loop.InvokeAsync(() => { End(); return Task.CompletedTask; }).GetAwaiter().GetResult();

            void End()
            {
                access.Dispose();
                sandbox.Dispose();
            }
        }
    }
}
