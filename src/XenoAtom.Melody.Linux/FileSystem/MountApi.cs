using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.FileSystem;

/// <summary>
/// Flags for <c>fsopen(2)</c>.
/// </summary>
[Flags]
public enum FsOpenFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_CLOEXEC</c> on the returned filesystem context FD (<c>FSOPEN_CLOEXEC</c>).</summary>
    CloExec = 0x00000001u,
}

/// <summary>
/// Commands for <c>fsconfig(2)</c>.
/// </summary>
public enum FsConfigCommand : uint
{
    /// <summary>Set parameter flag without value (<c>FSCONFIG_SET_FLAG</c>).</summary>
    SetFlag = 0,
    /// <summary>Set parameter string value (<c>FSCONFIG_SET_STRING</c>).</summary>
    SetString = 1,
    /// <summary>Set parameter binary blob value (<c>FSCONFIG_SET_BINARY</c>).</summary>
    SetBinary = 2,
    /// <summary>Set parameter path relative to dirfd (<c>FSCONFIG_SET_PATH</c>).</summary>
    SetPath = 3,
    /// <summary>Set parameter path with empty-path semantics (<c>FSCONFIG_SET_PATH_EMPTY</c>).</summary>
    SetPathEmpty = 4,
    /// <summary>Set parameter from open file descriptor (<c>FSCONFIG_SET_FD</c>).</summary>
    SetFd = 5,
    /// <summary>Instantiate the superblock (<c>FSCONFIG_CMD_CREATE</c>).</summary>
    CmdCreate = 6,
    /// <summary>Reconfigure an existing superblock (<c>FSCONFIG_CMD_RECONFIGURE</c>).</summary>
    CmdReconfigure = 7,
    /// <summary>Instantiate a brand-new superblock failing if already exists (<c>FSCONFIG_CMD_CREATE_EXCL</c>).</summary>
    CmdCreateExcl = 8,
}

/// <summary>
/// Flags for <c>fsmount(2)</c>.
/// </summary>
[Flags]
public enum FsMountFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Set <c>O_CLOEXEC</c> on the returned mount FD (<c>FSMOUNT_CLOEXEC</c>).</summary>
    CloExec = 0x00000001u,
}

/// <summary>
/// Mount attribute flags for <c>fsmount(2)</c> and <c>mount_setattr(2)</c> (<c>MOUNT_ATTR_*</c>).
/// </summary>
[Flags]
public enum MountAttrFlags : ulong
{
    /// <summary>No mount attributes.</summary>
    None = 0,
    /// <summary>Mount read-only (<c>MOUNT_ATTR_RDONLY</c>).</summary>
    ReadOnly = 0x00000001UL,
    /// <summary>Ignore suid and sgid bits (<c>MOUNT_ATTR_NOSUID</c>).</summary>
    NoSuid = 0x00000002UL,
    /// <summary>Disallow access to device special files (<c>MOUNT_ATTR_NODEV</c>).</summary>
    NoDev = 0x00000004UL,
    /// <summary>Disallow program execution (<c>MOUNT_ATTR_NOEXEC</c>).</summary>
    NoExec = 0x00000008UL,
    /// <summary>Relative access-time updates (<c>MOUNT_ATTR_RELATIME</c>).</summary>
    RelATime = 0x00000000UL,
    /// <summary>Do not update access times (<c>MOUNT_ATTR_NOATIME</c>).</summary>
    NoATime = 0x00000010UL,
    /// <summary>Always update access times (<c>MOUNT_ATTR_STRICTATIME</c>).</summary>
    StrictATime = 0x00000020UL,
    /// <summary>Do not update directory access times (<c>MOUNT_ATTR_NODIRATIME</c>).</summary>
    NoDirATime = 0x00000080UL,
    /// <summary>Apply ID-mapped mount using <c>UsernsFd</c> (<c>MOUNT_ATTR_IDMAP</c>).</summary>
    IdMap = 0x00100000UL,
    /// <summary>Do not follow symbolic links (<c>MOUNT_ATTR_NOSYMFOLLOW</c>).</summary>
    NoSymFollow = 0x00200000UL,
}

/// <summary>
/// Mount propagation types for <see cref="MountAttr.Propagation"/>.
/// </summary>
public enum MountPropagation : ulong
{
    /// <summary>Do not change mount propagation.</summary>
    Unchanged = 0,
    /// <summary>Unbindable mount (<c>MS_UNBINDABLE</c>).</summary>
    Unbindable = 1UL << 17,
    /// <summary>Private mount (<c>MS_PRIVATE</c>).</summary>
    Private = 1UL << 18,
    /// <summary>Slave mount (<c>MS_SLAVE</c>).</summary>
    Slave = 1UL << 19,
    /// <summary>Shared mount (<c>MS_SHARED</c>).</summary>
    Shared = 1UL << 20,
}

