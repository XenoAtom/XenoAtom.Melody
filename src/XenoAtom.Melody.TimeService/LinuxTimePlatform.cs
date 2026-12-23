// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Time;

namespace XenoAtom.Melody.TimeService;

/// <summary>The clock of the kernel, its sockets, and a file in memory of which System holds a copy.</summary>
internal sealed class LinuxTimePlatform(ServiceContext context) : ITimePlatform, IDisposable
{
    private const string KeptName = "time";

    // Always the whole file, so that one write replaces all of it.
    private const int KeptSize = 4096;

    private readonly Dictionary<string, Task<IPAddress[]>> _lookups = [];
    private OwnedFd? _kept;

    public LinuxResult SetClock(DateTimeOffset time) => SystemClock.Set(time);

    public LinuxResult AdjustClock(TimeSpan offset, TimeSpan maxError) => SystemClock.Adjust(offset, maxError);

    public byte[]? ReadKept()
    {
        _kept ??= context.TakeDescriptor(KeptName);
        if (_kept is null) return null;
        byte[] content = new byte[KeptSize];
        using FdLease lease = _kept.Borrow();
        int length = LinuxIO.PRead(lease.Fd, content, 0).ThrowIfError("pread");
        return content.AsSpan(0, length).TrimEnd((byte)' ').ToArray();
    }

    public async Task KeepAsync(ReadOnlyMemory<byte> content)
    {
        // The copy of System is the same file, so it sees each later write.
        if (_kept is not null)
        {
            Write(_kept, content.Span);
            return;
        }

        OwnedFd file = MemFd.Create("time"u8).ThrowIfError("memfd_create");
        try
        {
            Write(file, content.Span);
            await context.KeepAsync(KeptName, file, context.Stopping);
        }
        catch
        {
            // The next change tries it again.
            file.Dispose();
            throw;
        }

        // Another call can have done the same meanwhile. System holds the file that was sent last, which is also the last one here.
        _kept?.Dispose();
        _kept = file;
    }

    private static void Write(OwnedFd file, ReadOnlySpan<byte> content)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(content.Length, KeptSize);
        byte[] page = new byte[KeptSize];
        page.AsSpan().Fill((byte)' ');
        content.CopyTo(page);
        using FdLease lease = file.Borrow();
        LinuxIO.PWrite(lease.Fd, page, 0).ThrowIfError("pwrite");
    }

    /// <summary>Gets what finds the addresses of a name. A test replaces it.</summary>
    internal Func<string, IPAddress[]> Lookup { get; init; } = Dns.GetHostAddresses;

    // The function of the C library blocks its thread until all name servers have answered or the time is over. Whoever asks again meanwhile gets the same answer: otherwise a network
    // that comes and goes would block more and more threads.
    public Task<IPAddress[]> FindAddressesAsync(string host)
    {
        if (!_lookups.TryGetValue(host, out Task<IPAddress[]>? lookup) || lookup.IsCompleted) _lookups[host] = lookup = Task.Run(() => Lookup(host));
        return lookup;
    }

    public ITimeConnection Connect(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // It sends nothing. The kernel chooses a random port, and drops what comes from another address.
            socket.Connect(address, port);
            return new Connection(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _kept?.Dispose();

    private sealed class Connection(Socket socket) : ITimeConnection
    {
        public async Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken) => await socket.SendAsync(packet, SocketFlags.None, cancellationToken);

        public async Task<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) => await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

        public void Dispose() => socket.Dispose();
    }
}
