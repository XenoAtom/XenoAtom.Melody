// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Tests;

/// <summary>The receive side of the uevent socket: what waits in its queue, in order. One thread can send while another one receives.</summary>
internal sealed class FakeUeventKernel
{
    private readonly Lock _gate = new();
    private readonly Queue<(byte[]? Message, LinuxError Error, uint SenderPid)> _queue = new();
    private int _sequence;

    public ManualTimeProvider Time { get; } = new();

    /// <summary>Gets or sets whether messages are lost and sent faster than they are read.</summary>
    public bool Flood { get; set; }

    /// <summary>Gets or sets the time that passes while a message is read.</summary>
    public TimeSpan ReceiveTime { get; set; }

    public int Received { get; private set; }

    public int Waiting
    {
        get
        {
            lock (_gate) return _queue.Count;
        }
    }

    public UeventMonitor CreateMonitor(out List<LinuxError> losses)
    {
        var monitor = new UeventMonitor(Receive, Time);
        var seen = losses = [];
        monitor.EventsLost += seen.Add;
        return monitor;
    }

    public void Send(string action, string devPath, string? devName, int major = 1, int minor = 1, string subsystem = "input", string? modalias = null)
    {
        string node = devName is null ? "" : $"DEVNAME={devName}\0MAJOR={major}\0MINOR={minor}\0";
        string alias = modalias is null ? "" : $"MODALIAS={modalias}\0";
        Send(Encoding.UTF8.GetBytes($"{action}@{devPath}\0ACTION={action}\0DEVPATH={devPath}\0SUBSYSTEM={subsystem}\0{node}{alias}SEQNUM={++_sequence}\0"));
    }

    public void Send(byte[] message, uint senderPid = 0) => Enqueue(message, LinuxError.None, senderPid);

    public void SendTooLong(uint senderPid = 0) => Send(new byte[100_000], senderPid);

    public void Fail(LinuxError error) => Enqueue(null, error, 0);

    public LinuxResult<int> Receive(Span<byte> buffer, out SockAddrNl sender)
    {
        sender = default;
        Received++;
        Time.Advance(ReceiveTime);
        if (Flood)
        {
            if (Received % 100 == 1) return LinuxError.NoBufferSpace;
            Send("change", "/devices/flood", "flood");
        }

        (byte[]? Message, LinuxError Error, uint SenderPid) next;
        lock (_gate)
        {
            if (!_queue.TryDequeue(out next)) return LinuxError.TryAgain;
        }

        if (next.Message is null) return next.Error;
        sender.Family = (ushort)SocketDomain.Netlink;
        sender.Pid = next.SenderPid;
        if (next.Message.Length > buffer.Length) return LinuxError.MessageTooLong;
        next.Message.CopyTo(buffer);
        return LinuxResult<int>.Success(next.Message.Length);
    }

    /// <summary>Waits until a message or an error waits, as a poll of the socket.</summary>
    public async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        while (Waiting == 0) await Task.Delay(1, cancellationToken);
    }

    private void Enqueue(byte[]? message, LinuxError error, uint senderPid)
    {
        lock (_gate) _queue.Enqueue((message, error, senderPid));
    }
}

/// <summary>A clock that only the test moves.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
}
