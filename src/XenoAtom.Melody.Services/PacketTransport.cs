// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Carries the messages of a connection between two processes: one message is one packet of a <c>SOCK_SEQPACKET</c> socket, and its descriptors travel with it. Only on Linux.
/// </summary>
/// <remarks>
/// It receives on a <see cref="ServiceLoop"/>, so the connection reads there. It can send from any thread.
/// </remarks>
public sealed class PacketTransport : IJsonRpcTransport, IValueTaskSource<JsonRpcMessage?>
{
    private readonly ServiceLoop _loop;
    private readonly LoopShare _share;
    private readonly OwnedFd _socket;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _isDisposed;

    // Only the loop uses these.
    private LoopWatch? _watch;
    private byte[]? _buffer;
    private bool _isWaitingForTurn;

    /// <summary>The send that waits for its turn, or <see langword="null"/>. There is one at a time.</summary>
    private Action? _sender;

    // The receive that waits. It ends on the loop, and the connection goes on right there. After an async method it would go on on the thread pool, because the loop is a SynchronizationContext.
    private readonly Action _onReadable;
    private ManualResetValueTaskSourceCore<JsonRpcMessage?> _received;
    private ConfiguredValueTaskAwaitable<EpollEvents>.ConfiguredValueTaskAwaiter _readable;
    private int _maxBytes;

    /// <summary>Creates a transport.</summary>
    /// <param name="loop">The loop that receives.</param>
    /// <param name="socket">The connected socket. The transport owns it from now on.</param>
    /// <param name="maxAttachments">How many descriptors a message can carry. With 0, the kernel refuses them.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAttachments"/> is negative or above <see cref="UnixSocket.MaxRightsFds"/>.</exception>
    public PacketTransport(ServiceLoop loop, OwnedFd socket, int maxAttachments = 0) : this(new LoopShare(loop), socket, maxAttachments)
    {
    }

