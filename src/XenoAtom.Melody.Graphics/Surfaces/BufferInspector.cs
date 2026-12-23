// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>Asks the kernel what a descriptor of an app really is.</summary>
public static class BufferInspector
{
    /// <summary>Checks the memory of an image. The answer stays true: a dma-buf has a fixed size, and a memory file with the right seals too.</summary>
    /// <param name="buffer">The descriptor.</param>
    /// <param name="memory">What the app says it is.</param>
    /// <returns>What the kernel says.</returns>
    /// <exception cref="InvalidOperationException">It is something else, for example a file on a disk, for which a read could wait.</exception>
    public static BufferInfo Inspect(OwnedFd buffer, ImageMemory memory)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        using FdLease lease = buffer.Borrow();
        FileSeals seals = FileSeals.None;
        if (memory == ImageMemory.SharedMemory)
        {
            // Only a file in memory has seals: a memory file, or a file of a tmpfs, which can never get those that are needed. They are read before the size, which cannot change with them.
            LinuxResult<FileSeals> result = MemFd.GetSeals(lease.Fd);
            seals = result.IsSuccess ? result.Value : throw new InvalidOperationException($"F_GET_SEALS says {result.Error}.");
        }
        else
        {
            // Only a dma-buf knows this call.
            LinuxResult<OwnedFd> fence = DmaBuf.ExportSyncFile(lease.Fd, DmaBufSyncFlags.Read);
            if (fence.IsError) throw new InvalidOperationException($"DMA_BUF_IOCTL_EXPORT_SYNC_FILE says {fence.Error}.");
            fence.Value.Dispose();
        }

        LinuxResult status = LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out StatxBuffer state);
        if (status.IsError) throw new InvalidOperationException($"statx says {status.Error}.");

        long size = (long)state.Size;
        if (memory == ImageMemory.DmaBuf)
        {
            // Only its end says how large a dma-buf is.
            LinuxResult<long> end = LinuxIO.LSeek(lease.Fd, 0, SeekWhence.End);
            size = end.IsSuccess ? end.Value : throw new InvalidOperationException($"lseek says {end.Error}.");
        }
        return new BufferInfo(size, seals, (state.DevMajor, state.DevMinor, state.Inode));
    }

    /// <summary>Gets a fence for everything that still writes into an image. An app does not always say it, and a GPU that reads the image could wait for it.</summary>
    /// <param name="image">The image, whose memory is a dma-buf.</param>
    /// <returns>A sync file, which the caller disposes. It is readable when the work is finished.</returns>
    /// <exception cref="LinuxException">The process has no descriptor left.</exception>
    public static OwnedFd GetFence(AppImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        using FdLease buffer = image.Buffer.Borrow();
        return DmaBuf.ExportSyncFile(buffer.Fd, DmaBufSyncFlags.Read).ThrowIfError("get the fence of an image");
    }

    /// <summary>Checks that a descriptor is a sync file. Something else could stay unreadable for ever.</summary>
    /// <param name="fence">The descriptor.</param>
    /// <returns><see langword="true"/> if it is one.</returns>
    public static bool IsFence(OwnedFd fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        using FdLease lease = fence.Borrow();
        return SyncFile.GetInfo(lease.Fd).IsSuccess;
    }
}
