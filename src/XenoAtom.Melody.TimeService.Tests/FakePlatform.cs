// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using XenoAtom.Linux;

namespace XenoAtom.Melody.TimeService.Tests;

/// <summary>The kernel and the network of a test. It stays when the service starts again, as they do.</summary>
internal sealed class FakePlatform(MachineClock clock) : ITimePlatform
{
    /// <summary>Gets the servers, by their address.</summary>
    internal ConcurrentDictionary<string, FakeServer> Servers { get; } = [];

    /// <summary>Gets the addresses of the names. The service waits for ever for a name that is not here.</summary>
    internal ConcurrentDictionary<string, string[]> Names { get; } = [];

    /// <summary>Gets what the service has done to the clock.</summary>
    internal ConcurrentQueue<string> Changes { get; } = [];

    internal ConcurrentQueue<TimeSpan> MaxErrors { get; } = [];

    internal byte[]? Kept { get; set; }

    internal LinuxError ClockError { get; set; }

    internal bool IsKeepBroken { get; set; }

    /// <summary>Adds a server whose time is the given one now.</summary>
    internal FakeServer AddServer(string address, DateTimeOffset time) => Servers[address] = new FakeServer(clock) { Now = time };

    public LinuxResult SetClock(DateTimeOffset time)
    {
        if (ClockError != default) return ClockError;
        if (time.Year > 2200) return LinuxError.InvalidArgument;
        clock.Set(time);
        Changes.Enqueue("set");
        return LinuxResult.Success;
    }

    public LinuxResult AdjustClock(TimeSpan offset, TimeSpan maxError)
    {
        if (ClockError != default) return ClockError;
        clock.Add(offset);
        Changes.Enqueue($"adjust {offset.TotalMilliseconds:0}");
        MaxErrors.Enqueue(maxError);
        return LinuxResult.Success;
    }

    public byte[]? ReadKept() => Kept;

    public Task KeepAsync(byte[] content)
    {
        if (IsKeepBroken) throw new LinuxException(LinuxError.IOError, "memfd_create");
        Kept = content;
        return Task.CompletedTask;
    }

    public Task<IPAddress[]> FindAddressesAsync(string host)
    {
        if (!Names.TryGetValue(host, out string[]? addresses)) return new TaskCompletionSource<IPAddress[]>().Task;
        return addresses.Length == 0 ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)) : Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());
    }

    public ITimeConnection Connect(IPAddress address, int port) =>
        Servers.TryGetValue(address.ToString(), out FakeServer? server) ? server.Connect() : throw new SocketException((int)SocketError.NetworkUnreachable);
}

/// <summary>A time server without a network.</summary>
internal sealed class FakeServer(MachineClock clock)
{
    /// <summary>Gets when a question came.</summary>
    internal ConcurrentQueue<TimeSpan> Questions { get; } = [];

    /// <summary>Gets or sets the time of the server. It goes on with the clock of the test, and not when the service sets the clock of the machine.</summary>
    internal DateTimeOffset Now
    {
        get => field + clock.Uptime;
        set => field = value - clock.Uptime;
    }

    /// <summary>Gets or sets how long an answer needs.</summary>
    internal TimeSpan Way { get; set; }

    /// <summary>Gets or sets the packets for a question. The default is one right answer.</summary>
    internal Func<Answer, IEnumerable<byte[]>> Reply { get; set; } = answer => [answer.ToPacket()];

    /// <summary>Gets or sets whether the computer has no time server.</summary>
    internal bool IsPortClosed { get; set; }

    internal ITimeConnection Connect() => new Connection(this, clock);

    private sealed class Connection(FakeServer server, MachineClock clock) : ITimeConnection
    {
        private readonly Channel<byte[]?> _packets = Channel.CreateUnbounded<byte[]?>();

        public Task SendAsync(byte[] packet, CancellationToken cancellationToken)
        {
            server.Questions.Enqueue(clock.Uptime);
            if (server.IsPortClosed)
            {
                _packets.Writer.TryWrite(null);
                return Task.CompletedTask;
            }
            ulong now = Answer.ToNtp(server.Now + server.Way / 2);
            byte[][] packets = [.. server.Reply(new Answer { Origin = Answer.GetRandom(packet), Received = now, Transmitted = now })];
            if (server.Way == TimeSpan.Zero) Deliver();
            else clock.CreateTimer(_ => Deliver(), null, server.Way, Timeout.InfiniteTimeSpan);
            return Task.CompletedTask;

            void Deliver()
            {
                foreach (byte[] reply in packets) _packets.Writer.TryWrite(reply);
            }
        }

        public async Task<int> ReceiveAsync(byte[] buffer, CancellationToken cancellationToken)
        {
            byte[] packet = await _packets.Reader.ReadAsync(cancellationToken) ?? throw new SocketException((int)SocketError.ConnectionRefused);
            int length = Math.Min(packet.Length, buffer.Length);
            packet.AsSpan(0, length).CopyTo(buffer);
            return length;
        }

        public void Dispose() => _packets.Writer.TryComplete();
    }
}