    /// <summary>Creates a transport that shares the turns of its loop with the other connections of the same caller.</summary>
    /// <param name="share">The share of the caller.</param>
    /// <param name="socket">The connected socket. The transport owns it from now on.</param>
    /// <param name="maxAttachments">How many descriptors a message can carry. With 0, the kernel refuses them.</param>
    internal PacketTransport(LoopShare share, OwnedFd socket, int maxAttachments)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAttachments);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxAttachments, UnixSocket.MaxRightsFds);
        _loop = share.Loop;
        _share = share;
        _socket = socket;
        _onReadable = OnReadable;
        MaxAttachments = maxAttachments;
        share.ConnectionCount++;
        if (maxAttachments > 0) return;

        // A kernel before Linux 6.16 does not know this. There, a packet with descriptors ends the connection when it is received.
        using FdLease lease = socket.Borrow();
        _ = UnixSocket.SetPassRights(lease.Fd, isAllowed: false);
    }

    /// <inheritdoc />
    public int MaxAttachments { get; }

    /// <inheritdoc />
    /// <remarks>
    /// It tries at once, and waits on the loop only when the socket is full. Then the connection takes turns with the others of its caller: a client can read what has waited on very many connections at once, or close them.
    /// A packet leaves completely or not at all, so a call that could not be sent has certainly not run.
    /// </remarks>
    public ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken)
    {
        // A cancelled call ends while its message still waits here, and its caller can then close the descriptors.
        FdPin[] descriptors = Pin(message.Attachments);
        bool isWaiting = false;
        try
        {
            isWaiting = !TrySend(message.Json.Span, descriptors);
        }
        finally
        {
            if (!isWaiting) Release(descriptors);
        }
        return isWaiting ? WaitAndSendAsync(message.Json, descriptors, cancellationToken) : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>Only <see cref="DisposeAsync"/> or the other side ends a receive that waits, and not the token.</remarks>
    public ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken)
    {
        // The connection can come from another thread: when it starts, and after it has waited for the other side to read its answers.
        bool isOnLoop = _loop.IsCurrent;
        bool isInTurn = isOnLoop && _share.TryUse(this);
        if (isInTurn && TryReceive(maxBytes, out JsonRpcMessage? message)) return new ValueTask<JsonRpcMessage?>(message);

        _received.Reset();
        _maxBytes = maxBytes;
        var received = new ValueTask<JsonRpcMessage?>(this, _received.Version);
        if (isInTurn) WaitUntilReadable();
        else if (isOnLoop) WaitForTurn();
        else if (!_loop.TryPost(static state => ((PacketTransport)state!).Receive(), this, runsAtEnd: true)) _received.SetResult(null);
        return received;
    }

    /// <summary>Closes the connection. The other side still reads what was sent.</summary>
    /// <returns>A task that ends when the socket is closed.</returns>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            // System can have a copy of the socket. The other side should see the end without waiting for it.
            if (_socket.TryBorrow(out FdLease lease))
            {
                using (lease) UnixSocket.Shutdown(lease.Fd, ShutdownHow.ReadWrite);
            }

            if (_loop.IsCurrent || !_loop.TryPost(static state => ((PacketTransport)state!).Close(), this, runsAtEnd: true)) Close();
        }
        return new ValueTask(_closed.Task);
    }

    /// <summary>On the loop, or after its end.</summary>
    private void Close()
    {
        // The connection can still read the last message on another thread, so the buffer does not go back to the loop.
        _buffer = null;
        _watch?.Dispose();
        if (_loop.IsCurrent && _isWaitingForTurn)
        {
            // On another thread, the loop has ended, and it ends the receive itself.
            _isWaitingForTurn = false;
            _received.SetResult(null);
        }
        _socket.Dispose();
        _share.ConnectionCount--;
        if (_loop.IsCurrent) GoOnSending();
        _closed.TrySetResult();
    }

    private bool TrySend(ReadOnlySpan<byte> json, FdPin[] descriptors)
    {
        if (!_socket.TryBorrow(out FdLease socket)) throw CreateNotSent("The connection is closed.");
        using (socket)
        {
            Span<BorrowedFd> borrowed = stackalloc BorrowedFd[descriptors.Length];
            for (int i = 0; i < descriptors.Length; i++) borrowed[i] = descriptors[i].Fd;
            while (true)
            {
                LinuxResult<int> sent = UnixSocket.SendMsg(socket.Fd, json, borrowed, MsgFlags.DontWait);
                if (sent.IsSuccess) return true;
                if (sent.Error == LinuxError.TryAgain) return false;
                if (sent.Error == LinuxError.Interrupted) continue;

                // ECONNRESET is left over from an earlier packet of ours that nobody has read. The reason of the other side is still to be received, as with EPIPE.
                throw sent.Error == LinuxError.BrokenPipe || sent.Error == LinuxError.ConnectionReset || sent.Error == LinuxError.NotConnected
                    ? CreateNotSent("The other side has closed the connection.")
                    : CreateNotSent("The message cannot be sent.", new LinuxException(sent.Error, "sendmsg"));
            }
        }
    }

    private async ValueTask WaitAndSendAsync(ReadOnlyMemory<byte> json, FdPin[] descriptors, CancellationToken cancellationToken)
    {
        try
        {
            await _loop.SwitchAsync();
            do
            {
                await GetWatch().WaitAsync(EpollEvents.Out, cancellationToken).ConfigureAwait(false);
                await new SendTurn(this);
                _share.CountPacket();
            }
            while (!TrySend(json.Span, descriptors));
        }
        catch (InvalidOperationException exception)
        {
            // This side has closed the connection (ObjectDisposedException), or the loop has ended.
            throw CreateNotSent("The connection is closed.", exception);
        }
        finally
        {
            Release(descriptors);
        }
    }

    /// <summary>Keeps descriptors open, also when their owner closes them.</summary>
    private static FdPin[] Pin(IReadOnlyList<IDisposable> attachments)
    {
        if (attachments.Count == 0) return [];
        var pins = new FdPin[attachments.Count];
        try
        {
            for (int i = 0; i < pins.Length; i++)
            {
                pins[i] = (attachments[i] as OwnedFd ?? throw new InvalidOperationException($"Only an {nameof(OwnedFd)} can be sent with a message.")).Pin();
            }
            return pins;
        }
        catch
        {
            Release(pins);
            throw;
        }
    }

    private static void Release(FdPin?[] pins)
    {
        foreach (FdPin? pin in pins) pin?.Dispose();
    }

    /// <summary>Ends the receive that waits, now or when it is the turn of the connection. On the loop.</summary>
    private void Receive()
    {
        if (_share.TryUse(this)) ReceiveInTurn();
        else WaitForTurn();
    }

    /// <summary>For <see cref="LoopShare"/>: the connection can go on.</summary>
    /// <param name="isSender">Whether a send has waited, and not a receive.</param>
    internal void OnTurn(bool isSender)
    {
        // It can be closed meanwhile.
        if (isSender)
        {
            GoOnSending();
        }
        else if (_isWaitingForTurn)
        {
            _isWaitingForTurn = false;
            ReceiveInTurn();
        }
    }

    private void GoOnSending()
    {
        Action? sender = _sender;
        _sender = null;
        sender?.Invoke();
    }

    /// <summary>Ends the receive that waits, or goes on waiting for a packet.</summary>
    private void ReceiveInTurn()
    {
        if (_loop.HasEnded)
        {
            _received.SetResult(null);
            return;
        }

        JsonRpcMessage? message;
        try
        {
            if (!TryReceive(_maxBytes, out message))
            {
                WaitUntilReadable();
                return;
            }
        }
        catch (Exception exception)
        {
            _received.SetException(exception);
            return;
        }

        // The connection goes on in here, and can already begin the next receive.
        _received.SetResult(message);
    }

    /// <summary>Goes on in a later turn, because the caller has used its share of this one. The kernel reports a socket that is readable as long as it is, so nothing is lost meanwhile.</summary>
    private void WaitForTurn()
    {
        ReturnBuffer();
        if (_loop.HasEnded)
        {
            _received.SetResult(null);
            return;
        }
        _isWaitingForTurn = true;
        _share.Enqueue(this, isSender: false);
    }

    /// <summary>A connection that waits has no buffer: all those of a loop share one.</summary>
    private void ReturnBuffer()
    {
        if (_buffer is not null) _loop.ReturnBuffer(_buffer);
        _buffer = null;
    }

    private void WaitUntilReadable()
    {
        ReturnBuffer();
        try
        {
            _readable = GetWatch().WaitAsync(EpollEvents.In | EpollEvents.RdHup).ConfigureAwait(false).GetAwaiter();
        }
        catch (ObjectDisposedException)
        {
            _received.SetResult(null);
            return;
        }
        catch (Exception exception)
        {
            _received.SetException(exception);
            return;
        }
        _readable.UnsafeOnCompleted(_onReadable);
    }

    private void OnReadable()
    {
        try
        {
            _readable.GetResult();
        }
        catch (ObjectDisposedException)
        {
            // This side has closed the connection.
            _received.SetResult(null);
            return;
        }
        Receive();
    }

    /// <summary>Receives a packet if one is there.</summary>
    /// <param name="maxBytes">The largest packet.</param>
    /// <param name="message">The message, or <see langword="null"/> at the end of the connection.</param>
    /// <returns><see langword="false"/> if the socket is empty.</returns>
    private bool TryReceive(int maxBytes, out JsonRpcMessage? message)
    {
        message = null;
        if (Volatile.Read(ref _isDisposed) != 0 || !_socket.TryBorrow(out FdLease socket)) return true;
        using (socket)
        {
            if (_buffer is null || _buffer.Length < maxBytes) _buffer = _loop.RentBuffer(maxBytes);
            LinuxResult<UnixRecvResult> result = UnixSocket.ReceivePacket(socket.Fd, _buffer.AsSpan(0, maxBytes), MaxAttachments);
            if (result.IsError && result.Error == LinuxError.TryAgain) return false;

            // The end counts too: a caller can close very many connections at once, and each end is work.
            _share.CountPacket();
            if (result.IsSuccess)
            {
                UnixRecvResult received = result.Value;
                if (received.BytesReceived == 0)
                {
                    received.Dispose();
                    return true;
                }

                message = new JsonRpcMessage(_buffer.AsMemory(0, received.BytesReceived), received.ReceivedFds);
                return true;
            }

            if (result.Error == LinuxError.MessageTooLong)
            {
                // The kernel reports all of these in the same way.
                throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"A message is larger than {maxBytes} bytes, has more than {MaxAttachments} descriptors, or this process has too many open files.");
            }
            throw new LinuxException(result.Error, "recvmsg");
        }
    }

    private LoopWatch GetWatch()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
        return _watch ??= _loop.Watch(_socket);
    }

    /// <summary>Waits until the caller has something left of its share. On the loop. The code after the <c>await</c> finds out itself when the connection is closed meanwhile.</summary>
    private readonly struct SendTurn(PacketTransport transport) : ICriticalNotifyCompletion
    {
        public SendTurn GetAwaiter() => this;

        // After the end of the loop, nobody would go on with it.
        public bool IsCompleted => transport._loop.HasEnded || transport._share.TryUse(transport);

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            transport._sender = continuation;
            transport._share.Enqueue(transport, isSender: true);
        }
    }

    private static JsonRpcException CreateNotSent(string message, Exception? inner = null) => new(JsonRpcErrorCodes.Unavailable, message, inner);

    JsonRpcMessage? IValueTaskSource<JsonRpcMessage?>.GetResult(short token) => _received.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<JsonRpcMessage?>.GetStatus(short token) => _received.GetStatus(token);

    void IValueTaskSource<JsonRpcMessage?>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _received.OnCompleted(continuation, state, token, flags);
}
