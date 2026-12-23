// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Linux.Devices;

/// <summary>
/// Typed Linux block-device <c>ioctl(2)</c> helpers (<c>linux/fs.h</c>: <c>BLKGETSIZE64</c>,
/// <c>BLKSSZGET</c>, <c>BLKROGET</c>, <c>BLKFLSBUF</c>, and <c>BLKRRPART</c>) for disk sizing, cache flushing,
/// and kernel partition-table re-reading on <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public static unsafe class LinuxBlockDevice
{
    private const byte BlkIoctlType = 0x12;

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
