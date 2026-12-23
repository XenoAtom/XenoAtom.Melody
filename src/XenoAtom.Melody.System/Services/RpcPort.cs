// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Lets a test on the PC call the services of a VM. Each connection of the PC becomes a socket, and its messages go through as they are. It exists only with <c>melody.dev_channel=1</c>.
/// </summary>
/// <remarks>See <see cref="RpcPortReader"/> for what goes over the port. Everything runs on the loop of the port.</remarks>
internal sealed class RpcPort : IDisposable
{
    private const int MaxConnections = 64;

    /// <summary>How much a connection can hold back when its service does not read. The others go on.</summary>
    private const int MaxQueuedBytes = 1024 * 1024;

    // When nobody is at the other side of the port, the kernel reports this all the time.
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(50);

    private readonly ServiceLoop _loop;
    private readonly OwnedFd _port;
    private readonly Action<string, int, OwnedFd> _open;
    private readonly RpcPortReader _reader = new();
    private readonly SemaphoreSlim _writing = new(1);
    private readonly byte[] _buffer = new byte[RpcPortReader.MaxContentSize];
    private readonly Dictionary<uint, Connection> _connections = [];
    private readonly CancellationTokenSource _stopping = new();
    private LoopWatch? _watch;

    private RpcPort(ServiceLoop loop, OwnedFd port, Action<string, int, OwnedFd> open)
    {
        _loop = loop;
        _port = port;
        _open = open;
    }

    private sealed class Connection(uint number, OwnedFd socket, LoopWatch watch)
    {
        internal uint Number => number;
        internal OwnedFd Socket => socket;
        internal LoopWatch Watch => watch;
        internal Queue<byte[]> Waiting { get; } = [];
        internal int WaitingBytes { get; set; }

        /// <summary>The PC has closed it. What waits still goes to the service.</summary>
        internal bool IsClosing { get; set; }
    }

    /// <summary>Starts to listen.</summary>
    /// <param name="port">The device, without blocking. The port owns it.</param>
    /// <param name="open">Opens a contract with a major version for the PC, and owns the socket. It is called on the loop of the port and must not wait.</param>
    /// <returns>The port.</returns>
    internal static RpcPort Start(OwnedFd port, Action<string, int, OwnedFd> open)
    {
        ServiceLoop loop = ServiceLoop.Start("rpc-port");
        var result = new RpcPort(loop, port, open);
        loop.Post(static state => _ = ((RpcPort)state!).RunAsync(), result);
        return result;
    }

    /// <summary>Ends all connections. From any thread.</summary>
    public void Dispose()
    {
        _stopping.Cancel();
        _loop.Post(static state =>
        {
            var port = (RpcPort)state!;
            port.CloseAll();
            port._watch?.Dispose();
            port._port.Dispose();
            port._loop.Stop();
        }, this);
    }

