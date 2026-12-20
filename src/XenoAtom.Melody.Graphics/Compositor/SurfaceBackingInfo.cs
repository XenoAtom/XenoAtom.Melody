using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Compositor;

internal readonly record struct SurfaceBackingInfo(ulong Size, FileSeals Seals, uint DeviceMajor, uint DeviceMinor, ulong Inode)
{
    internal static SurfaceBackingInfo Read(OwnedFd owner, SurfaceBackingKind kind)
    {
        using var lease = owner.Borrow();
        FileSeals seals = FileSeals.None;
        if (kind == SurfaceBackingKind.SealedMemFd)
        {
            // Check seals BEFORE size: after SHRINK/GROW are present the verified extent is stable.
            var result = MemFd.GetSeals(lease.Fd);
            if (result.IsError)
            {
                throw new InvalidOperationException($"F_GET_SEALS failed: {result.Error}.");
            }
            seals = result.Value;
        }

        var statResult = LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var stat);
        if (statResult.IsError)
        {
            throw new InvalidOperationException($"statx failed for surface backing: {statResult.Error}.");
        }

        ulong size = stat.Size;
        if (kind == SurfaceBackingKind.DmaBuf)
        {
            // The ioctl verifies that this really is a dma-buf, not a resizable regular file.
            var sync = DmaBuf.ExportSyncFile(lease.Fd, DmaBufSyncFlags.Read);
            if (sync.IsError)
            {
                throw new InvalidOperationException($"Invalid dma-buf backing: {sync.Error}.");
            }
            sync.Value.Dispose();
            var end = LinuxIO.LSeek(lease.Fd, 0, SeekWhence.End);
            if (end.IsError || end.Value <= 0)
            {
                throw new InvalidOperationException("Unable to query dma-buf size.");
            }
            size = (ulong)end.Value;
        }

        return new(size, seals, stat.DevMajor, stat.DevMinor, stat.Inode);
    }

    internal static bool IsSyncFile(OwnedFd owner)
    {
        using var lease = owner.Borrow();
        return SyncFile.GetInfo(lease.Fd).IsSuccess;
    }
}
