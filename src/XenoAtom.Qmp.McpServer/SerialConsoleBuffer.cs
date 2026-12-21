// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Result of reading from a <see cref="SerialConsoleBuffer"/> starting at a caller-supplied byte cursor.
/// </summary>
/// <param name="Text">The decoded UTF-8 serial console output slice.</param>
/// <param name="Cursor">The effective starting byte offset of <paramref name="Text"/> in the console stream.</param>
/// <param name="NextCursor">The byte offset to pass on the next incremental read.</param>
/// <param name="Truncated"><see langword="true"/> if requested bytes were evicted or an initial partial UTF-8 character was skipped.</param>
/// <param name="DroppedBytes">The number of evicted or skipped bytes between the requested cursor and <paramref name="Cursor"/>.</param>
/// <param name="HasMore"><see langword="true"/> if additional unread bytes remain after <paramref name="NextCursor"/>.</param>
/// <param name="TotalBytesWritten">Total monotonic byte count received since the buffer was created, including bytes removed by clearing.</param>
public sealed record SerialConsoleReadResult(
    string Text,
    long Cursor,
    long NextCursor,
    bool Truncated,
    long DroppedBytes,
    bool HasMore,
    long TotalBytesWritten);

/// <summary>
/// Thread-safe bounded ring buffer for VM serial console output with monotonic byte cursor tracking
/// and explicit truncation reporting.
/// </summary>
public sealed class SerialConsoleBuffer : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _attachmentLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly byte[] _ring;
    private long _totalBytesWritten;
    private long _startOffset;
    private int _writePos;
    private int _count;

    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private Stream? _attachedStream;
    private bool _leaveStreamOpen;
    private volatile bool _isConnected;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SerialConsoleBuffer"/> class.
    /// </summary>
    /// <param name="capacityBytes">Maximum number of recent bytes retained in memory (minimum 256).</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="capacityBytes"/> is less than 256.</exception>
    public SerialConsoleBuffer(int capacityBytes = McpServerConfig.DefaultSerialBufferCapacityBytes)
    {
        if (capacityBytes < 256)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityBytes), capacityBytes, "Serial buffer capacity must be at least 256 bytes.");
        }

        _ring = new byte[capacityBytes];
        _lifetimeToken = _lifetimeCts.Token;
    }

    /// <summary>
    /// Gets the ring buffer capacity in bytes.
    /// </summary>
    public int CapacityBytes => _ring.Length;

    /// <summary>
    /// Gets a value indicating whether an active serial transport stream is currently connected.
    /// </summary>
    public bool IsConnected => _isConnected && Volatile.Read(ref _disposed) == 0;

    /// <summary>
    /// Gets the total monotonic number of bytes written into this buffer.
    /// </summary>
    public long TotalBytesWritten
    {
        get
        {
            lock (_lock)
            {
                return _totalBytesWritten;
            }
        }
    }

    /// <summary>
    /// Connects to a TCP or Unix domain socket serial console endpoint and starts draining output into the ring buffer.
    /// </summary>
    /// <param name="endPoint">The serial endpoint to connect to.</param>
    /// <param name="cancellationToken">A cancellation token for establishing the connection.</param>
    public async Task ConnectAsync(EndPoint endPoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        await _attachmentLock.WaitAsync(connectCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await DetachCoreAsync().ConfigureAwait(false);
            Socket socket = endPoint switch
            {
                UnixDomainSocketEndPoint => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified),
                IPEndPoint ip => new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
                DnsEndPoint => new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
                _ => throw new NotSupportedException($"Unsupported serial endpoint type '{endPoint.GetType().FullName}'."),
            };
            try
            {
                await socket.ConnectAsync(endPoint, connectCts.Token).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                AttachStreamCore(stream, leaveOpen: false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        finally
        {
            _attachmentLock.Release();
        }
    }

    /// <summary>
    /// Attaches an existing readable serial stream and begins draining it into the ring buffer in the background.
    /// </summary>
    /// <param name="stream">The readable serial stream.</param>
    /// <param name="leaveOpen"><see langword="true"/> to leave <paramref name="stream"/> open when detached or disposed.</param>
    /// <exception cref="ArgumentException">Thrown when the stream is not readable.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the buffer is disposed.</exception>
    public async Task AttachStreamAsync(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Serial stream must be readable.", nameof(stream));
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _attachmentLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await DetachCoreAsync().ConfigureAwait(false);
            AttachStreamCore(stream, leaveOpen);
        }
        finally
        {
            _attachmentLock.Release();
        }
    }

    /// <summary>
    /// Detaches any currently attached serial stream without clearing buffered data.
    /// </summary>
    public async Task DetachAsync()
    {
        await _attachmentLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DetachCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _attachmentLock.Release();
        }
    }

    private async Task DetachCoreAsync()
    {
        CancellationTokenSource? cts;
        Task? readerTask;
        Stream? stream;
        bool leaveOpen;

        lock (_lock)
        {
            cts = _readerCts;
            readerTask = _readerTask;
            stream = _attachedStream;
            leaveOpen = _leaveStreamOpen;
            _readerCts = null;
            _readerTask = null;
            _attachedStream = null;
            _isConnected = false;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (stream is not null && !leaveOpen)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore stream close errors during detach.
            }
        }

        if (readerTask is not null)
        {
            try
            {
                await readerTask.ConfigureAwait(false);
            }
            catch
            {
                // Reader handles its own cancellation/EOF.
            }
        }

        cts?.Dispose();
    }

    /// <summary>
    /// Appends raw bytes directly into the bounded ring buffer.
    /// </summary>
    /// <param name="data">The bytes to append.</param>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        lock (_lock)
        {
            int cap = _ring.Length;
            if (data.Length >= cap)
            {
                // Keep only the newest 'cap' bytes.
                data.Slice(data.Length - cap, cap).CopyTo(_ring);
                _totalBytesWritten += data.Length;
                _startOffset = _totalBytesWritten - cap;
                _writePos = 0;
                _count = cap;
                return;
            }

            int firstChunk = Math.Min(data.Length, cap - _writePos);
            data[..firstChunk].CopyTo(_ring.AsSpan(_writePos, firstChunk));
            int remaining = data.Length - firstChunk;
            if (remaining > 0)
            {
                data.Slice(firstChunk, remaining).CopyTo(_ring.AsSpan(0, remaining));
            }

            _writePos = (int)(((long)_writePos + data.Length) % cap);
            _totalBytesWritten += data.Length;
            if (data.Length > cap - _count)
            {
                _count = cap;
                _startOffset = _totalBytesWritten - cap;
            }
            else
            {
                _count += data.Length;
            }
        }
    }

    /// <summary>
    /// Appends UTF-8 encoded text into the bounded ring buffer.
    /// </summary>
    /// <param name="text">The text to append.</param>
    public void AppendText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return;
        }

        Append(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// Clears all buffered serial output while preserving the monotonic byte offset counter.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _startOffset = _totalBytesWritten;
            _writePos = 0;
            _count = 0;
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> starting at the specified monotonic byte <paramref name="cursor"/>.
    /// Incomplete trailing UTF-8 characters are retained for the next read, including at the current stream end.
    /// Use at least four bytes per read to guarantee progress across any complete UTF-8 character.
    /// </summary>
    /// <param name="cursor">The starting byte offset (negative values are clamped to 0).</param>
    /// <param name="maxBytes">The maximum number of bytes to read (must be at least 1).</param>
    /// <returns>A <see cref="SerialConsoleReadResult"/> containing decoded text, updated cursor, and truncation metadata.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxBytes"/> is less than 1.</exception>
    public SerialConsoleReadResult Read(long cursor = 0, int maxBytes = 16384)
    {
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "maxBytes must be at least 1.");
        }

        if (cursor < 0)
        {
            cursor = 0;
        }

        byte[]? copy = null;
        int toRead = 0;
        long effectiveCursor;
        long droppedBytes;
        long totalWritten;

        try
        {
            lock (_lock)
            {
                totalWritten = _totalBytesWritten;

                if (cursor >= totalWritten)
                {
                    return new SerialConsoleReadResult(
                        Text: string.Empty,
                        Cursor: totalWritten,
                        NextCursor: totalWritten,
                        Truncated: false,
                        DroppedBytes: 0,
                        HasMore: false,
                        TotalBytesWritten: totalWritten);
                }

                if (cursor < _startOffset)
                {
                    droppedBytes = _startOffset - cursor;
                    effectiveCursor = _startOffset;
                }
                else
                {
                    droppedBytes = 0;
                    effectiveCursor = cursor;
                }

                int cap = _ring.Length;
                int oldestPos = _writePos - _count;
                if (oldestPos < 0) oldestPos += cap;
                int startDelta = (int)(effectiveCursor - _startOffset);
                int readPos = (int)(((long)oldestPos + startDelta) % cap);
                // A cursor or eviction can start inside a multi-byte character.
                while (effectiveCursor < totalWritten && (_ring[readPos] & 0xC0) == 0x80)
                {
                    effectiveCursor++;
                    droppedBytes++;
                    readPos = (readPos + 1) % cap;
                }
                toRead = (int)Math.Min(totalWritten - effectiveCursor, maxBytes);
                if (toRead > 0)
                {
                    copy = ArrayPool<byte>.Shared.Rent(toRead);

                    int firstChunk = Math.Min(toRead, cap - readPos);
                    Buffer.BlockCopy(_ring, readPos, copy, 0, firstChunk);
                    int remaining = toRead - firstChunk;
                    if (remaining > 0)
                    {
                        Buffer.BlockCopy(_ring, 0, copy, firstChunk, remaining);
                    }
                }
            }

            int validLength = copy is not null ? TrimIncompleteTrailingUtf8(copy.AsSpan(0, toRead)) : 0;

            string text = validLength > 0 ? Encoding.UTF8.GetString(copy!, 0, validLength) : string.Empty;
            long nextCursor = effectiveCursor + validLength;
            return new SerialConsoleReadResult(
                Text: text,
                Cursor: effectiveCursor,
                NextCursor: nextCursor,
                Truncated: droppedBytes > 0,
                DroppedBytes: droppedBytes,
                HasMore: nextCursor < totalWritten,
                TotalBytesWritten: totalWritten);
        }
        finally
        {
            if (copy is not null)
            {
                ArrayPool<byte>.Shared.Return(copy);
            }
        }
    }

    /// <summary>
    /// Detaches and disposes the underlying serial transport stream if owned.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        await DetachAsync().ConfigureAwait(false);
        _lifetimeCts.Dispose();
    }

    private void AttachStreamCore(Stream stream, bool leaveOpen)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var cts = new CancellationTokenSource();
            _attachedStream = stream;
            _leaveStreamOpen = leaveOpen;
            _readerCts = cts;
            _isConnected = true;
            _readerTask = Task.Run(() => DrainStreamAsync(stream, cts.Token));
        }
    }

    private async Task DrainStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, 4096), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                Append(buffer.AsSpan(0, read));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected on detach/dispose.
        }
        catch
        {
            // Stream closed or reset; mark disconnected cleanly.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _isConnected = false;
        }
    }

    private static int TrimIncompleteTrailingUtf8(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf8(data.Slice(offset), out _, out int consumed);
            if (status == OperationStatus.NeedMoreData) return offset;
            offset += Math.Max(1, consumed);
        }

        return data.Length;
    }
}
