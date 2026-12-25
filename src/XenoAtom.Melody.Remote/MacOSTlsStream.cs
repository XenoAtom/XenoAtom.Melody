// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace XenoAtom.Melody.Remote;

/// <summary>
/// A connection with TLS 1.3 on macOS, which ends without a crash of the process and leaves no open file. .NET 11 can do only one of both (https://github.com/dotnet/runtime/issues/139655):
/// <list type="bullet">
/// <item>To dispose the <see cref="SslStream"/> frees a handle that a pending callback of the framework Network still uses. To shut it down while a read waits and the machine sends completes this read
/// twice. Both end the process.</item>
/// <item>To close only the socket leaves the connection of the framework open. After some hundred connections, no new one gets through.</item>
/// </list>
/// So the end closes the socket, which ends all reads and writes. The last one of them shuts the stream down, and nothing disposes it: some memory stays until the process ends. .NET 12 waits for the
/// callbacks: remove this class then.
/// </summary>
/// <param name="stream">The stream after its handshake.</param>
/// <param name="socket">The socket below it.</param>
internal sealed class MacOSTlsStream(SslStream stream, Socket socket) : Stream
{
    // The reads and writes that have not returned, and one more until the stream is disposed.
    private int _uses = 1;
    private int _isDisposed;

    public override bool CanRead => stream.CanRead;

    public override bool CanWrite => stream.CanWrite;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Ends TLS on macOS, when nothing reads or writes any more.</summary>
    /// <param name="stream">The stream. It is disposed when that is safe: after a handshake that has failed, because no callback of a read or a write can be pending, and with TLS 1.2, for which .NET does
    /// not use the framework Network.</param>
    internal static void End(SslStream stream)
    {
        if (stream is { IsAuthenticated: true, SslProtocol: SslProtocols.Tls13 }) _ = stream.ShutdownAsync(); // It has cancelled the connection when it returns.
        else stream.Dispose();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        BeginUse();
        try
        {
            return stream.Read(buffer, offset, count);
        }
        finally
        {
            EndUse();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        BeginUse();
        try
        {
            return await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndUse();
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        BeginUse();
        try
        {
            stream.Write(buffer, offset, count);
        }
        finally
        {
            EndUse();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        BeginUse();
        try
        {
            await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndUse();
        }
    }

    // SslStream has nothing to flush: a write goes to the socket at once.
    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            socket.Dispose();
            EndUse();
        }
        base.Dispose(disposing);
    }

    private void BeginUse()
    {
        for (int uses = Volatile.Read(ref _uses); ;)
        {
            ObjectDisposedException.ThrowIf(uses == 0, this);
            int found = Interlocked.CompareExchange(ref _uses, uses + 1, uses);
            if (found == uses) return;
            uses = found;
        }
    }

    private void EndUse()
    {
        if (Interlocked.Decrement(ref _uses) == 0) End(stream);
    }
}
