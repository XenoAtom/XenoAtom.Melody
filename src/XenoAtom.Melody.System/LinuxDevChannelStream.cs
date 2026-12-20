// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.SystemHost;

// Character devices do not offer FileStream's regular-file asynchronous cancellation
// guarantees. O_NONBLOCK plus bounded, cancellable retry keeps idle reads from
// holding teardown (and DRM master) indefinitely.
internal sealed class LinuxDevChannelStream : Stream
{
    private readonly OwnedFd _fd;
    private readonly Func<BorrowedFd, Memory<byte>, LinuxResult<int>> _read;
    private readonly Func<BorrowedFd, ReadOnlyMemory<byte>, LinuxResult<int>> _write;
    private int _disposed;

    internal LinuxDevChannelStream(OwnedFd fd,
        Func<BorrowedFd, Memory<byte>, LinuxResult<int>>? read = null,
        Func<BorrowedFd, ReadOnlyMemory<byte>, LinuxResult<int>>? write = null)
    {
        _fd = fd;
        _read = read ?? (static (handle, buffer) => LinuxIO.Read(handle, buffer.Span));
        _write = write ?? (static (handle, buffer) => LinuxIO.Write(handle, buffer.Span));
    }

    internal static LinuxDevChannelStream Open(string path)
    {
        // The supervisor-supplied /dev/virtio-ports name is normally a symlink.
        // Permit that trusted alias, but not procfs-style magic links.
        var how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking,
            resolve: ResolveFlags.NoMagicLinks);
        OwnedFd fd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how)
            .ThrowIfError("open nonblocking development channel");
        try { return new LinuxDevChannelStream(fd); }
        catch { fd.Dispose(); throw; }
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanWrite => CanRead;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfClosedOrCanceled(cancellationToken);
        if (buffer.IsEmpty) return 0;
        using var pin = _fd.Pin();
        while (true)
        {
            ThrowIfClosedOrCanceled(cancellationToken);
            LinuxResult<int> result = _read(pin.Fd, buffer);
            if (result.IsSuccess) return result.Value;
            if (result.Error != LinuxError.TryAgain && result.Error != LinuxError.Interrupted)
                throw new LinuxException(result.Error, "read development channel");
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfClosedOrCanceled(cancellationToken);
        using var pin = _fd.Pin();
        while (!buffer.IsEmpty)
        {
            ThrowIfClosedOrCanceled(cancellationToken);
            LinuxResult<int> result = _write(pin.Fd, buffer);
            if (result.IsSuccess)
            {
                if (result.Value <= 0) throw new IOException("Development-channel write made no progress.");
                buffer = buffer[result.Value..];
                continue;
            }
            if (result.Error != LinuxError.TryAgain && result.Error != LinuxError.Interrupted)
                throw new LinuxException(result.Error, "write development channel");
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    // Writes complete only after every byte has reached the device; there is no
    // managed output buffer. fsync is not a character-device response flush.
    public override void Flush() => ThrowIfClosedOrCanceled(CancellationToken.None);
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfClosedOrCanceled(cancellationToken);
        return Task.CompletedTask;
    }

    private void ThrowIfClosedOrCanceled(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) _fd.Dispose();
        base.Dispose(disposing);
    }
}
