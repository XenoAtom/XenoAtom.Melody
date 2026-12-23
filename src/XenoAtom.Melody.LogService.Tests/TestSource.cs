// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>A process that sends messages with a number, and System with its copy of the other end.</summary>
internal sealed class TestSource : IDisposable
{
    private const string Text = "number-000000";

    // Encoded once, because logging is slow compared to the socket.
    private static readonly byte[] s_info = Encode(LogLevel.Info), s_error = Encode(LogLevel.Error);

    private readonly OwnedFd _sender;

    internal TestSource()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        // Not blocking, as the kernel log of System.
        (_sender, Receiver) = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.NonBlocking | SocketType.CloExec).ThrowIfError("socketpair");
    }

    /// <summary>The copy of System.</summary>
    internal OwnedFd Receiver { get; }

    /// <summary>How many bytes wait in the socket.</summary>
    internal int WaitingBytes
    {
        get
        {
            using FdLease receiver = Receiver.Borrow();
            return UnixSocket.GetWaitingBytes(receiver.Fd).ThrowIfError("SIOCINQ");
        }
    }

    /// <summary>Copies the socket for a service, as System does.</summary>
    internal OwnedFd Copy()
    {
        using FdLease receiver = Receiver.Borrow();
        return new OwnedFd((int)LinuxIO.Fcntl(receiver.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("fcntl"));
    }

    /// <summary>Creates the packet of the message <c>number-000042</c>.</summary>
    internal static byte[] CreatePacket(int number, LogLevel level = LogLevel.Info, uint lost = 0)
    {
        byte[] packet = [0, 0, 0, 0, .. level == LogLevel.Info ? s_info : s_error];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, lost);
        int start = packet.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Text));
        Assert.IsTrue(number.TryFormat(packet.AsSpan(start + "number-".Length), out _, "D6", CultureInfo.InvariantCulture));
        return packet;
    }

    internal bool TrySend(int number, LogLevel level = LogLevel.Info) => TrySend(CreatePacket(number, level));

    internal bool TrySend(ReadOnlySpan<byte> packet)
    {
        using FdLease sender = _sender.Borrow();
        return UnixSocket.SendMsg(sender.Fd, packet, flags: MsgFlags.DontWait).IsSuccess;
    }

    /// <summary>Sends a packet with a descriptor in it.</summary>
    internal LinuxResult<int> SendDescriptor(ReadOnlySpan<byte> packet)
    {
        using FdLease sender = _sender.Borrow();
        return UnixSocket.SendMsg(sender.Fd, packet, [sender.Fd], MsgFlags.DontWait);
    }

    /// <summary>What a process does at its end.</summary>
    internal void Close() => _sender.Dispose();

    public void Dispose()
    {
        _sender.Dispose();
        Receiver.Dispose();
    }

    private static byte[] Encode(LogLevel level)
    {
        using var log = new TestLog();
        LogManager.GetLogger("test").Log(level, Text);
        return SystemLog.GetRecentRecords();
    }
}
