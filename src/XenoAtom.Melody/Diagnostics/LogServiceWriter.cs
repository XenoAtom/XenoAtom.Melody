// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Globalization;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Sends the messages from <see cref="LogLevel.Info"/> to the log service, which stores them.
/// </summary>
/// <remarks>
/// It never waits for the service. Messages wait in the socket while the service starts or restarts. When the socket is full, a
/// message is lost, and the next one that fits tells how many were.
/// </remarks>
public sealed class LogServiceWriter : LogWriter
{
    /// <summary>The environment variable with the number of the descriptor inherited from the process that started this one.</summary>
    public const string SocketEnvironmentVariable = "MELODY_LOG_FD";

    private readonly Lock _lock = new();
    private readonly byte[] _packet = new byte[LogServiceProtocol.MaxPacketSize];
    private readonly OwnedFd _socket;
    private uint _lost;

    /// <summary>Initializes a writer that owns <paramref name="socket"/>.</summary>
    /// <param name="socket">The sending end of the socket pair of this process.</param>
    /// <exception cref="ArgumentNullException"><paramref name="socket"/> is null.</exception>
    public LogServiceWriter(OwnedFd socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _socket = socket;
        MinimumLevel = LogLevel.Info;
    }

    /// <summary>
    /// Creates a writer for the descriptor that <see cref="SocketEnvironmentVariable"/> names. A program that this process starts does not get the descriptor.
    /// </summary>
    /// <returns>The writer, or <see langword="null"/> if this process got no descriptor.</returns>
    /// <exception cref="LinuxException">The kernel refused to keep the descriptor from other programs.</exception>
    public static LogServiceWriter? FromEnvironment()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget ||
            !int.TryParse(Environment.GetEnvironmentVariable(SocketEnvironmentVariable), NumberStyles.None, CultureInfo.InvariantCulture, out int fd) || fd <= 2)
        {
            return null;
        }

        // Such a program could write messages in the name of this process.
        LinuxIO.CloseRange((uint)fd, (uint)fd, CloseRangeFlags.CloExec).ThrowIfError("close_range");
        return new LogServiceWriter(new OwnedFd(fd));
    }

    /// <inheritdoc />
    public override void Dispose() => _socket.Dispose();

    /// <inheritdoc />
    protected override void Log(LogMessage logMessage)
    {
        lock (_lock)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_packet, _lost);
            bool sent = LogRecord.TryEncodeTruncated(logMessage, _packet.AsSpan(LogServiceProtocol.HeaderSize), out int length) &&
                TrySend(_packet.AsSpan(0, LogServiceProtocol.HeaderSize + length));
            if (sent) _lost = 0;
            else if (_lost < uint.MaxValue) _lost++;
        }
    }

    private bool TrySend(ReadOnlySpan<byte> packet)
    {
        if (!_socket.TryBorrow(out FdLease lease)) return false;
        using (lease)
        {
            return UnixSocket.SendMsg(lease.Fd, packet, flags: MsgFlags.DontWait).IsSuccess;
        }
    }
}
