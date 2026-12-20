// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace XenoAtom.Melody.Builder.Initramfs;

// XenoAtom.UnixTools 1.0.0 masks c_mode with 0777, losing setuid/setgid/sticky.
// Correct only that field in the next newc header; payload and padding still
// come from CpioWriter. Remove this adapter when the dependency preserves 07777.
internal sealed class CpioModePreservingStream(Stream inner) : Stream
{
    internal uint? NextMode { get; set; }
    public override bool CanRead => false;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (NextMode is { } mode)
        {
            if (buffer.Length < 110 || !buffer[..6].SequenceEqual("070701"u8))
                throw new InvalidDataException("Expected a newc header from CpioWriter.");
            Span<char> hex = stackalloc char[8];
            mode.TryFormat(hex, out _, "x8", CultureInfo.InvariantCulture);
            Span<byte> encoded = stackalloc byte[8];
            Encoding.ASCII.GetBytes(hex, encoded);
            inner.Write(buffer[..14]);
            inner.Write(encoded);
            inner.Write(buffer[22..]);
            NextMode = null;
        }
        else inner.Write(buffer);
    }
}
