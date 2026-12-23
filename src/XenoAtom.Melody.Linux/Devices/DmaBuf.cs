using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Synchronization flags for <c>DMA_BUF_IOCTL_SYNC</c> and <c>DMA_BUF_IOCTL_EXPORT_SYNC_FILE</c>.
/// </summary>
[Flags]
public enum DmaBufSyncFlags : ulong
{
    /// <summary>CPU read access (<c>DMA_BUF_SYNC_READ</c>).</summary>
    Read = 1UL << 0,
    /// <summary>CPU write access (<c>DMA_BUF_SYNC_WRITE</c>).</summary>
    Write = 2UL << 0,
    /// <summary>CPU read and write access (<c>DMA_BUF_SYNC_RW</c>).</summary>
    ReadWrite = Read | Write,
    /// <summary>Begin CPU access bracket (<c>DMA_BUF_SYNC_START</c> = 0).</summary>
    Start = 0UL << 2,
    /// <summary>End CPU access bracket (<c>DMA_BUF_SYNC_END</c> = 4).</summary>
    End = 1UL << 2,
}

/// <summary>
/// Linux kernel UAPI <c>struct dma_buf_sync</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DmaBufSync
{
    /// <summary>Sync direction and start/end flags (<c>flags</c>).</summary>
    public ulong Flags;
}

/// <summary>
/// Linux kernel UAPI <c>struct dma_buf_export_sync_file</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DmaBufExportSyncFile
{
    /// <summary>Read/write sync flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Returned <c>sync_file</c> fence FD (<c>fd</c>).</summary>
    public int Fd;
}

/// <summary>
/// Linux <c>dma-buf</c> cache-coherency and sync-file export ioctl wrappers.
/// </summary>
public static class DmaBuf
{
    private const byte DmaBufMagic = (byte)'b';

    /// <summary><c>DMA_BUF_IOCTL_SYNC</c> (<c>_IOW('b', 0, struct dma_buf_sync)</c> = <c>0x40086200</c>).</summary>
    public static readonly uint IoctlSync = LinuxIoctl.IoW<DmaBufSync>(DmaBufMagic, 0);

    /// <summary><c>DMA_BUF_IOCTL_EXPORT_SYNC_FILE</c> (<c>_IOWR('b', 2, struct dma_buf_export_sync_file)</c> = <c>0xC0086202</c>).</summary>
    public static readonly uint IoctlExportSyncFile = LinuxIoctl.IoWR<DmaBufExportSyncFile>(DmaBufMagic, 2);

    /// <summary>Brackets CPU access to a mapped <c>dma-buf</c> via <c>DMA_BUF_IOCTL_SYNC</c>.</summary>
    public static LinuxResult Sync(BorrowedFd dmaBufFd, DmaBufSyncFlags flags)
    {
        var req = new DmaBufSync { Flags = (ulong)flags };
        return LinuxIoctl.InvokeWrite(dmaBufFd, IoctlSync, in req);
    }

    /// <summary>Exports an explicit <c>sync_file</c> fence FD from <paramref name="dmaBufFd"/> via <c>DMA_BUF_IOCTL_EXPORT_SYNC_FILE</c>.</summary>
    public static LinuxResult<OwnedFd> ExportSyncFile(BorrowedFd dmaBufFd, DmaBufSyncFlags flags)
    {
        if (flags == 0 || (flags & ~DmaBufSyncFlags.ReadWrite) != 0) return LinuxError.InvalidArgument;
        var req = new DmaBufExportSyncFile { Flags = (uint)flags, Fd = -1 };
        var res = LinuxIoctl.InvokeReadWrite(dmaBufFd, IoctlExportSyncFile, ref req);
        return res.IsError ? res.Error : LinuxResult<OwnedFd>.Success(new OwnedFd(req.Fd));
    }
}
