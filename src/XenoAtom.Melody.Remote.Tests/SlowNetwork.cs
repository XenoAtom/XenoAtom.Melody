// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipelines;
using System.Net.WebSockets;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A network in memory that takes only a few bytes, so a side that does not read holds back the other one at once.</summary>
internal static class SlowNetwork
{
    /// <summary>Creates both ends of a WebSocket.</summary>
    internal static (WebSocket Pc, WebSocket Devlink) CreateWebSockets()
    {
        var options = new PipeOptions(pauseWriterThreshold: 1000, resumeWriterThreshold: 500, useSynchronizationContext: false);
        Pipe toPc = new(options), toDevlink = new(options);
        return (WebSocket.CreateFromStream(new PipeStream(toPc.Reader, toDevlink.Writer), new WebSocketCreationOptions { IsServer = false }),
            WebSocket.CreateFromStream(new PipeStream(toDevlink.Reader, toPc.Writer), new WebSocketCreationOptions { IsServer = true }));
    }

    /// <summary>One side of a connection.</summary>
    private sealed class PipeStream(PipeReader reader, PipeWriter writer) : Stream
    {
        private readonly Stream _reader = reader.AsStream(), _writer = writer.AsStream();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _writer.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reader.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _writer.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            // As a socket does.
            reader.CancelPendingRead();
            writer.CancelPendingFlush();
            _reader.Dispose();
            _writer.Dispose();
        }
    }
}
