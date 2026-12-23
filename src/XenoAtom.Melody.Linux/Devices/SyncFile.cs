using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Linux kernel UAPI <c>struct sync_merge_data</c> (48 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SyncMergeData
{
    /// <summary>Name of the merged fence (<c>name[32]</c>).</summary>
    public fixed byte Name[32];
    /// <summary>File descriptor of the second fence (<c>fd2</c>).</summary>
    public int Fd2;
    /// <summary>Returned file descriptor of the new merged fence (<c>fence</c>).</summary>
    public int Fence;
    /// <summary>Merge flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Padding (must be 0) (<c>pad</c>).</summary>
    public uint Pad;
}

/// <summary>
/// Linux kernel UAPI <c>struct sync_fence_info</c> (80 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SyncFenceInfo
{
    /// <summary>Parent sync timeline name (<c>obj_name[32]</c>).</summary>
    public fixed byte ObjName[32];
    /// <summary>Driver name (<c>driver_name[32]</c>).</summary>
    public fixed byte DriverName[32];
    /// <summary>Fence status: <c>0</c> = active, <c>1</c> = signaled, <c>&lt; 0</c> = error (<c>status</c>).</summary>
    public int Status;
    /// <summary>Fence flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Timestamp of last status change in nanoseconds (<c>timestamp_ns</c>).</summary>
    public ulong TimestampNs;
}

/// <summary>
/// Linux kernel UAPI <c>struct sync_file_info</c> (56 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SyncFileInfo
{
    /// <summary>Sync file name (<c>name[32]</c>).</summary>
    public fixed byte Name[32];
    /// <summary>Overall status: <c>0</c> = active, <c>1</c> = signaled, <c>&lt; 0</c> = error (<c>status</c>).</summary>
    public int Status;
    /// <summary>Sync file flags (<c>flags</c>).</summary>
    public uint Flags;
    /// <summary>Number of fences in the sync file (<c>num_fences</c>).</summary>
    public uint NumFences;
    /// <summary>Padding (<c>pad</c>).</summary>
    public uint Pad;
    /// <summary>Userspace pointer to an array of <see cref="SyncFenceInfo"/> (<c>sync_fence_info</c>).</summary>
    public ulong SyncFenceInfoPtr;
}

/// <summary>
/// Linux explicit fence (<c>sync_file</c>) ioctl constants and wrappers (<c>SYNC_IOC_MERGE</c>, <c>SYNC_IOC_FILE_INFO</c>).
/// </summary>
public static unsafe class SyncFile
{
    private const byte SyncMagic = (byte)'>';

    /// <summary><c>SYNC_IOC_MERGE</c> (<c>_IOWR('&gt;', 3, struct sync_merge_data)</c> = <c>0xC0303E03</c>).</summary>
    public static readonly uint IoctlMerge = LinuxIoctl.IoWR<SyncMergeData>(SyncMagic, 3);

    /// <summary><c>SYNC_IOC_FILE_INFO</c> (<c>_IOWR('&gt;', 4, struct sync_file_info)</c> = <c>0xC0383E04</c>).</summary>
    public static readonly uint IoctlFileInfo = LinuxIoctl.IoWR<SyncFileInfo>(SyncMagic, 4);

    /// <summary>Merges two <c>sync_file</c> fence FDs into a new owned fence FD via <c>SYNC_IOC_MERGE</c>.</summary>
    public static LinuxResult<OwnedFd> Merge(BorrowedFd fence1, BorrowedFd fence2, ReadOnlySpan<byte> name)
    {
        if (name.Length >= 32 || name.IndexOf((byte)0) >= 0)
        {
            return LinuxError.InvalidArgument;
        }

        var data = new SyncMergeData
        {
            Fd2 = fence2.RawFd,
            Fence = -1,
        };

        name.CopyTo(new Span<byte>(data.Name, 32));
        data.Name[name.Length] = 0;

        var res = LinuxIoctl.InvokeReadWrite(fence1, IoctlMerge, ref data);
        return res.IsError ? res.Error : LinuxResult<OwnedFd>.Success(new OwnedFd(data.Fence));
    }

    /// <summary>Queries status and fence details of a <c>sync_file</c> via <c>SYNC_IOC_FILE_INFO</c>.</summary>
    public static LinuxResult<SyncFileInfo> GetInfo(BorrowedFd syncFd, Span<SyncFenceInfo> fences = default)
    {
        fixed (SyncFenceInfo* pFences = fences)
        {
            var info = new SyncFileInfo
            {
                NumFences = (uint)fences.Length,
                SyncFenceInfoPtr = fences.IsEmpty ? 0UL : (ulong)(nuint)pFences,
            };

            var res = LinuxIoctl.InvokeReadWrite(syncFd, IoctlFileInfo, ref info);
            return res.IsError ? res.Error : LinuxResult<SyncFileInfo>.Success(info);
        }
    }
}
