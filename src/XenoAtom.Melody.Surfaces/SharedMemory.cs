// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Surfaces;

/// <summary>A memory file for the pixels of an image, which this process and the display map. Nobody can change its size, so the display never reads behind its end.</summary>
internal sealed class SharedMemory : IDisposable
{
    /// <summary>The number of the format <c>XR24</c>: blue, green, red and an unused byte.</summary>
    internal const uint Xr24 = 0x34325258;

    private const FileSeals Seals = FileSeals.Shrink | FileSeals.Grow | FileSeals.Seal;

    /// <exception cref="LinuxException">There is not enough memory.</exception>
    internal SharedMemory(long size)
    {
        File = MemFd.Create("melody-surface"u8).ThrowIfError("memfd_create");
        try
        {
            using FdLease file = File.Borrow();
            LinuxIO.Ftruncate(file.Fd, size).ThrowIfError("ftruncate");
            MemFd.AddSeals(file.Fd, Seals).ThrowIfError("fcntl(F_ADD_SEALS)");
            Mapping = LinuxIO.MapOwned((nuint)size, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, file.Fd).ThrowIfError("mmap");
        }
        catch
        {
            File.Dispose();
            throw;
        }
    }

    /// <summary>Gets the file. <see cref="SurfaceImages"/> disposes it, because a new display needs it again.</summary>
    internal OwnedFd File { get; }

    internal MemoryMapping Mapping { get; }

    /// <summary>Describes the memory as an image for the display.</summary>
    internal SurfaceImage CreateImage(int width, int height, uint offset, uint stride) => new(ImageMemory.SharedMemory, width, height, Xr24, Modifier: 0, [new ImagePlane(File, offset, stride)]);

    /// <summary>Unmaps the memory. The display still has it.</summary>
    public void Dispose() => Mapping.Dispose();
}
