using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.FileSystem;

/// <summary>
/// Field request and result mask for <c>statx(2)</c> (<c>STATX_*</c>).
/// </summary>
[Flags]
public enum StatxMask : uint
{
    /// <summary>Want/got file type bits in <c>Mode</c> (<c>STATX_TYPE</c>).</summary>
    Type = 0x00000001u,
    /// <summary>Want/got permission bits in <c>Mode</c> (<c>STATX_MODE</c>).</summary>
    Mode = 0x00000002u,
    /// <summary>Want/got link count (<c>STATX_NLINK</c>).</summary>
    NLink = 0x00000004u,
    /// <summary>Want/got owner UID (<c>STATX_UID</c>).</summary>
    Uid = 0x00000008u,
    /// <summary>Want/got owner GID (<c>STATX_GID</c>).</summary>
    Gid = 0x00000010u,
    /// <summary>Want/got access timestamp (<c>STATX_ATIME</c>).</summary>
    ATime = 0x00000020u,
    /// <summary>Want/got modification timestamp (<c>STATX_MTIME</c>).</summary>
    MTime = 0x00000040u,
    /// <summary>Want/got status-change timestamp (<c>STATX_CTIME</c>).</summary>
    CTime = 0x00000080u,
    /// <summary>Want/got inode number (<c>STATX_INO</c>).</summary>
    Ino = 0x00000100u,
    /// <summary>Want/got file size (<c>STATX_SIZE</c>).</summary>
    Size = 0x00000200u,
    /// <summary>Want/got 512-byte block count (<c>STATX_BLOCKS</c>).</summary>
    Blocks = 0x00000400u,
    /// <summary>Standard POSIX stat fields (<c>STATX_BASIC_STATS</c>).</summary>
    BasicStats = 0x000007FFu,
    /// <summary>Want/got creation timestamp (<c>STATX_BTIME</c>).</summary>
    BTime = 0x00000800u,
    /// <summary>Want/got mount ID (<c>STATX_MNT_ID</c>).</summary>
    MountId = 0x00001000u,
    /// <summary>Want/got direct-I/O alignment fields (<c>STATX_DIOALIGN</c>).</summary>
    DioAlign = 0x00002000u,
    /// <summary>Want/got unique 64-bit mount ID (<c>STATX_MNT_ID_UNIQUE</c>).</summary>
    MountIdUnique = 0x00004000u,
}

/// <summary>
/// Lookup flags for <c>statx(2)</c>.
/// </summary>
[Flags]
public enum StatxAtFlags : int
{
    /// <summary>Default lookup following symlinks.</summary>
    None = 0,
    /// <summary>Do not follow trailing symbolic link (<c>AT_SYMLINK_NOFOLLOW</c>).</summary>
    SymlinkNoFollow = 0x100,
    /// <summary>Do not automount terminal component (<c>AT_NO_AUTOMOUNT</c>).</summary>
    NoAutomount = 0x800,
    /// <summary>Operate directly on the directory/file FD when path is empty (<c>AT_EMPTY_PATH</c>).</summary>
    EmptyPath = 0x1000,
    /// <summary>Force synchronization with the underlying filesystem (<c>AT_STATX_FORCE_SYNC</c>).</summary>
    ForceSync = 0x2000,
    /// <summary>Do not synchronize with remote filesystems (<c>AT_STATX_DONT_SYNC</c>).</summary>
    DontSync = 0x4000,
}

/// <summary>
/// File attributes of <c>statx(2)</c> (<c>STATX_ATTR_*</c>).
/// </summary>
[Flags]
public enum StatxAttributes : ulong
{
    /// <summary>No attribute.</summary>
    None = 0,
    /// <summary>The filesystem compresses the file (<c>STATX_ATTR_COMPRESSED</c>).</summary>
    Compressed = 0x00000004,
    /// <summary>The file is immutable (<c>STATX_ATTR_IMMUTABLE</c>).</summary>
    Immutable = 0x00000010,
    /// <summary>The file only accepts appends (<c>STATX_ATTR_APPEND</c>).</summary>
    Append = 0x00000020,
    /// <summary>Backups skip the file (<c>STATX_ATTR_NODUMP</c>).</summary>
    NoDump = 0x00000040,
    /// <summary>The file needs a key to be decrypted (<c>STATX_ATTR_ENCRYPTED</c>).</summary>
    Encrypted = 0x00000800,
    /// <summary>The directory triggers an automount (<c>STATX_ATTR_AUTOMOUNT</c>).</summary>
    AutoMount = 0x00001000,
    /// <summary>The file is the root of a mount (<c>STATX_ATTR_MOUNT_ROOT</c>).</summary>
    MountRoot = 0x00002000,
    /// <summary>The file is protected by fs-verity (<c>STATX_ATTR_VERITY</c>).</summary>
    Verity = 0x00100000,
    /// <summary>The file is in the DAX state (<c>STATX_ATTR_DAX</c>).</summary>
    Dax = 0x00200000,
    /// <summary>The file supports atomic writes (<c>STATX_ATTR_WRITE_ATOMIC</c>).</summary>
    WriteAtomic = 0x00400000,
}

