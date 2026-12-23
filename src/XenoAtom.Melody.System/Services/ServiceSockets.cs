// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What System does with the sockets of its services: the connections between them, and the sockets for their log messages. The real one calls Linux, and the one of the tests does not.</summary>
/// <remarks>Everything runs on the loop.</remarks>
internal abstract class ServiceSockets
{
    /// <summary>Checks what a client has sent, because it can be any descriptor.</summary>
    /// <returns><see langword="true"/> for a <c>SOCK_SEQPACKET</c> socket of this machine. The other methods for a connection are only for such a descriptor.</returns>
    internal abstract bool IsConnection(OwnedFd end);

    /// <summary>Waits until one of both sides has ended the connection.</summary>
    /// <param name="loop">The loop that waits.</param>
    /// <param name="end">The end. It is only watched, so it can already be with the other service.</param>
    /// <param name="onEnded">Called once, on the loop, and not after <see cref="IDisposable.Dispose"/> of the result.</param>
    /// <returns>Stops to wait. It must be disposed before <see cref="CreateTransport"/> and before the end is closed.</returns>
    internal abstract IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded);

    /// <summary>Ends the connection for both sides, also when other processes have copies of the end.</summary>
    internal abstract void Shutdown(OwnedFd end);

    /// <summary>Makes System itself the other side.</summary>
    /// <param name="share">What the client can use of the loop that reads.</param>
    /// <param name="end">The end, which belongs to the transport. When this method fails, the connection has ended.</param>
    /// <param name="maxAttachments">How many descriptors one message can carry.</param>
    internal abstract IJsonRpcTransport CreateTransport(LoopShare share, OwnedFd end, int maxAttachments);

    /// <summary>Creates a connection of System to a service.</summary>
    /// <param name="loop">The loop that reads the side of System.</param>
    /// <param name="maxAttachments">How many descriptors one message can carry.</param>
    /// <returns>The side of System, and the end for the service.</returns>
    internal abstract (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments);

    /// <summary>Creates the socket for the log messages of a process.</summary>
    /// <returns>The end for the process, and the one that the log service reads.</returns>
    internal abstract (OwnedFd Write, OwnedFd Read) CreateLogPair();

    /// <summary>Gets whether no message waits in a socket for log messages. It reads nothing, because another process does.</summary>
    internal abstract bool IsEmpty(OwnedFd read);
}

/// <summary>The sockets of the kernel.</summary>
internal sealed class LinuxSockets : ServiceSockets
{
    /// <summary>Some thousand messages wait while the log service starts again.</summary>
    private const int LogBytes = 1024 * 1024;

    internal override bool IsConnection(OwnedFd end)
    {
        // The type alone is not enough: another family can also have it. And a socket that listens has no other end, so nobody could ever end it.
        using FdLease socket = end.Borrow();
        return UnixSocket.GetSocketType(socket.Fd) is { IsSuccess: true, Value: SocketType.SeqPacket } && UnixSocket.GetSocketDomain(socket.Fd) is { IsSuccess: true, Value: SocketDomain.Unix }
            && UnixSocket.HasPeer(socket.Fd) is { IsSuccess: true, Value: true };
    }

    internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded) => new EndWatch(loop.Watch(end), onEnded);

    internal override void Shutdown(OwnedFd end)
    {
        using FdLease socket = end.Borrow();
        UnixSocket.Shutdown(socket.Fd, ShutdownHow.ReadWrite);
    }

    internal override IJsonRpcTransport CreateTransport(LoopShare share, OwnedFd end, int maxAttachments)
    {
        try
        {
            return new PacketTransport(share, end, maxAttachments);
        }
        catch
        {
            Shutdown(end);
            end.Dispose();
            throw;
        }
    }

    internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments)
    {
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("create a connection");
        try
        {
            return (CreateTransport(new LoopShare(loop), own, maxAttachments), other);
        }
        catch
        {
            other.Dispose();
            throw;
        }
    }

    internal override (OwnedFd Write, OwnedFd Read) CreateLogPair()
    {
        (OwnedFd write, OwnedFd read) = UnixSocket.SocketPair().ThrowIfError("create a socket for log messages");
        using FdLease lease = write.Borrow();

        // A smaller socket also works. Messages that do not fit are counted by the process.
        _ = UnixSocket.SetSendBufferSize(lease.Fd, LogBytes);
        return (write, read);
    }

    internal override bool IsEmpty(OwnedFd read)
    {
        // The log service peeks, and removes a message only when it is stored. Peeking here would move its place.
        using FdLease lease = read.Borrow();
        return UnixSocket.GetWaitingBytes(lease.Fd) is { IsSuccess: true, Value: 0 };
    }

    private sealed class EndWatch : IDisposable
    {
        private readonly LoopWatch _watch;
        private readonly Action _onEnded;
        private bool _isDisposed;

        internal EndWatch(LoopWatch watch, Action onEnded)
        {
            _watch = watch;
            _onEnded = onEnded;
            _ = WaitAsync();
        }

        public void Dispose()
        {
            _isDisposed = true;
            _watch.Dispose();
        }

        private async Task WaitAsync()
        {
            try
            {
                // Not for data: the other service reads it. And not for a side that only stops to send (RdHup): the connection still exists, with all that waits in it.
                await _watch.WaitAsync(EpollEvents.Hup);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (LinuxException)
            {
                // The kernel watches no more descriptors. Nobody would see the end, so it is now, but not before the caller has the result.
                await Task.Yield();
            }
            if (!_isDisposed) _onEnded();
        }
    }
}
