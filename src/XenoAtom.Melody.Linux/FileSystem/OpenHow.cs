using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.FileSystem;

/// <summary>
/// Architecture-independent file open flags translated to exact Linux kernel ABI bits per architecture
/// (notably <c>O_DIRECTORY</c>, <c>O_NOFOLLOW</c>, <c>O_DIRECT</c>, and <c>O_LARGEFILE</c> differ between <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[Flags]
public enum OpenFlags : ulong
{
    /// <summary>Open read-only (<c>O_RDONLY</c>).</summary>
    ReadOnly = 0,

    /// <summary>Open write-only (<c>O_WRONLY</c>).</summary>
    WriteOnly = 1UL << 0,

    /// <summary>Open read-write (<c>O_RDWR</c>).</summary>
    ReadWrite = 1UL << 1,

    /// <summary>Create file if it does not exist (<c>O_CREAT</c>).</summary>
    Create = 1UL << 2,

    /// <summary>Fail if file already exists when combined with <see cref="Create"/> (<c>O_EXCL</c>).</summary>
    Exclusive = 1UL << 3,

    /// <summary>Do not assign controlling terminal (<c>O_NOCTTY</c>).</summary>
    NoControllingTerminal = 1UL << 4,

    /// <summary>Truncate existing regular file to length 0 (<c>O_TRUNC</c>).</summary>
    Truncate = 1UL << 5,

    /// <summary>Append writes to end of file (<c>O_APPEND</c>).</summary>
    Append = 1UL << 6,

    /// <summary>Non-blocking I/O (<c>O_NONBLOCK</c>).</summary>
    NonBlocking = 1UL << 7,

    /// <summary>Synchronized data integrity writes (<c>O_DSYNC</c>).</summary>
    DataSync = 1UL << 8,

    /// <summary>Fail if target is not a directory (<c>O_DIRECTORY</c>).</summary>
    Directory = 1UL << 9,

    /// <summary>Do not follow trailing symbolic link (<c>O_NOFOLLOW</c>).</summary>
    NoFollow = 1UL << 10,

    /// <summary>Set close-on-exec atomically (<c>O_CLOEXEC</c>).</summary>
    CloExec = 1UL << 11,

    /// <summary>Direct I/O bypassing page cache (<c>O_DIRECT</c>).</summary>
    Direct = 1UL << 12,

    /// <summary>Open path descriptor without read/write permission (<c>O_PATH</c>).</summary>
    Path = 1UL << 13,

    /// <summary>Create unnamed temporary file (<c>O_TMPFILE</c>; implicitly includes <c>O_DIRECTORY</c>).</summary>
    TmpFile = 1UL << 14,

    /// <summary>Do not update file access time (<c>O_NOATIME</c>).</summary>
    NoAccessTime = 1UL << 15,

    /// <summary>Full synchronized file integrity writes (<c>O_SYNC</c>).</summary>
    Sync = 1UL << 16,
}

/// <summary>
/// Path resolution restriction flags for <c>openat2(2)</c> (<c>RESOLVE_*</c>).
/// </summary>
[Flags]
public enum ResolveFlags : ulong
{
    /// <summary>No extra path resolution restrictions.</summary>
    None = 0,

    /// <summary>Block mount-point crossings during path resolution (<c>RESOLVE_NO_XDEV</c>).</summary>
    NoCrossMount = 0x01,

    /// <summary>Block resolution of magic links such as <c>/proc/*/fd/*</c> (<c>RESOLVE_NO_MAGICLINKS</c>).</summary>
    NoMagicLinks = 0x02,

    /// <summary>Block resolution of all symbolic links (<c>RESOLVE_NO_SYMLINKS</c>).</summary>
    NoSymlinks = 0x04,

    /// <summary>Confine resolution strictly beneath the directory FD (<c>RESOLVE_BENEATH</c>).</summary>
    Beneath = 0x08,