/// <summary>
/// Flags for <c>move_mount(2)</c>.
/// </summary>
[Flags]
public enum MoveMountFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Follow symlinks on source path (<c>MOVE_MOUNT_F_SYMLINKS</c>).</summary>
    FromSymlinks = 0x00000001u,
    /// <summary>Follow automounts on source path (<c>MOVE_MOUNT_F_AUTOMOUNTS</c>).</summary>
    FromAutomounts = 0x00000002u,
    /// <summary>Empty source path refers directly to source FD (<c>MOVE_MOUNT_F_EMPTY_PATH</c>).</summary>
    FromEmptyPath = 0x00000004u,
    /// <summary>Follow symlinks on target path (<c>MOVE_MOUNT_T_SYMLINKS</c>).</summary>
    ToSymlinks = 0x00000010u,
    /// <summary>Follow automounts on target path (<c>MOVE_MOUNT_T_AUTOMOUNTS</c>).</summary>
    ToAutomounts = 0x00000020u,
    /// <summary>Empty target path refers directly to target FD (<c>MOVE_MOUNT_T_EMPTY_PATH</c>).</summary>
    ToEmptyPath = 0x00000040u,
    /// <summary>Attach underneath existing mount (<c>MOVE_MOUNT_BENEATH</c>).</summary>
    Beneath = 0x00000200u,
}

/// <summary>
/// Flags for <c>open_tree(2)</c>.
/// </summary>
[Flags]
public enum OpenTreeFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Clone the mount tree into a detached mount FD (<c>OPEN_TREE_CLONE</c>).</summary>
    Clone = 0x00000001u,
    /// <summary>
    /// Clone the mount tree into a new mount namespace, as its root, and return the FD of that namespace
    /// (<c>OPEN_TREE_NAMESPACE</c>, Linux 7.0). Excludes <see cref="Clone"/>. The namespace lives as long as this FD or a
    /// process in it.
    /// </summary>
    Namespace = 0x00000002u,
    /// <summary>Set <c>O_CLOEXEC</c> on the returned FD (<c>OPEN_TREE_CLOEXEC</c>).</summary>
    CloExec = 0x00080000u,
    /// <summary>Do not follow trailing symlink (<c>AT_SYMLINK_NOFOLLOW</c>).</summary>
    SymlinkNoFollow = 0x00000100u,
    /// <summary>Do not automount (<c>AT_NO_AUTOMOUNT</c>).</summary>
    NoAutomount = 0x00000800u,
    /// <summary>Operate directly on dirfd when path is empty (<c>AT_EMPTY_PATH</c>).</summary>
    EmptyPath = 0x00001000u,
    /// <summary>Recursively clone child mounts (<c>AT_RECURSIVE</c>).</summary>
    Recursive = 0x00008000u,
}

/// <summary>
/// Flags for <c>umount2(2)</c>.
/// </summary>
[Flags]
public enum UmountFlags : int
{
    /// <summary>Standard unmount.</summary>
    None = 0,
    /// <summary>Force unmount even if busy (<c>MNT_FORCE</c>).</summary>
    Force = 1,
    /// <summary>Perform lazy detach (<c>MNT_DETACH</c>).</summary>
    Detach = 2,
    /// <summary>Mark mount point as expired (<c>MNT_EXPIRE</c>).</summary>
    Expire = 4,
    /// <summary>Do not dereference target if symlink (<c>UMOUNT_NOFOLLOW</c>).</summary>
    NoFollow = 8,
}

/// <summary>
/// Linux kernel UAPI <c>struct mount_attr</c> (32 bytes, identical layout on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct MountAttr
{
    /// <summary>Mount attributes to set (<c>attr_set</c>).</summary>
    public MountAttrFlags AttrSet;

    /// <summary>Mount attributes to clear (<c>attr_clr</c>).</summary>
    public MountAttrFlags AttrClr;

    /// <summary>Mount propagation mode (<c>propagation</c>).</summary>
    public MountPropagation Propagation;

    /// <summary>User namespace FD when <see cref="MountAttrFlags.IdMap"/> is set (<c>userns_fd</c>).</summary>
    public ulong UsernsFd;
}
