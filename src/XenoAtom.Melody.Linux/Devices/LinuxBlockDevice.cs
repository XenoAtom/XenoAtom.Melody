// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Typed Linux block-device <c>ioctl(2)</c> helpers (<c>linux/fs.h</c>: <c>BLKGETSIZE64</c>,
/// <c>BLKSSZGET</c>, <c>BLKROGET</c>, <c>BLKFLSBUF</c>, <c>BLKRRPART</c>, <c>BLKGETDISKSEQ</c>, and <c>HDIO_GETGEO</c>) for disk sizing, cache flushing,
/// and kernel partition-table re-reading on <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public static unsafe class LinuxBlockDevice
{
    private const byte BlkIoctlType = 0x12;

    /// <summary><c>HDIO_GETGEO</c> (<c>linux/hdreg.h</c>): query the geometry and the start of the device (<c>struct hd_geometry*</c>).</summary>
    public const uint HdioGetGeo = 0x0301;

    /// <summary><c>BLKROGET</c> (<c>_IO(0x12, 94)</c>): query whether the device is read-only (<c>int*</c>).</summary>
    public static readonly uint BlkRoGet = LinuxIoctl.Io(BlkIoctlType, 94);

    /// <summary><c>BLKRRPART</c> (<c>_IO(0x12, 95)</c>): ask the kernel to re-read the partition table.</summary>
    public static readonly uint BlkRrPart = LinuxIoctl.Io(BlkIoctlType, 95);

    /// <summary><c>BLKFLSBUF</c> (<c>_IO(0x12, 97)</c>): flush the block device buffer cache.</summary>
    public static readonly uint BlkFlsBuf = LinuxIoctl.Io(BlkIoctlType, 97);

    /// <summary><c>BLKSSZGET</c> (<c>_IO(0x12, 104)</c>): query logical sector size in bytes (<c>int*</c>).</summary>
    public static readonly uint BlkSszGet = LinuxIoctl.Io(BlkIoctlType, 104);

    /// <summary><c>BLKGETSIZE64</c> (<c>_IOR(0x12, 114, size_t)</c>): query block device size in bytes (<c>uint64_t*</c>).</summary>
    public static readonly uint BlkGetSize64 = LinuxIoctl.IoR<ulong>(BlkIoctlType, 114);

    /// <summary><c>BLKGETDISKSEQ</c> (<c>_IOR(0x12, 128, __u64)</c>): query the number of the disk since the start of the machine (<c>uint64_t*</c>).</summary>
    public static readonly uint BlkGetDiskSeq = LinuxIoctl.IoR<ulong>(BlkIoctlType, 128);

    /// <summary>
    /// Queries the total size of the block device referenced by <paramref name="fd"/> in bytes via <c>BLKGETSIZE64</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor.</param>
    /// <returns>The block device size in bytes, or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<ulong> GetSizeBytes(BorrowedFd fd)
    {
        var result = LinuxIoctl.InvokeRead(fd, BlkGetSize64, out ulong sizeBytes);
        return result.IsSuccess ? LinuxResult<ulong>.Success(sizeBytes) : result.Error;
    }

    /// <summary>
    /// Queries the number that the kernel has given to the disk behind <paramref name="fd"/> via <c>BLKGETDISKSEQ</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor, of the disk or of one of its partitions.</param>
    /// <returns>A number that no other disk gets until the machine starts again, also one that takes over the name and the device number, or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<ulong> GetDiskSequence(BorrowedFd fd)
    {
        LinuxResult result = LinuxIoctl.InvokeRead(fd, BlkGetDiskSeq, out ulong sequence);
        return result.IsSuccess ? LinuxResult<ulong>.Success(sequence) : result.Error;
    }

    /// <summary>
    /// Queries the logical sector size of the block device referenced by <paramref name="fd"/> in bytes via <c>BLKSSZGET</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor.</param>
    /// <returns>The logical sector size in bytes (typically 512 or 4096), or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<int> GetLogicalSectorSize(BorrowedFd fd)
    {
        int sectorSize = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)BlkSszGet, (nint)(&sectorSize));
        return LinuxError.TryGetError(raw, out LinuxError err) ? err : LinuxResult<int>.Success(sectorSize);
    }

    /// <summary>
    /// Queries whether nothing can be written to the block device referenced by <paramref name="fd"/> via <c>BLKROGET</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor.</param>
    /// <returns><see langword="true"/> for a read-only device, or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult<bool> IsReadOnly(BorrowedFd fd)
    {
        int isReadOnly = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)BlkRoGet, (nint)(&isReadOnly));
        return LinuxError.TryGetError(raw, out LinuxError err) ? err : LinuxResult<bool>.Success(isReadOnly != 0);
    }

    /// <summary>
    /// Queries where the block device referenced by <paramref name="fd"/> begins on its disk via <c>HDIO_GETGEO</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor.</param>
    /// <returns>The first sector of 512 bytes, which is 0 for a whole disk, or a <see cref="LinuxError"/>. Some drivers do not know it.</returns>
    public static LinuxResult<long> GetStartSector(BorrowedFd fd)
    {
        // struct hd_geometry: heads, sectors and cylinders of the disk in 4 bytes, then the start as an unsigned long.
        long* geometry = stackalloc long[2];
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd.RawFd, (nint)HdioGetGeo, (nint)geometry);
        return LinuxError.TryGetError(raw, out LinuxError err) ? err : LinuxResult<long>.Success(geometry[1]);
    }

    /// <summary>
    /// Flushes dirty buffer-cache pages for the block device referenced by <paramref name="fd"/> via <c>BLKFLSBUF</c>.
    /// </summary>
    /// <param name="fd">Open block device file descriptor.</param>
    /// <returns>A <see cref="LinuxResult"/> indicating success or error.</returns>
    public static LinuxResult FlushBuffers(BorrowedFd fd)
    {
        var res = LinuxIoctl.Invoke(fd, BlkFlsBuf);
        return res.IsSuccess ? LinuxResult.Success : res.Error;
    }

    /// <summary>
    /// Instructs the Linux kernel to re-read the partition table of the block device referenced by <paramref name="fd"/>
    /// via <c>BLKRRPART</c> so newly written GPT partitions materialize under <c>/dev</c>.
    /// </summary>
    /// <param name="fd">Open whole-disk block device file descriptor.</param>
    /// <returns>A <see cref="LinuxResult"/> indicating success or error.</returns>
    public static LinuxResult ReReadPartitionTable(BorrowedFd fd)
    {
        var res = LinuxIoctl.Invoke(fd, BlkRrPart);
        return res.IsSuccess ? LinuxResult.Success : res.Error;
    }
}