    private async Task RunAsync()
    {
        try
        {
            _watch = _loop.Watch(_port);

            // System has just started. When the PC has seen connections before, they are gone.
            await WriteAsync(RpcPortFrameKind.Session, 0);
            while (true)
            {
                int count = await ReadAsync(_reader.GetFreeBuffer());
                if (count == 0)
                {
                    CloseAll();
                    _reader.Clear();
                    await Task.Delay(s_retryDelay, _loop.Time, _stopping.Token);
                    continue;
                }

                _reader.Advance(count);
                while (_reader.TryRead(out RpcPortFrame frame)) await HandleAsync(frame);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleAsync(RpcPortFrame frame)
    {
        switch (frame.Kind)
        {
            case RpcPortFrameKind.Session:
                CloseAll();
                await WriteAsync(RpcPortFrameKind.Session, frame.Number);
                break;
            case RpcPortFrameKind.Open:
                if (!TryOpen(frame.Number, Encoding.UTF8.GetString(frame.Content.Span))) await WriteAsync(RpcPortFrameKind.Close, frame.Number);
                break;
            case RpcPortFrameKind.Message when _connections.TryGetValue(frame.Number, out Connection? connection) && !connection.IsClosing:
                if (!TrySend(connection, frame.Content.Span))
                {
                    Close(connection);
                    await WriteAsync(RpcPortFrameKind.Close, frame.Number);
                }
                break;
            case RpcPortFrameKind.Close when _connections.TryGetValue(frame.Number, out Connection? connection):
                connection.IsClosing = true;
                if (connection.Waiting.Count == 0) Close(connection);
                break;
        }
    }

    private bool TryOpen(uint number, string name)
    {
        string[] parts = name.Split(' ');
        if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int major) || _connections.Count >= MaxConnections || _connections.ContainsKey(number)) return false;
        if (!UnixSocket.SocketPair().TryGetValue(out (OwnedFd First, OwnedFd Second) pair)) return false;

        using (FdLease socket = pair.First.Borrow()) _ = UnixSocket.SetPassRights(socket.Fd, isAllowed: false);
        var connection = new Connection(number, pair.First, _loop.Watch(pair.First));
        _connections.Add(number, connection);
        _ = ReceiveAsync(connection);
        _open(parts[0], major, pair.Second);
        return true;
    }

    /// <summary>From the PC to the service.</summary>
    /// <returns><see langword="false"/> when the service reads too slowly. When it has ended, <see cref="ReceiveAsync"/> finds out.</returns>
    private bool TrySend(Connection connection, ReadOnlySpan<byte> message)
    {
        if (connection.Waiting.Count == 0 && TrySendNow(connection, message)) return true;
        if (connection.WaitingBytes + message.Length > MaxQueuedBytes) return false;
        connection.Waiting.Enqueue(message.ToArray());
        connection.WaitingBytes += message.Length;
        if (connection.Waiting.Count == 1) _ = SendWaitingAsync(connection);
        return true;
    }

    /// <returns><see langword="false"/> when the socket is full.</returns>
    private static bool TrySendNow(Connection connection, ReadOnlySpan<byte> message)
    {
        using FdLease socket = connection.Socket.Borrow();
        while (true)
        {
            LinuxResult<int> sent = UnixSocket.SendMsg(socket.Fd, message, flags: MsgFlags.DontWait);
            if (sent.IsSuccess || (sent.Error != LinuxError.TryAgain && sent.Error != LinuxError.Interrupted)) return true;
            if (sent.Error == LinuxError.TryAgain) return false;
        }
    }

    private async Task SendWaitingAsync(Connection connection)
    {
        try
        {
            while (connection.Waiting.TryPeek(out byte[]? message))
            {
                if (!TrySendNow(connection, message))
                {
                    await connection.Watch.WaitAsync(EpollEvents.Out);
                    continue;
                }
                connection.Waiting.Dequeue();
                connection.WaitingBytes -= message.Length;
            }
            if (connection.IsClosing) Close(connection);
        }
        catch (ObjectDisposedException)
        {
            // The connection was closed.
        }
    }

    /// <summary>From the service to the PC.</summary>
    private async Task ReceiveAsync(Connection connection)
    {
        try
        {
            while (true)
            {
                int count = Receive(connection);
                if (count == 0) break;
                if (count > 0) await WriteAsync(RpcPortFrameKind.Message, connection.Number, _buffer.AsMemory(0, count));
                else await connection.Watch.WaitAsync(EpollEvents.In | EpollEvents.RdHup);
            }
            Close(connection);
            await WriteAsync(RpcPortFrameKind.Close, connection.Number);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // The connection or the port was closed.
        }
    }

    /// <returns>The size of the message in the buffer, 0 at the end, or -1 when there is none.</returns>
    private int Receive(Connection connection)
    {
        using FdLease socket = connection.Socket.Borrow();
        while (true)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.RecvMsg(socket.Fd, _buffer, maxFds: 0, MsgFlags.DontWait);
            if (result.IsSuccess)
            {
                using UnixRecvResult message = result.Value;
                return message.BytesReceived;
            }
            if (result.Error == LinuxError.TryAgain) return -1;

            // The kernel tells once that the service has not read everything, and then gives what the service has sent before.
            if (result.Error != LinuxError.ConnectionReset && result.Error != LinuxError.Interrupted) return 0;
        }
    }

    private void Close(Connection connection)
    {
        if (!_connections.Remove(connection.Number)) return;
        connection.Watch.Dispose();
        using (FdLease socket = connection.Socket.Borrow()) UnixSocket.Shutdown(socket.Fd, ShutdownHow.ReadWrite);
        connection.Socket.Dispose();
    }

    private void CloseAll()
    {
        foreach (Connection connection in _connections.Values.ToArray()) Close(connection);
    }

    private async ValueTask<int> ReadAsync(Memory<byte> buffer)
    {
        while (true)
        {
            LinuxResult<int> result = Read(buffer.Span);
            if (result.IsSuccess) return result.Value;
            if (result.Error == LinuxError.TryAgain) await _watch!.WaitAsync(EpollEvents.In);
            else if (result.Error != LinuxError.Interrupted) return 0;
        }
    }

    private LinuxResult<int> Read(Span<byte> buffer)
    {
        using FdLease port = _port.Borrow();
        return LinuxIO.Read(port.Fd, buffer);
    }

    private LinuxResult<int> Write(ReadOnlySpan<byte> bytes)
    {
        using FdLease port = _port.Borrow();
        return LinuxIO.Write(port.Fd, bytes);
    }

    private async Task WriteAsync(RpcPortFrameKind kind, uint number, ReadOnlyMemory<byte> content = default)
    {
        // Now, because the buffer of the content is shared.
        ReadOnlyMemory<byte> frame = RpcPortReader.Encode(kind, number, content.Span);
        await _writing.WaitAsync(_stopping.Token);
        try
        {
            while (!frame.IsEmpty)
            {
                LinuxResult<int> written = Write(frame.Span);
                if (written.IsSuccess) frame = frame[written.Value..];
                else if (written.Error == LinuxError.Interrupted) continue;
                else if (written.Error != LinuxError.TryAgain || (await _watch!.WaitAsync(EpollEvents.Out) & EpollEvents.Hup) != 0) await Task.Delay(s_retryDelay, _loop.Time, _stopping.Token);
            }
        }
        finally
        {
            _writing.Release();
        }
    }
}