    /// <summary>Treat the directory FD as the root directory during resolution (<c>RESOLVE_IN_ROOT</c>).</summary>
    InRoot = 0x10,

    /// <summary>Only succeed if lookup can be completed from cached VFS state (<c>RESOLVE_CACHED</c>).</summary>
    Cached = 0x20,
}

/// <summary>
/// Flags for <c>renameat2(2)</c>.
/// </summary>
[Flags]
public enum RenameFlags : uint
{
    /// <summary>Standard rename replacing destination if it exists.</summary>
    None = 0,

    /// <summary>Do not overwrite an existing target (<c>RENAME_NOREPLACE</c>).</summary>
    NoReplace = 1u << 0,

    /// <summary>Atomically exchange source and destination (<c>RENAME_EXCHANGE</c>).</summary>
    Exchange = 1u << 1,

    /// <summary>Create a whiteout object at the source path (<c>RENAME_WHITEOUT</c>).</summary>
    Whiteout = 1u << 2,
}

/// <summary>
/// Flags for <c>unlinkat(2)</c>.
/// </summary>
[Flags]
public enum UnlinkAtFlags : int
{
    /// <summary>Unlink a non-directory entry.</summary>
    None = 0,

    /// <summary>Remove a directory (<c>AT_REMOVEDIR</c>).</summary>
    RemoveDir = 0x200,
}

