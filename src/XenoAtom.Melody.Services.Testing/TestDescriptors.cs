// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>
/// The descriptors of a machine without a kernel. A connection between two services is a pair of transports in memory, and one of them travels as a descriptor with a number that no kernel knows.
/// </summary>
internal sealed class TestDescriptors
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, Entry> _entries = [];

    // Far above what a kernel gives out.
    private int _lastNumber = 1_000_000_000;

    private sealed class Entry(IJsonRpcTransport transport)
    {
        internal IJsonRpcTransport? Transport = transport;
        internal int Count;
    }

    /// <summary>Creates a connection.</summary>
    /// <returns>One side, and a descriptor for the other one. When all its copies are closed and nobody has taken it, the connection ends, as with a socket.</returns>
    internal (IJsonRpcTransport Own, OwnedFd Other) CreatePair(int maxAttachments)
    {
        (IJsonRpcTransport own, IJsonRpcTransport other) = JsonRpcMemoryTransport.CreatePair(maxAttachments, Copy);
        return (own, CreateDescriptor(new Entry(other)));
    }

    /// <summary>Opens the connection behind a descriptor, and closes the descriptor.</summary>
    internal IJsonRpcTransport Take(OwnedFd descriptor)
    {
        using (descriptor)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(descriptor.DangerousGetRawFd(), out Entry? entry) && entry.Transport is { } transport)
                {
                    entry.Transport = null;
                    return transport;
                }
            }
        }
        throw new InvalidOperationException("The descriptor is not a connection, or somebody has already taken it.");
    }

    /// <summary>Makes the copy that the receiver of a message gets.</summary>
    internal OwnedFd Copy(OwnedFd descriptor)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(descriptor.DangerousGetRawFd(), out Entry? entry)) return CreateDescriptor(entry);
        }

        // One that the test has made. Without a kernel, the copy has the same number, and its end changes nothing.
        using FdLease lease = descriptor.Borrow();
        return LinuxRuntimeInfo.IsSupportedLinuxTarget
            ? new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("fcntl"))
            : OwnedFd.CreateForTesting(lease.RawFd, static _ => 0);
    }

    private IDisposable Copy(IDisposable attachment) => Copy((OwnedFd)attachment);

    private OwnedFd CreateDescriptor(Entry entry)
    {
        lock (_gate)
        {
            int number = ++_lastNumber;
            entry.Count++;
            _entries.Add(number, entry);
            return OwnedFd.CreateForTesting(number, Close);
        }
    }

    private int Close(int number)
    {
        IJsonRpcTransport? transport = null;
        lock (_gate)
        {
            if (_entries.Remove(number, out Entry? entry) && --entry.Count == 0) transport = entry.Transport;
        }

        // It never waits: a transport in memory closes at once.
        _ = transport?.DisposeAsync();
        return 0;
    }
}
