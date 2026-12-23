// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The sockets of System in a test: real ones on Linux, or memory everywhere.</summary>
internal abstract class TestSockets : ServiceSockets
{
    internal static TestSockets Create(bool isReal)
    {
        if (isReal && !LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
        return isReal ? new RealSockets() : new MemorySockets();
    }

    /// <summary>Creates a connection that carries no descriptors, as a client does.</summary>
    /// <param name="loop">The loop of the client.</param>
    /// <returns>The transport of the client, and the end for the provider.</returns>
    internal (IJsonRpcTransport Own, OwnedFd End) CreatePair(ServiceLoop loop) => CreatePair(loop, maxAttachments: 0);

    /// <summary>Opens the end as a provider does, which gets a copy of it from the kernel.</summary>
    internal abstract IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end, int maxAttachments = 0);

    /// <summary>Writes a message into a socket for log messages, as a process does.</summary>
    internal abstract void WriteLog(OwnedFd write);

    /// <summary>Removes all messages from a socket, as the log service does when it has stored them.</summary>
    /// <returns>How many there were.</returns>
    internal abstract int ReadLog(OwnedFd read);

    /// <summary>Gets a copy of a descriptor, as a process does that inherits it.</summary>
    internal abstract OwnedFd Duplicate(OwnedFd descriptor);

    /// <summary>Creates a descriptor that is no connection.</summary>
    internal abstract OwnedFd CreateOther();

    /// <summary>Creates the connection between System and a process, which carries descriptors.</summary>
    internal abstract (IJsonRpcTransport System, IJsonRpcTransport Process) CreateControlPair(ServiceLoop system, ServiceLoop process, int maxAttachments);

    /// <summary>Gets how many descriptors are open that this object has made, with their copies, or <see langword="null"/> when only the kernel knows.</summary>
    internal virtual int? OpenCount => null;

    /// <summary>Gets or sets how many of the next transports cannot be created, as when System has no memory for them.</summary>
    internal int FailingTransports { get; set; }

    /// <summary>Gets the shares of the transports in the order in which System has created them. Only the loop of System changes it.</summary>
    internal List<LoopShare> Shares { get; } = [];

    internal sealed override IJsonRpcTransport CreateTransport(LoopShare share, OwnedFd end, int maxAttachments)
    {
        Shares.Add(share);
        if (FailingTransports == 0) return Create(share, end, maxAttachments);
        FailingTransports--;
        Shutdown(end);
        end.Dispose();
        throw new LinuxException(LinuxError.OutOfMemory, "epoll_ctl");
    }

    private protected abstract IJsonRpcTransport Create(LoopShare share, OwnedFd end, int maxAttachments);

    private sealed class RealSockets : TestSockets
    {
        private readonly LinuxSockets _sockets = new();

        internal override bool IsConnection(OwnedFd end) => _sockets.IsConnection(end);

        internal override IDisposable Watch(ServiceLoop loop, OwnedFd end, Action onEnded) => _sockets.Watch(loop, end, onEnded);

        internal override void Shutdown(OwnedFd end) => _sockets.Shutdown(end);

        private protected override IJsonRpcTransport Create(LoopShare share, OwnedFd end, int maxAttachments) => _sockets.CreateTransport(share, end, maxAttachments);

        internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments) => _sockets.CreatePair(loop, maxAttachments);

        internal override IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end, int maxAttachments) => new PacketTransport(loop, Duplicate(end), maxAttachments);

        internal override OwnedFd Duplicate(OwnedFd descriptor)
        {
            using FdLease lease = descriptor.Borrow();
            return new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("fcntl"));
        }

        internal override (OwnedFd Write, OwnedFd Read) CreateLogPair() => _sockets.CreateLogPair();

        internal override bool IsEmpty(OwnedFd read) => _sockets.IsEmpty(read);

        internal override void WriteLog(OwnedFd write)
        {
            using FdLease lease = write.Borrow();
            UnixSocket.SendMsg(lease.Fd, "message"u8, flags: MsgFlags.DontWait).ThrowIfError("send");
        }

        internal override int ReadLog(OwnedFd read)
        {
            using FdLease lease = read.Borrow();
            int count = 0;
            while (UnixSocket.RemovePacket(lease.Fd) is { IsSuccess: true, Value: > 0 }) count++;
            return count;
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

    private sealed class MemorySockets : TestSockets
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<int, Entry> _entries = [];
        private int _lastNumber = 1_000_000;

        /// <summary>What a number stands for: a connection, or something else.</summary>
        private sealed class Entry(Pair? pair, LogSocket? log)
        {
            internal readonly Pair? Pair = pair;
            internal readonly LogSocket? Log = log;
            internal int Count = 1;
        }

        private sealed class LogSocket
        {
            internal int Messages;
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
        private sealed class Side(IJsonRpcTransport transport, int maxAttachments, Action onDisposed) : IJsonRpcTransport
        {
            public int MaxAttachments => maxAttachments;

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

        private protected override IJsonRpcTransport Create(LoopShare share, OwnedFd end, int maxAttachments)
        {
            IJsonRpcTransport transport = Accept(share.Loop, end, maxAttachments);
            end.Dispose();
            return transport;
        }

        internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments)
        {
            (IJsonRpcTransport own, IJsonRpcTransport other) = JsonRpcMemoryTransport.CreatePair(maxAttachments, attachment => Copy((OwnedFd)attachment));
            var pair = new Pair(other);
            return (new Side(own, maxAttachments, pair.End), Add(pair));
        }

        internal override (OwnedFd Write, OwnedFd Read) CreateLogPair()
        {
            var log = new LogSocket();
            return (Add(null, log), Add(null, log));
        }

        internal override bool IsEmpty(OwnedFd read)
        {
            lock (_gate) return _entries[read.DangerousGetRawFd()].Log!.Messages == 0;
        }

        internal override void WriteLog(OwnedFd write)
        {
            lock (_gate) _entries[write.DangerousGetRawFd()].Log!.Messages++;
        }

        internal override int ReadLog(OwnedFd read)
        {
            lock (_gate)
            {
                LogSocket log = _entries[read.DangerousGetRawFd()].Log!;
                (int count, log.Messages) = (log.Messages, 0);
                return count;
            }
        }

        internal override (IJsonRpcTransport System, IJsonRpcTransport Process) CreateControlPair(ServiceLoop system, ServiceLoop process, int maxAttachments) =>
            JsonRpcMemoryTransport.CreatePair(maxAttachments, attachment => Copy((OwnedFd)attachment));

        internal override IJsonRpcTransport Accept(ServiceLoop loop, OwnedFd end, int maxAttachments)
        {
            Pair pair = Find(end);
            pair.IsAccepted = true;
            return new Side(pair.Other, maxAttachments, pair.End);
        }

        internal override OwnedFd Duplicate(OwnedFd descriptor) => Copy(descriptor);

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

        private OwnedFd Add(Pair? pair, LogSocket? log = null)
        {
            lock (_gate)
            {
                _entries.Add(++_lastNumber, new Entry(pair, log));
                return OwnedFd.CreateForTesting(_lastNumber, Close);
            }
        }

        /// <summary>As the kernel does for the receiver of a message. Here the copy has the same number.</summary>
        private OwnedFd Copy(OwnedFd descriptor)
        {
            lock (_gate)
            {
                int number = descriptor.DangerousGetRawFd();
                if (!_entries.TryGetValue(number, out Entry? entry)) return OwnedFd.CreateForTesting(number, static _ => 0); // One of the test, and not of a connection.
                entry.Count++;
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