/// <summary>
/// Linux kernel UAPI <c>struct open_how</c> (24 bytes, identical layout on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct OpenHow
{
    /// <summary>Kernel <c>O_*</c> open flags bitmask.</summary>
    public ulong Flags;

    /// <summary>File creation mode bits when <c>O_CREAT</c> or <c>O_TMPFILE</c> is set; must be 0 otherwise.</summary>
    public ulong Mode;

    /// <summary>Kernel <c>RESOLVE_*</c> path resolution flags.</summary>
    public ulong Resolve;

    /// <summary>
    /// Creates an <see cref="OpenHow"/> for read-only, <c>O_CLOEXEC</c> access confined beneath the directory FD
    /// with magic links blocked.
    /// </summary>
    public static OpenHow ReadOnlyBeneath => Create(
        OpenFlags.ReadOnly | OpenFlags.CloExec,
        mode: 0,
        ResolveFlags.Beneath | ResolveFlags.NoMagicLinks);

    /// <summary>
    /// Creates an <see cref="OpenHow"/> for read-write, <c>O_CLOEXEC</c> access confined beneath the directory FD
    /// with magic links blocked.
    /// </summary>
    public static OpenHow ReadWriteBeneath => Create(
        OpenFlags.ReadWrite | OpenFlags.CloExec,
        mode: 0,
        ResolveFlags.Beneath | ResolveFlags.NoMagicLinks);

    /// <summary>
    /// Creates an <see cref="OpenHow"/> for opening a directory FD with <c>O_DIRECTORY | O_CLOEXEC</c> confined beneath the parent directory FD.
    /// </summary>
    public static OpenHow DirectoryBeneath => Create(
        OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec,
        mode: 0,
        ResolveFlags.Beneath | ResolveFlags.NoMagicLinks);

    /// <summary>
    /// Creates an <see cref="OpenHow"/> translating architecture-independent <see cref="OpenFlags"/> into kernel ABI flags for the current architecture.
    /// </summary>
    /// <param name="flags">Architecture-independent open flags.</param>
    /// <param name="mode">POSIX mode bits when creating files (otherwise 0).</param>
    /// <param name="resolve">Path resolution restriction flags.</param>
    /// <returns>An initialized <see cref="OpenHow"/>.</returns>
    public static OpenHow Create(OpenFlags flags, ulong mode = 0, ResolveFlags resolve = ResolveFlags.None) =>
        Create(flags, mode, resolve, LinuxRuntimeInfo.CurrentArchitecture);

    /// <summary>
    /// Creates an <see cref="OpenHow"/> translating architecture-independent <see cref="OpenFlags"/> into kernel ABI flags for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="flags">Architecture-independent open flags.</param>
    /// <param name="mode">POSIX mode bits when creating files (otherwise 0).</param>
    /// <param name="resolve">Path resolution restriction flags.</param>
    /// <param name="architecture">Target Linux CPU architecture.</param>
    /// <returns>An initialized <see cref="OpenHow"/>.</returns>
    public static OpenHow Create(OpenFlags flags, ulong mode, ResolveFlags resolve, LinuxArchitecture architecture)
    {
        return new OpenHow
        {
            Flags = ToKernelOpenFlags(flags, architecture),
            Mode = mode,
            Resolve = (ulong)resolve,
        };
    }

    /// <summary>
    /// Translates architecture-independent <see cref="OpenFlags"/> into Linux kernel <c>O_*</c> bits for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="flags">Architecture-independent open flags.</param>
    /// <param name="architecture">Target Linux architecture.</param>
    /// <returns>Kernel <c>O_*</c> bitmask.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The architecture or flags are unsupported.</exception>
    /// <exception cref="ArgumentException">ReadWrite and WriteOnly are both selected.</exception>
    public static ulong ToKernelOpenFlags(OpenFlags flags, LinuxArchitecture architecture)
    {
        if (architecture is not (LinuxArchitecture.X64 or LinuxArchitecture.Arm64))
            throw new ArgumentOutOfRangeException(nameof(architecture));
        if (((ulong)flags & ~0x1FFFFUL) != 0)
            throw new ArgumentOutOfRangeException(nameof(flags));
        if ((flags & (OpenFlags.ReadWrite | OpenFlags.WriteOnly)) == (OpenFlags.ReadWrite | OpenFlags.WriteOnly))
            throw new ArgumentException("ReadWrite and WriteOnly are mutually exclusive.", nameof(flags));
        bool isArm64 = architecture == LinuxArchitecture.Arm64;

        ulong k = 0;
        if ((flags & OpenFlags.ReadWrite) != 0)
        {
            k |= 2; // O_RDWR
        }
        else if ((flags & OpenFlags.WriteOnly) != 0)
        {
            k |= 1; // O_WRONLY
        }

        if ((flags & OpenFlags.Create) != 0) k |= 0x40;          // 0100
        if ((flags & OpenFlags.Exclusive) != 0) k |= 0x80;       // 0200
        if ((flags & OpenFlags.NoControllingTerminal) != 0) k |= 0x100; // 0400
        if ((flags & OpenFlags.Truncate) != 0) k |= 0x200;       // 01000
        if ((flags & OpenFlags.Append) != 0) k |= 0x400;         // 02000
        if ((flags & OpenFlags.NonBlocking) != 0) k |= 0x800;    // 04000
        if ((flags & OpenFlags.DataSync) != 0) k |= 0x1000;      // 010000
        if ((flags & OpenFlags.Sync) != 0) k |= 0x101000;        // __O_SYNC | O_DSYNC
        if ((flags & OpenFlags.NoAccessTime) != 0) k |= 0x40000; // 01000000
        if ((flags & OpenFlags.CloExec) != 0) k |= 0x80000;      // 02000000
        if ((flags & OpenFlags.Path) != 0) k |= 0x200000;        // 010000000

        // Architecture-specific flags (x86_64 vs aarch64)
        ulong oDirect = isArm64 ? 0x10000UL : 0x4000UL;
        ulong oDirectory = isArm64 ? 0x4000UL : 0x10000UL;
        ulong oNoFollow = isArm64 ? 0x8000UL : 0x20000UL;

        if ((flags & OpenFlags.Direct) != 0) k |= oDirect;
        if ((flags & OpenFlags.Directory) != 0) k |= oDirectory;
        if ((flags & OpenFlags.NoFollow) != 0) k |= oNoFollow;
        if ((flags & OpenFlags.TmpFile) != 0) k |= 0x400000UL | oDirectory; // __O_TMPFILE | O_DIRECTORY

        return k;
    }
}
