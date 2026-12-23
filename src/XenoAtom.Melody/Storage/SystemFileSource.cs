// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Three open files as the source of an update, such as those that another process has sent over a socket.
/// </summary>
/// <remarks>
/// The other process still has these files. It can change their content and their length at any time, and it shares the position of each
/// descriptor. So every read says where it starts, and nobody asks for a length. Whether the content is right is only known when
/// <see cref="SystemCopies.WriteOtherAsync"/> has read it back from the disk.
/// </remarks>
public sealed class SystemFileSource : ISystemImageSource, IDisposable
{
    private readonly SafeFileHandle _os;
    private readonly SafeFileHandle _kernel;
    private readonly SafeFileHandle _initramfs;

    /// <summary>
    /// Creates a source. It closes the files when it is disposed, but not when this constructor fails.
    /// </summary>
    /// <param name="image">The description of the files, with the kernel command line.</param>
    /// <param name="os">The read-only image, open to read.</param>
    /// <param name="kernel">The kernel, open to read.</param>
    /// <param name="initramfs">The initramfs, open to read.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">A descriptor is not a file, but for example a pipe, which could keep the update waiting for ever.</exception>
    public SystemFileSource(SystemImageInfo image, SafeFileHandle os, SafeFileHandle kernel, SafeFileHandle initramfs)
    {
        ArgumentNullException.ThrowIfNull(image);
        Image = image;
        _os = Check(os, nameof(os));
        _kernel = Check(kernel, nameof(kernel));
        _initramfs = Check(initramfs, nameof(initramfs));

        static SafeFileHandle Check(SafeFileHandle file, string name)
        {
            ArgumentNullException.ThrowIfNull(file, name);
            try
            {
                _ = RandomAccess.GetLength(file); // Only a file has one
                return file;
            }
            catch (NotSupportedException exception)
            {
                throw new ArgumentException("The descriptor is not a file. Open the file itself to read, and send this descriptor.", name, exception);
            }
        }
    }

    /// <inheritdoc />
    public SystemImageInfo Image { get; }

    /// <inheritdoc />
    public Stream OpenOs() => new FileReader(_os);

    /// <inheritdoc />
    public Stream OpenKernel() => new FileReader(_kernel);

    /// <inheritdoc />
    public Stream OpenInitramfs() => new FileReader(_initramfs);

    /// <inheritdoc />
    public void Dispose()
    {
        _os.Dispose();
        _kernel.Dispose();
        _initramfs.Dispose();
    }

    /// <summary>Reads a file from its start, with a position of its own. It does not close the file.</summary>
    private sealed class FileReader(SafeFileHandle file) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = RandomAccess.Read(file, buffer, _position);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await RandomAccess.ReadAsync(file, buffer, _position, cancellationToken).ConfigureAwait(false);
            _position += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
