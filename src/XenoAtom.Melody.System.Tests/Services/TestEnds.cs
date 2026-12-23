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

    /// <summary>Creates the connection between System and a process, which carries descriptors.</summary>
    internal abstract (IJsonRpcTransport System, IJsonRpcTransport Process) CreateControlPair(ServiceLoop system, ServiceLoop process, int maxAttachments);

    /// <summary>Gets how many descriptors are open that this object has made, with their copies, or <see langword="null"/> when only the kernel knows.</summary>
    internal virtual int? OpenCount => null;

    /// <summary>Gets or sets how many of the next transports cannot be created, as when System has no memory for them.</summary>
    internal int FailingTransports { get; set; }

    internal sealed override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd end, int maxAttachments)
    {
        if (FailingTransports == 0) return Create(loop, end, maxAttachments);
        FailingTransports--;
        Shutdown(end);
        end.Dispose();
        throw new LinuxException(LinuxError.OutOfMemory, "epoll_ctl");
    }

    private protected abstract IJsonRpcTransport Create(ServiceLoop loop, OwnedFd end, int maxAttachments);

    private sealed class RealEnds : TestEnds
    {
        private readonly SocketEnds _ends = new();

        internal override bool IsConnection(OwnedFd end) => _ends.IsConnection(end);

        internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded) => _ends.Watch(loop, end, onEnded);

        internal override void Shutdown(OwnedFd end) => _ends.Shutdown(end);

        private protected override IJsonRpcTransport Create(ServiceLoop loop, OwnedFd end, int maxAttachments) => _ends.CreateTransport(loop, end, maxAttachments);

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

        internal override (IJsonRpcTransport System, IJsonRpcTransport Process) CreateControlPair(ServiceLoop system, ServiceLoop process, int maxAttachments)
        {
            (OwnedFd one, OwnedFd two) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            return (new PacketTransport(system, one, maxAttachments), new PacketTransport(process, two, maxAttachments));
        }
    }

    private sealed class MemoryEnds : TestEnds
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<int, Entry> _entries = [];
        private int _lastNumber = 1_000_000;

        /// <summary>What a number stands for: a connection, or something else.</summary>
        private sealed class Entry(Pair? pair)
        {
            internal readonly Pair? Pair = pair;
            internal int Count = 1;
        }

        private sealed class Pair(IJsonRpcTransport other)
        {
            internal readonly IJsonRpcTransport Other = other;
            internal readonly CancellationTokenSource Ended = new();

            /// <summary>Whether a process has its own copy of the end.</summary>
            internal bool IsAccepted;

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
            lock (_gate) return _entries[end.DangerousGetRawFd()].Pair is not null;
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

        private protected override IJsonRpcTransport Create(ServiceLoop loop, OwnedFd end, int maxAttachments)
        {
            IJsonRpcTransport transport = Accept(loop, end);
            end.Dispose();
            return transport;
        }

        internal override (IJsonRpcTransport Own, OwnedFd End) CreatePair(ServiceLoop loop)
        {
            (IJsonRpcTransport own, IJsonRpcTransport other) = JsonRpcMemoryTransport.CreatePair();
            var pair = new Pair(other);
            return (new Side(own, pair.End), Add(pair));
        }

        internal override (IJsonRpcTransport System, IJsonRpcTransport Process) CreateControlPair(ServiceLoop system, ServiceLoop process, int maxAttachments) =>
            JsonRpcMemoryTransport.CreatePair(maxAttachments, attachment => Copy((OwnedFd)attachment));

        internal override IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end)
        {
            Pair pair = Find(end);
            pair.IsAccepted = true;
            return new Side(pair.Other, pair.End);
        }

        internal override OwnedFd CreateOther() => Add(null);

        internal override int? OpenCount
        {
            get
            {
                lock (_gate) return _entries.Values.Sum(static entry => entry.Count);
            }
        }

        private Pair Find(OwnedFd end)
        {
            lock (_gate) return _entries[end.DangerousGetRawFd()].Pair!;
        }

        private OwnedFd Add(Pair? pair)
        {
            lock (_gate)
            {
                _entries.Add(++_lastNumber, new Entry(pair));
                return OwnedFd.CreateForTesting(_lastNumber, Close);
            }
        }

        /// <summary>As the kernel does for the receiver of a message. Here the copy has the same number.</summary>
        private OwnedFd Copy(OwnedFd descriptor)
        {
            lock (_gate)
            {
                int number = descriptor.DangerousGetRawFd();
                _entries[number].Count++;
                return OwnedFd.CreateForTesting(number, Close);
            }
        }

        private int Close(int number)
        {
            Pair? pair;
            lock (_gate)
            {
                Entry entry = _entries[number];
                if (--entry.Count > 0) return 0;
                _entries.Remove(number);
                pair = entry.Pair;
            }

            // As with a socket, whose last copy is closed.
            if (pair is { IsAccepted: false }) pair.End();
            return 0;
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
