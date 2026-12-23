// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What <see cref="ConnectionBroker"/> does with the end of a connection that a client has created. The real one calls Linux, and the one of the tests does not.</summary>
/// <remarks>Everything runs on the loop.</remarks>
internal abstract class ConnectionEnds
{
    /// <summary>Checks what a client has sent, because it can be any descriptor.</summary>
    /// <returns><see langword="true"/> for a <c>SOCK_SEQPACKET</c> socket of this machine. The other methods are only for such a descriptor.</returns>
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
    /// <param name="loop">The loop that reads.</param>
    /// <param name="end">The end, which belongs to the transport. When this method fails, the connection has ended.</param>
    /// <param name="maxAttachments">How many descriptors one message can carry.</param>
    internal abstract IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd end, int maxAttachments);
}

/// <summary>The ends are sockets.</summary>
internal sealed class SocketEnds : ConnectionEnds
{
    internal override bool IsConnection(OwnedFd end)
    {
        // The type alone is not enough: another family can also have it.
        using FdLease socket = end.Borrow();
        return UnixSocket.GetSocketType(socket.Fd) is { IsSuccess: true, Value: SocketType.SeqPacket } && UnixSocket.GetSocketDomain(socket.Fd) is { IsSuccess: true, Value: SocketDomain.Unix };
    }

    internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded) => new EndWatch(loop.Watch(end), onEnded);

    internal override void Shutdown(OwnedFd end)
    {
        using FdLease socket = end.Borrow();
        UnixSocket.Shutdown(socket.Fd, ShutdownHow.ReadWrite);
    }

    internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd end, int maxAttachments)
    {
        try
        {
            return new PacketTransport(loop, end, maxAttachments);
        }
        catch
        {
            Shutdown(end);
            end.Dispose();
            throw;
        }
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
                // Not for data: the other service reads it. The kernel reports the end of a connection in any case.
                await _watch.WaitAsync(EpollEvents.RdHup);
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
