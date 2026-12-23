// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// The connection of the kernel for one core dump: the request and acknowledge protocol of <c>include/uapi/linux/coredump.h</c>,
/// then the bytes of the core dump. All socket reads share one deadline.
/// </summary>
internal sealed class CoreDumpStream : Stream
{
    private const int MaxRequestBytes = 4096;

    private readonly BorrowedFd _connection;
    private readonly TimeSpan _timeout;
    private readonly long _start;
    private long _position;

    /// <summary>Initializes a stream over a non-blocking socket, which the caller keeps.</summary>
    internal CoreDumpStream(BorrowedFd connection, long start, TimeSpan timeout)
    {
        _connection = connection;
        _start = start;
        _timeout = timeout;
    }

    /// <summary>Answers the request of the kernel with <paramref name="mode"/>.</summary>
    /// <exception cref="IOException">The process was killed, or the kernel does not support or accept the mode.</exception>
    /// <exception cref="TimeoutException">The time limit elapsed.</exception>
    internal void Accept(CoreDumpMode mode)
    {
        CoreDumpRequest request = default;
        ReceiveExactly(MemoryMarshal.AsBytes(new Span<CoreDumpRequest>(ref request)));
        int known = Marshal.SizeOf<CoreDumpRequest>();
        if (request.Size < known || request.Size > MaxRequestBytes || request.AckSize < Marshal.SizeOf<CoreDumpAck>() || (request.Mask & mode) != mode)
        {
            throw new IOException($"Unsupported coredump request (size={request.Size}, ack={request.AckSize}, mask={request.Mask}).");
        }

        // The fields of a later kernel.
        ReceiveExactly(new byte[(int)request.Size - known]);

        var ack = new CoreDumpAck { Size = (uint)Marshal.SizeOf<CoreDumpAck>(), Mask = mode };
        int sent = UnixSocket.SendMsg(_connection, MemoryMarshal.AsBytes(new ReadOnlySpan<CoreDumpAck>(in ack))).ThrowIfError("answer a coredump request");
        if (sent != Marshal.SizeOf<CoreDumpAck>()) throw new IOException("The answer to a coredump request was not sent whole.");

        CoreDumpMark mark = default;
        ReceiveExactly(MemoryMarshal.AsBytes(new Span<CoreDumpMark>(ref mark)));
        if (mark != CoreDumpMark.Accepted) throw new IOException($"The kernel refused the answer to a coredump request ({mark}).");
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        int count = Receive(buffer);
        _position += count;
        return count;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    private void ReceiveExactly(Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int count = Receive(buffer);
            if (count == 0) throw new EndOfStreamException("The process ended before its core dump.");
            buffer = buffer[count..];
        }
    }

    private int Receive(Span<byte> buffer)
    {
        while (true)
        {
            TimeSpan remaining = _timeout - Stopwatch.GetElapsedTime(_start);
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("the core dump reached its time limit");

            LinuxResult<int> read = LinuxIO.Read(_connection, buffer);
            if (read.IsSuccess) return read.Value;
            if (read.Error == LinuxError.Interrupted) continue;
            if (read.Error != LinuxError.TryAgain) throw new LinuxException(read.Error, "read a core dump");

            var poll = new PollFd(_connection, PollEvents.In);
            LinuxResult<int> polled = Poll.Wait(new Span<PollFd>(ref poll), remaining);
            if (polled.IsError && polled.Error != LinuxError.Interrupted) throw new LinuxException(polled.Error, "wait for a core dump");
        }
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <summary>Gets the number of bytes of the core dump received so far.</summary>
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
