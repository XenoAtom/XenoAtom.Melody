// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The cursor that a virtual card gives to its host. A window of QEMU shows it instead of the cursor of the host, with the hotspot at the mouse of the host.
/// </summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="HotspotX">The column of the pixel that points at something.</param>
/// <param name="HotspotY">The row of this pixel.</param>
/// <param name="Pixels">The pixels: <c>0xAARRGGBB</c>, whose colors are multiplied with alpha.</param>
public sealed record QemuCursor(int Width, int Height, int HotspotX, int HotspotY, uint[] Pixels)
{
    /// <summary>
    /// The port of the first screen. QEMU wants the number of the screen.
    /// </summary>
    internal const int FirstVncPort = 5900;

    // In the protocol of VNC (RFC 6143), and a later encoding for a cursor with alpha.
    private const byte WithoutPassword = 1;
    private const byte SetEncodings = 2;
    private const byte FramebufferUpdate = 0;
    private const int AlphaCursor = -314;

    /// <summary>
    /// Reads the cursor from a new connection to the VNC server of QEMU, which sends it as soon as the client says that it can show it.
    /// </summary>
    internal static async Task<QemuCursor> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] version = await ReadAsync(12);
        await stream.WriteAsync(version, cancellationToken);
        byte[] securityTypes = await ReadAsync((await ReadAsync(1))[0]);
        Assert.Contains(WithoutPassword, securityTypes);
        await stream.WriteAsync(new[] { WithoutPassword }, cancellationToken);
        Assert.AreEqual(0, BinaryPrimitives.ReadInt32BigEndian(await ReadAsync(4)), "QEMU refuses the client.");
        await stream.WriteAsync(new byte[] { 1 }, cancellationToken); // Other clients can stay.
        byte[] screen = await ReadAsync(24); // Its size and its format, and the length of its name
        await ReadAsync(BinaryPrimitives.ReadInt32BigEndian(screen.AsSpan(20)));

        var encodings = new byte[8];
        (encodings[0], encodings[3]) = (SetEncodings, 1);
        BinaryPrimitives.WriteInt32BigEndian(encodings.AsSpan(4), AlphaCursor);
        await stream.WriteAsync(encodings, cancellationToken);

        // The message, one rectangle whose position is the hotspot, and the encoding of its pixels, which is always the same.
        byte[] header = await ReadAsync(20);
        Assert.AreEqual((FramebufferUpdate, AlphaCursor), (header[0], BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12))));
        int[] numbers = [.. Enumerable.Range(0, 4).Select(i => (int)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4 + i * 2)))];
        byte[] pixels = await ReadAsync(numbers[2] * numbers[3] * 4);
        return new QemuCursor(numbers[2], numbers[3], numbers[0], numbers[1], MemoryMarshal.Cast<byte, uint>(pixels).ToArray());

        async Task<byte[]> ReadAsync(int count)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            return bytes;
        }
    }
}
