// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What System learns from the kernel about the socket that a service sends for a new connection. The service can send any socket, and do anything with its own end.</summary>
[TestClass]
public sealed class LinuxSocketsTests
{
    private readonly LinuxSockets _sockets = new();

    [TestInitialize]
    public void RequireLinux()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
    }

    [TestMethod]
    public void OnlyASocketWithAnotherEnd_IsAConnection()
    {
        (OwnedFd own, OwnedFd end) = UnixSocket.SocketPair().ThrowIfError();
        Assert.IsTrue(_sockets.IsConnection(end));
        own.Dispose();
        Assert.IsTrue(_sockets.IsConnection(end), "A client that has ended meanwhile has broken no rule.");
        end.Dispose();

        using OwnedFd alone = UnixSocket.Socket().ThrowIfError();
        Assert.IsFalse(_sockets.IsConnection(alone));

        // Nobody would ever end it: it has no other end that could be closed.
        using FdLease lease = alone.Borrow();
        UnixSocket.Bind(lease.Fd, Encoding.ASCII.GetBytes($"\0{Guid.NewGuid()}")).ThrowIfError();
        UnixSocket.Listen(lease.Fd).ThrowIfError();
        Assert.IsFalse(_sockets.IsConnection(alone));
    }

    [TestMethod]
    [DataRow(ShutdownHow.Write)]
    [DataRow(ShutdownHow.Read)]
    public async Task ConnectionThatIsHalfClosed_StillCounts(ShutdownHow how)
    {
        var loop = ServiceLoop.Start("sockets");
        (OwnedFd own, OwnedFd end) = UnixSocket.SocketPair().ThrowIfError();
        var hasEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? watch = null;
        await loop.InvokeAsync(() =>
        {
            watch = _sockets.Watch(loop, end, hasEnded.SetResult);
            return Task.CompletedTask;
        });

        // The provider still has the connection, with everything that waits in it.
        using (FdLease lease = own.Borrow()) UnixSocket.Shutdown(lease.Fd, how).ThrowIfError();
        await Task.Delay(100);
        Assert.IsFalse(hasEnded.Task.IsCompleted);
        own.Dispose();
        await hasEnded.Task.WaitAsync(ManagerHarness.Timeout);

        watch!.Dispose();
        end.Dispose();
        loop.Stop();
        await loop.Ended;
    }
}
