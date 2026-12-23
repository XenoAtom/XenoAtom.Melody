// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The ends of connections in a test: sockets on Linux, or memory everywhere.</summary>
internal abstract class TestEnds : ConnectionEnds
{
    internal static TestEnds Create(bool isReal)
    {
        if (isReal && !LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
        return isReal ? new RealEnds() : new MemoryEnds();
    }

    /// <summary>Creates a connection as a client does.</summary>
    /// <param name="loop">The loop of the client.</param>
    /// <returns>The transport of the client, and the end for the provider.</returns>
    internal abstract (IJsonRpcTransport Own, OwnedFd End) CreatePair(ServiceLoop loop);

    /// <summary>Opens the end as a provider does, which gets a copy of it from the kernel.</summary>
    internal abstract IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end);

    /// <summary>Creates a descriptor that is no connection.</summary>
    internal abstract OwnedFd CreateOther();

    private sealed class RealEnds : TestEnds
    {
        private readonly SocketEnds _ends = new();

        internal override bool IsConnection(OwnedFd end) => _ends.IsConnection(end);

        internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded) => _ends.Watch(loop, end, onEnded);

        internal override void Shutdown(OwnedFd end) => _ends.Shutdown(end);

        internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd end, int maxAttachments) => _ends.CreateTransport(loop, end, maxAttachments);

        internal override (IJsonRpcTransport Own, OwnedFd End) CreatePair(ServiceLoop loop)
        {
            (OwnedFd own, OwnedFd end) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            return (new PacketTransport(loop, own), end);
        }

        internal override IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end)
        {
            using FdLease lease = end.Borrow();
            return new PacketTransport(loop, new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("fcntl")));
        }

        // A socket, but not one that keeps the borders of messages.
        internal override OwnedFd CreateOther()
        {
            (OwnedFd one, OwnedFd two) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec).ThrowIfError("socketpair");
            two.Dispose();
            return one;
        }
    }

    private sealed class MemoryEnds : TestEnds
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<int, Pair> _pairs = [];
        private int _lastNumber = 1_000_000;

        private sealed class Pair(IJsonRpcTransport other)
        {
            internal readonly IJsonRpcTransport Other = other;
            internal readonly CancellationTokenSource Ended = new();

            internal void End()
            {
                _ = Other.DisposeAsync();
                Ended.Cancel();
            }
        }

        /// <summary>Tells the others when it is disposed.</summary>
        private sealed class Side(IJsonRpcTransport transport, Action onDisposed) : IJsonRpcTransport
        {
            public int MaxAttachments => transport.MaxAttachments;

            public ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken) => transport.SendAsync(message, cancellationToken);

            public ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken) => transport.ReceiveAsync(maxBytes, cancellationToken);

            public async ValueTask DisposeAsync()
            {
                await transport.DisposeAsync();
                onDisposed();
            }
        }

        internal override bool IsConnection(OwnedFd end)
        {
            lock (_gate) return _pairs.ContainsKey(end.DangerousGetRawFd());
        }

        internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded)
        {
            var isStopped = new StrongBox();
            CancellationTokenRegistration registration = Find(end).Ended.Token.UnsafeRegister(_ => loop.Post(_ =>
            {
                if (!isStopped.Value) onEnded();
            }, null), null);
            return new Watching(() =>
            {
                isStopped.Value = true;
                registration.Unregister();
            });
        }

        internal override void Shutdown(OwnedFd end) => Find(end).End();

        internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd end, int maxAttachments)
        {
            IJsonRpcTransport transport = Accept(loop, end);
            end.Dispose();
            return transport;
        }

        internal override (IJsonRpcTransport Own, OwnedFd End) CreatePair(ServiceLoop loop)
        {
            (IJsonRpcTransport own, IJsonRpcTransport other) = JsonRpcMemoryTransport.CreatePair();
            lock (_gate)
            {
                int number = ++_lastNumber;
                var pair = new Pair(other);
                _pairs.Add(number, pair);
                return (new Side(own, pair.End), OwnedFd.CreateForTesting(number, Close));
            }
        }

        internal override IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end)
        {
            Pair pair = Find(end);
            return new Side(pair.Other, pair.End);
        }

        internal override OwnedFd CreateOther() => OwnedFd.CreateForTesting(1, static _ => 0);

        private Pair Find(OwnedFd end)
        {
            lock (_gate) return _pairs[end.DangerousGetRawFd()];
        }

        private int Close(int number)
        {
            lock (_gate) return _pairs.Remove(number) ? 0 : throw new InvalidOperationException("It was closed twice.");
        }

        private sealed class StrongBox
        {
            internal bool Value;
        }

        private sealed class Watching(Action stop) : IDisposable
        {
            public void Dispose() => stop();
        }
    }
}
