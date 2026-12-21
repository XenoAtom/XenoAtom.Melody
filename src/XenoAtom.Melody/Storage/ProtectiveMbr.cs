// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;

namespace XenoAtom.Melody.Storage;

// Shared by the host image writer and the freestanding guest installer.
internal static class ProtectiveMbr
{
    internal static byte[] Create(ulong totalSectors)
    {
        // UEFI 2.10 §5.2.3. Use the same 255/63 geometry as the ESP BPB.
        byte[] mbr = new byte[512];
        Span<byte> entry = mbr.AsSpan(446, 16);
        entry[2] = 2; // StartingCHS = 0/0/2
        entry[4] = 0xee;
        ulong last = totalSectors - 1;
        ulong cylinder = last / (255 * 63);
        if (cylinder <= 1023)
        {
            entry[5] = (byte)(last / 63 % 255);
            entry[6] = (byte)((last % 63 + 1) | ((cylinder >> 8) << 6));
            entry[7] = (byte)(cylinder & 0xff);
        }
        else
        {
            entry[5..8].Fill(0xff);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)Math.Min(last, uint.MaxValue));
        mbr[510] = 0x55;
        mbr[511] = 0xaa;
        return mbr;
    }
}
