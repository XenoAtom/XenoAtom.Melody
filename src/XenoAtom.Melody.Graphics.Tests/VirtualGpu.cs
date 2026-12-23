// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Tests;

/// <summary>The virtual GPU of the kernel (<c>vgem</c>). It makes buffers that other devices can read, and fences that a test signals.</summary>
internal sealed class VirtualGpu : IDisposable
{
    private readonly OwnedFd _card;

    internal VirtualGpu()
    {
        VirtualScreen.LoadDriver("vgem");
        DrmNodeInfo node = DrmNodeDiscovery.DiscoverNodes().Single(static node => node is { DriverName: "vgem", Kind: DrmNodeKind.Primary });
        _card = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(node.DevicePath), OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec)).ThrowIfError("open the virtual GPU");
    }

    /// <summary>Creates a buffer with a picture.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="getPixel">Gives the color of each pixel.</param>
    internal VirtualBuffer CreateBuffer(int width, int height, Func<int, int, uint> getPixel)
    {
        using FdLease card = _card.Borrow();
        DrmModeCreateDumb buffer = DrmIoctl.CreateDumbBuffer(card.Fd, (uint)width, (uint)height).ThrowIfError("create a buffer");
        long offset = (long)DrmIoctl.MapDumbBuffer(card.Fd, buffer.Handle).ThrowIfError("map a buffer");
        using (MemoryMapping memory = LinuxIO.MapOwned((nuint)buffer.Size, MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, card.Fd, offset).ThrowIfError("map a buffer"))
        {
            for (int y = 0; y < height; y++)
            {
                Span<uint> row = MemoryMarshal.Cast<byte, uint>(memory.AsSpan().Slice(y * (int)buffer.Pitch, width * 4));
                for (int x = 0; x < width; x++) row[x] = getPixel(x, y);
            }
        }
        return new VirtualBuffer(_card, buffer, DrmIoctl.ExportPrimeFd(card.Fd, buffer.Handle).ThrowIfError("share a buffer"));
    }

    public void Dispose() => _card.Dispose();
}

/// <summary>A buffer of <see cref="VirtualGpu"/>.</summary>
internal sealed class VirtualBuffer(OwnedFd card, DrmModeCreateDumb buffer, OwnedFd shared) : IDisposable
{
    private static readonly uint s_attachFence = LinuxIoctl.IoWR<Fence>((byte)'d', 0x41);
    private static readonly uint s_signalFence = LinuxIoctl.IoW<ulong>((byte)'d', 0x42);

    /// <summary>Gets the dma-buf.</summary>
    internal OwnedFd Shared => shared;

    /// <summary>Describes the buffer as an app does, with a descriptor of its own.</summary>
    internal SurfaceImage Describe(DrmPixelFormat format = DrmPixelFormat.Argb8888)
    {
        using FdLease lease = shared.Borrow();
        var copy = new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("dup"));
        return new SurfaceImage(ImageMemory.DmaBuf, (int)buffer.Width, (int)buffer.Height, (uint)format, 0, [new ImagePlane(copy, 0, buffer.Pitch)]);
    }

    /// <summary>Says that the GPU still draws. The kernel ends it after 10 seconds.</summary>
    /// <returns>The number for <see cref="Signal"/>, and a sync file that waits for it.</returns>
    internal (uint Number, OwnedFd File) BeginWork()
    {
        using FdLease lease = card.Borrow();
        var fence = new Fence { Handle = buffer.Handle, Flags = 1 };
        LinuxIoctl.InvokeReadWrite(lease.Fd, s_attachFence, ref fence).ThrowIfError("attach a fence");
        using FdLease buf = shared.Borrow();
        return (fence.Number, DmaBuf.ExportSyncFile(buf.Fd, DmaBufSyncFlags.Read).ThrowIfError("export a fence"));
    }

    /// <summary>Says that the GPU has finished.</summary>
    internal void Signal(uint number)
    {
        using FdLease lease = card.Borrow();
        LinuxIoctl.InvokeWrite(lease.Fd, s_signalFence, (ulong)number).ThrowIfError("signal a fence");
    }

    public void Dispose()
    {
        shared.Dispose();
        using FdLease lease = card.Borrow();
        DrmIoctl.DestroyDumbBuffer(lease.Fd, buffer.Handle);
    }

    /// <summary><c>struct drm_vgem_fence_attach</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Fence
    {
        public uint Handle;
        public uint Flags;
        public uint Number;
        public uint Pad;
    }
}