/// <summary>
/// Linux kernel UAPI <c>struct statx_timestamp</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct StatxTimestamp
{
    /// <summary>Seconds since the Unix epoch.</summary>
    public long Seconds;

    /// <summary>Nanoseconds offset in <c>[0..999_999_999]</c>.</summary>
    public uint Nanoseconds;

    /// <summary>Reserved padding.</summary>
    public int Reserved;
}

/// <summary>
/// Linux kernel UAPI <c>struct statx</c> (256 bytes, identical layout on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct StatxBuffer
{
    /// <summary>Bitmask of populated fields returned by the kernel (<c>stx_mask</c>).</summary>
    public StatxMask Mask;

    /// <summary>Preferred general I/O block size (<c>stx_blksize</c>).</summary>
    public uint BlockSize;

    /// <summary>Extra file attributes bitmask (<c>stx_attributes</c>).</summary>
    public StatxAttributes Attributes;

    /// <summary>Number of hard links (<c>stx_nlink</c>).</summary>
    public uint NLink;

    /// <summary>Owner user ID (<c>stx_uid</c>).</summary>
    public uint Uid;

    /// <summary>Owner group ID (<c>stx_gid</c>).</summary>
    public uint Gid;

    /// <summary>File type and permission mode bits (<c>stx_mode</c>).</summary>
    public ushort Mode;

    private ushort _spare0;

    /// <summary>Inode number (<c>stx_ino</c>).</summary>
    public ulong Inode;

    /// <summary>File size in bytes (<c>stx_size</c>).</summary>
    public ulong Size;

    /// <summary>Number of 512-byte blocks allocated (<c>stx_blocks</c>).</summary>
    public ulong Blocks;

    /// <summary>Supported attribute bits mask (<c>stx_attributes_mask</c>).</summary>
    public StatxAttributes AttributesMask;

    /// <summary>Last access timestamp (<c>stx_atime</c>).</summary>
    public StatxTimestamp AccessTime;

    /// <summary>Creation/birth timestamp (<c>stx_btime</c>).</summary>
    public StatxTimestamp BirthTime;

    /// <summary>Last status change timestamp (<c>stx_ctime</c>).</summary>
    public StatxTimestamp ChangeTime;

    /// <summary>Last modification timestamp (<c>stx_mtime</c>).</summary>
    public StatxTimestamp ModifyTime;

    /// <summary>Device major number if special file (<c>stx_rdev_major</c>).</summary>
    public uint RDevMajor;

    /// <summary>Device minor number if special file (<c>stx_rdev_minor</c>).</summary>
    public uint RDevMinor;

    /// <summary>Containing filesystem device major number (<c>stx_dev_major</c>).</summary>
    public uint DevMajor;

    /// <summary>Containing filesystem device minor number (<c>stx_dev_minor</c>).</summary>
    public uint DevMinor;

    /// <summary>Mount ID (<c>stx_mnt_id</c>).</summary>
    public ulong MountId;

    /// <summary>Memory buffer alignment for direct I/O (<c>stx_dio_mem_align</c>).</summary>
    public uint DioMemoryAlign;

    /// <summary>File offset alignment for direct I/O (<c>stx_dio_offset_align</c>).</summary>
    public uint DioOffsetAlign;

    private fixed ulong _spare3[12];

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a regular file.</summary>
    public readonly bool IsRegularFile => (Mode & 0xF000) == 0x8000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a directory.</summary>
    public readonly bool IsDirectory => (Mode & 0xF000) == 0x4000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a symbolic link.</summary>
    public readonly bool IsSymlink => (Mode & 0xF000) == 0xA000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a character device.</summary>
    public readonly bool IsCharDevice => (Mode & 0xF000) == 0x2000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a block device.</summary>
    public readonly bool IsBlockDevice => (Mode & 0xF000) == 0x6000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a Unix domain socket.</summary>
    public readonly bool IsSocket => (Mode & 0xF000) == 0xC000;

    /// <summary>Gets a value indicating whether <see cref="Mode"/> describes a FIFO/named pipe.</summary>
    public readonly bool IsFifo => (Mode & 0xF000) == 0x1000;
}
