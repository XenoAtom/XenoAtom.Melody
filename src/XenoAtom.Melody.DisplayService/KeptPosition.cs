// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService;

/// <summary>The position of the pointer in a memory file that this process and the next one map. So it outlives a crash, and a movement of the mouse costs one write into memory, without a call.</summary>
internal abstract class KeptPosition
{
    /// <summary>Gets the file for System. The caller closes it when System has it. The memory stays.</summary>
    internal abstract OwnedFd File { get; }

    /// <summary>Gets or sets the position in pixels, or <see langword="null"/> when there was none. It can be outside of the screen, because nobody checks what is in the file.</summary>
    internal (int X, int Y)? Value
    {
        get
        {
            long number = Volatile.Read(ref Number);
            return number == 0 ? null : ((int)number - 1, (int)(number >> 32) - 1);
        }

        // One write, so the next process never finds the half of a movement. A new file is full of zeros, so 0 has to mean that there is no position.
        set => Volatile.Write(ref Number, value is { } position ? (long)(position.Y + 1) << 32 | (uint)(position.X + 1) : 0);
    }

    /// <summary>Gets the memory.</summary>
    protected abstract ref long Number { get; }
}

/// <summary>A position in a memory file of the kernel.</summary>
internal sealed class MemoryPosition : KeptPosition
{
    private readonly MemoryMapping _memory;

    private MemoryPosition(OwnedFd file, MemoryMapping memory) => (File, _memory) = (file, memory);

    internal override OwnedFd File { get; }

    protected override ref long Number => ref MemoryMarshal.AsRef<long>(_memory.AsSpan());

    /// <summary>Maps the file of the process before. Without one, or when it has another size, it is a new file without a position.</summary>
    /// <param name="kept">The file of the process before. It belongs to this method.</param>
    /// <exception cref="LinuxException">There is no memory, or the process has too many open files.</exception>
    internal static MemoryPosition Open(OwnedFd? kept)
    {
        OwnedFd? file = kept;
        try
        {
            if (file is null || GetSize(file) != sizeof(long))
            {
                file?.Dispose();
                file = MemFd.Create("pointer"u8, MemFdFlags.CloExec).ThrowIfError("create a memory file");
                using FdLease created = file.Borrow();
                LinuxIO.Ftruncate(created.Fd, sizeof(long)).ThrowIfError("give a memory file its size");
            }
            using FdLease lease = file.Borrow();
            return new MemoryPosition(file, LinuxIO.MapOwned(sizeof(long), MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, lease.Fd, 0).ThrowIfError("map a memory file"));
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    private static long GetSize(OwnedFd file)
    {
        using FdLease lease = file.Borrow();
        return LinuxIO.LSeek(lease.Fd, 0, SeekWhence.End).ThrowIfError("read the size of a memory file");
    }
}
