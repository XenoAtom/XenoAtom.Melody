namespace XenoAtom.Melody.Linux.FileSystem;

/// <summary>
/// Modern FD-oriented Linux filesystem and Mount API system call wrappers.
/// </summary>
public static unsafe class LinuxFs
{
    private const int StackPathThreshold = 512;

    /// <summary>
    /// Opens a file relative to <paramref name="dirFd"/> using <c>openat2(2)</c> with explicit resolution rules.
    /// </summary>
    /// <param name="dirFd">A leased directory FD or <see cref="BorrowedFd.AtFdCwd"/>.</param>
    /// <param name="path">UTF-8 path bytes without trailing NUL.</param>
    /// <param name="how">Kernel <see cref="OpenHow"/> specification.</param>
    /// <returns>An <see cref="OwnedFd"/> on success or a <see cref="LinuxError"/> on failure.</returns>
    public static LinuxResult<OwnedFd> OpenAt2(BorrowedFd dirFd, ReadOnlySpan<byte> path, in OpenHow how)
    {
        bool allowEmpty = path.IsEmpty && (how.Flags & 0x200000UL) != 0; // O_PATH
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        OpenHow localHow = how;
        Span<byte> stackBuf = path.Length < StackPathThreshold
            ? stackalloc byte[StackPathThreshold]
            : new byte[path.Length + 1];

        path.CopyTo(stackBuf);
        stackBuf[path.Length] = 0;

        fixed (byte* pPath = stackBuf)
        {
            nint raw = LinuxSyscall.Syscall4(
                LinuxSyscallId.OpenAt2,
                dirFd.RawFd,
                (nint)pPath,
                (nint)(&localHow),
                sizeof(OpenHow));

            if (LinuxError.TryGetError(raw, out var sysErr))
            {
                return sysErr;
            }

            return LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
        }
    }

    /// <summary>
    /// Retrieves extended file metadata via <c>statx(2)</c>.
    /// </summary>
    /// <param name="dirFd">A leased directory/file FD or <see cref="BorrowedFd.AtFdCwd"/>.</param>
    /// <param name="path">UTF-8 path bytes (may be empty when <see cref="StatxAtFlags.EmptyPath"/> is set).</param>
    /// <param name="flags">Lookup flags.</param>
    /// <param name="mask">Requested metadata mask.</param>
    /// <param name="buffer">Receives the populated <see cref="StatxBuffer"/> on success.</param>
    /// <returns><see cref="LinuxResult.Success"/> on success or an error result.</returns>
    public static LinuxResult Statx(
        BorrowedFd dirFd,
        ReadOnlySpan<byte> path,
        StatxAtFlags flags,
        StatxMask mask,
        out StatxBuffer buffer)
    {
        buffer = default;
        bool allowEmpty = (flags & StatxAtFlags.EmptyPath) != 0;
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        Span<byte> stackBuf = path.Length < StackPathThreshold
            ? stackalloc byte[StackPathThreshold]
            : new byte[path.Length + 1];
        path.CopyTo(stackBuf);
        stackBuf[path.Length] = 0;

        fixed (byte* pPath = stackBuf)
        fixed (StatxBuffer* pStatx = &buffer)
        {
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.Statx,
                dirFd.RawFd,
                (nint)pPath,
                (int)flags,
                (nint)(uint)mask,
                (nint)pStatx);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Reads raw <c>linux_dirent64</c> entries from an open directory FD via <c>getdents64(2)</c>.
    /// Use <see cref="GetDents64Enumerator"/> to iterate the returned byte slice without allocations.
    /// </summary>
    /// <param name="dirFd">Open directory FD.</param>
    /// <param name="buffer">Destination buffer to receive directory records.</param>
    /// <returns>The number of bytes read (<c>0</c> indicates end-of-directory), or an error.</returns>
    public static LinuxResult<int> GetDents64(BorrowedFd dirFd, Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        fixed (byte* pBuf = buffer)
        {
            nint raw = LinuxSyscall.Syscall3(
                LinuxSyscallId.GetDents64,
                dirFd.RawFd,
                (nint)pBuf,
                buffer.Length);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>
    /// Renames or atomically exchanges filesystem entries via <c>renameat2(2)</c>.
    /// </summary>
    public static LinuxResult RenameAt2(
        BorrowedFd oldDirFd,
        ReadOnlySpan<byte> oldPath,
        BorrowedFd newDirFd,
        ReadOnlySpan<byte> newPath,
        RenameFlags flags = RenameFlags.None)
    {
        if (!LinuxPath.TryValidate(oldPath, allowEmpty: false, out var err) ||
            !LinuxPath.TryValidate(newPath, allowEmpty: false, out err))
        {
            return err;
        }

        Span<byte> oldBuf = oldPath.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[oldPath.Length + 1];
        Span<byte> newBuf = newPath.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[newPath.Length + 1];
        oldPath.CopyTo(oldBuf);
        oldBuf[oldPath.Length] = 0;
        newPath.CopyTo(newBuf);
        newBuf[newPath.Length] = 0;

        fixed (byte* pOld = oldBuf)
        fixed (byte* pNew = newBuf)
        {
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.RenameAt2,
                oldDirFd.RawFd,
                (nint)pOld,
                newDirFd.RawFd,
                (nint)pNew,
                (nint)(uint)flags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Removes a file or directory relative to <paramref name="dirFd"/> via <c>unlinkat(2)</c>.
    /// </summary>
    public static LinuxResult UnlinkAt(BorrowedFd dirFd, ReadOnlySpan<byte> path, UnlinkAtFlags flags = UnlinkAtFlags.None)
    {
        if (!LinuxPath.TryValidate(path, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.UnlinkAt, dirFd.RawFd, (nint)pPath, (int)flags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Creates a directory relative to <paramref name="dirFd"/> via <c>mkdirat(2)</c>.
    /// </summary>
    public static LinuxResult MkdirAt(BorrowedFd dirFd, ReadOnlySpan<byte> path, uint mode = 0x1ED /* 0755 */)
    {
        if (!LinuxPath.TryValidate(path, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.MkdirAt, dirFd.RawFd, (nint)pPath, (nint)mode);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Creates a symbolic link via <c>symlinkat(2)</c>.
    /// </summary>
    public static LinuxResult SymlinkAt(ReadOnlySpan<byte> target, BorrowedFd newDirFd, ReadOnlySpan<byte> linkPath)
    {
        if (!LinuxPath.TryValidate(target, allowEmpty: false, out var err) ||
            !LinuxPath.TryValidate(linkPath, allowEmpty: false, out err))
        {
            return err;
        }

        Span<byte> targetBuf = target.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[target.Length + 1];
        Span<byte> linkBuf = linkPath.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[linkPath.Length + 1];
        target.CopyTo(targetBuf);
        targetBuf[target.Length] = 0;
        linkPath.CopyTo(linkBuf);
        linkBuf[linkPath.Length] = 0;

        fixed (byte* pTarget = targetBuf)
        fixed (byte* pLink = linkBuf)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.SymlinkAt, (nint)pTarget, newDirFd.RawFd, (nint)pLink);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Reads the target of a symbolic link via <c>readlinkat(2)</c>.
    /// </summary>
    /// <returns>The number of bytes written to <paramref name="buffer"/> (not NUL-terminated), or an error.</returns>
    public static LinuxResult<int> ReadLinkAt(BorrowedFd dirFd, ReadOnlySpan<byte> path, Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        if (!LinuxPath.TryValidate(path, allowEmpty: true, out var err))
        {
            return err;
        }

        Span<byte> pathBuf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(pathBuf);
        pathBuf[path.Length] = 0;

        fixed (byte* pPath = pathBuf)
        fixed (byte* pOut = buffer)
        {
            nint raw = LinuxSyscall.Syscall4(
                LinuxSyscallId.ReadLinkAt,
                dirFd.RawFd,
                (nint)pPath,
                (nint)pOut,
                buffer.Length);
            return LinuxError.TryGetError(raw, out var sysErr) ? sysErr : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>Flushes file data and metadata to storage via <c>fsync(2)</c>.</summary>
    public static LinuxResult Fsync(BorrowedFd fd) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.Fsync, fd.RawFd));

    /// <summary>Flushes file data (and minimal metadata) to storage via <c>fdatasync(2)</c>.</summary>
    public static LinuxResult Fdatasync(BorrowedFd fd) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.Fdatasync, fd.RawFd));

    /// <summary>Synchronizes the entire filesystem containing <paramref name="fd"/> via <c>syncfs(2)</c>.</summary>
    public static LinuxResult SyncFs(BorrowedFd fd) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.SyncFs, fd.RawFd));

    /// <summary>
    /// Drops what the page cache has of a file via <c>posix_fadvise(2)</c>, so that the next read comes from the disk. What is not
    /// written yet stays: call <see cref="Fsync"/> before.
    /// </summary>
    public static LinuxResult DropCache(BorrowedFd fd)
    {
        const int dontNeed = 4; // POSIX_FADV_DONTNEED, for the whole file: offset 0 and length 0
        return LinuxResult.FromRaw(LinuxSyscall.Syscall4(LinuxSyscallId.Fadvise64, fd.RawFd, 0, 0, dontNeed));
    }

    /// <summary>Changes the process working directory to <paramref name="dirFd"/> via <c>fchdir(2)</c>.</summary>
    public static LinuxResult Fchdir(BorrowedFd dirFd) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.Fchdir, dirFd.RawFd));

    /// <summary>Changes permissions of an open file descriptor via <c>fchmod(2)</c>.</summary>
    public static LinuxResult Fchmod(BorrowedFd fd, uint mode) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.Fchmod, fd.RawFd, (nint)(mode & 0xFFFFu)));

    /// <summary>Changes owner and group of an open file descriptor via <c>fchown(2)</c>.</summary>
    public static LinuxResult Fchown(BorrowedFd fd, uint uid, uint gid) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Fchown, fd.RawFd, (nint)uid, (nint)gid));

    /// <summary>Changes permissions of a path relative to <paramref name="dirFd"/> via <c>fchmodat(2)</c>.</summary>
    public static LinuxResult FchmodAt(BorrowedFd dirFd, ReadOnlySpan<byte> path, uint mode)
    {
        if (!LinuxPath.TryValidate(path, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.FchmodAt, dirFd.RawFd, (nint)pPath, (nint)(mode & 0xFFFFu));
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Changes permissions of a path relative to <paramref name="dirFd"/> via <c>fchmodat2(2)</c> (Linux 6.6+),
    /// supporting <c>AT_SYMLINK_NOFOLLOW</c> (<c>0x100</c>) and <c>AT_EMPTY_PATH</c> (<c>0x1000</c>).
    /// </summary>
    public static LinuxResult FchmodAt2(BorrowedFd dirFd, ReadOnlySpan<byte> path, uint mode, uint atFlags = 0)
    {
        bool allowEmpty = (atFlags & 0x1000u) != 0;
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall4(
                LinuxSyscallId.FchmodAt2,
                dirFd.RawFd,
                (nint)pPath,
                (nint)(mode & 0xFFFFu),
                (nint)atFlags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>
    /// Changes owner and group of a path relative to <paramref name="dirFd"/> via <c>fchownat(2)</c>,
    /// supporting <c>AT_SYMLINK_NOFOLLOW</c> (<c>0x100</c>) and <c>AT_EMPTY_PATH</c> (<c>0x1000</c>).
    /// </summary>
    public static LinuxResult FchownAt(BorrowedFd dirFd, ReadOnlySpan<byte> path, uint uid, uint gid, uint atFlags = 0)
    {
        bool allowEmpty = (atFlags & 0x1000u) != 0;
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.FchownAt,
                dirFd.RawFd,
                (nint)pPath,
                (nint)uid,
                (nint)gid,
                (nint)atFlags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Opens a new filesystem configuration context via <c>fsopen(2)</c>.</summary>
    public static LinuxResult<OwnedFd> FsOpen(ReadOnlySpan<byte> fsName, FsOpenFlags flags = FsOpenFlags.CloExec)
    {
        if (!LinuxPath.TryValidate(fsName, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = fsName.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[fsName.Length + 1];
        fsName.CopyTo(buf);
        buf[fsName.Length] = 0;

        fixed (byte* pName = buf)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.FsOpen, (nint)pName, (nint)(uint)flags);
            return LinuxError.TryGetError(raw, out var sysErr)
                ? sysErr
                : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
        }
    }

    /// <summary>Configures a filesystem context opened by <see cref="FsOpen"/> via <c>fsconfig(2)</c>.</summary>
    public static LinuxResult FsConfig(
        BorrowedFd fsFd,
        FsConfigCommand cmd,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> value = default,
        int aux = 0)
    {
        bool keyAllowedEmpty = cmd is FsConfigCommand.CmdCreate or FsConfigCommand.CmdReconfigure or FsConfigCommand.CmdCreateExcl;
        if (!key.IsEmpty && !LinuxPath.TryValidate(key, allowEmpty: false, out var keyErr))
        {
            return keyErr;
        }

        if (key.IsEmpty && !keyAllowedEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        bool isBinary = cmd == FsConfigCommand.SetBinary;
        if (!value.IsEmpty && !isBinary && !LinuxPath.TryValidate(value, allowEmpty: true, out var valErr))
        {
            return valErr;
        }

        Span<byte> keyBuf = key.IsEmpty
            ? Span<byte>.Empty
            : (key.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[key.Length + 1]);
        if (!key.IsEmpty)
        {
            key.CopyTo(keyBuf);
            keyBuf[key.Length] = 0;
        }

        bool stringValue = cmd is FsConfigCommand.SetString or FsConfigCommand.SetPath or FsConfigCommand.SetPathEmpty;
        Span<byte> valBuf = stringValue
            ? (value.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[value.Length + 1])
            : Span<byte>.Empty;
        if (stringValue)
        {
            value.CopyTo(valBuf);
            valBuf[value.Length] = 0;
        }

        fixed (byte* pKey = keyBuf)
        fixed (byte* pValStr = valBuf)
        fixed (byte* pValBin = value)
        {
            nint keyPtr = key.IsEmpty ? 0 : (nint)pKey;
            nint valPtr = stringValue ? (nint)pValStr : (isBinary ? (nint)pValBin : 0);
            int auxVal = isBinary ? value.Length : aux;

            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.FsConfig,
                fsFd.RawFd,
                (nint)(uint)cmd,
                keyPtr,
                valPtr,
                auxVal);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Creates a detached mount object FD from a configured filesystem context via <c>fsmount(2)</c>.</summary>
    public static LinuxResult<OwnedFd> FsMount(
        BorrowedFd fsFd,
        FsMountFlags flags = FsMountFlags.CloExec,
        MountAttrFlags attrFlags = MountAttrFlags.None)
    {
        if ((ulong)attrFlags > uint.MaxValue) return LinuxError.InvalidArgument;
        nint raw = LinuxSyscall.Syscall3(
            LinuxSyscallId.FsMount,
            fsFd.RawFd,
            (nint)(uint)flags,
            (nint)(uint)attrFlags);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Attaches or moves a mount object into the filesystem tree via <c>move_mount(2)</c>.</summary>
    public static LinuxResult MoveMount(
        BorrowedFd fromDirFd,
        ReadOnlySpan<byte> fromPath,
        BorrowedFd toDirFd,
        ReadOnlySpan<byte> toPath,
        MoveMountFlags flags = MoveMountFlags.None)
    {
        bool fromAllowEmpty = (flags & MoveMountFlags.FromEmptyPath) != 0;
        bool toAllowEmpty = (flags & MoveMountFlags.ToEmptyPath) != 0;
        if (!LinuxPath.TryValidate(fromPath, fromAllowEmpty, out var err) ||
            !LinuxPath.TryValidate(toPath, toAllowEmpty, out err))
        {
            return err;
        }

        Span<byte> fromBuf = fromPath.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[fromPath.Length + 1];
        Span<byte> toBuf = toPath.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[toPath.Length + 1];
        fromPath.CopyTo(fromBuf);
        fromBuf[fromPath.Length] = 0;
        toPath.CopyTo(toBuf);
        toBuf[toPath.Length] = 0;

        fixed (byte* pFrom = fromBuf)
        fixed (byte* pTo = toBuf)
        {
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.MoveMount,
                fromDirFd.RawFd,
                (nint)pFrom,
                toDirFd.RawFd,
                (nint)pTo,
                (nint)(uint)flags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Opens or clones a mount tree into a file descriptor via <c>open_tree(2)</c>.</summary>
    public static LinuxResult<OwnedFd> OpenTree(BorrowedFd dirFd, ReadOnlySpan<byte> path, OpenTreeFlags flags)
    {
        bool allowEmpty = (flags & OpenTreeFlags.EmptyPath) != 0;
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.OpenTree, dirFd.RawFd, (nint)pPath, (nint)(uint)flags);
            return LinuxError.TryGetError(raw, out var sysErr)
                ? sysErr
                : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
        }
    }

    /// <summary>Updates mount attributes (read-only, nosuid, nodev, noexec, propagation, ID mapping) via <c>mount_setattr(2)</c>.</summary>
    public static LinuxResult MountSetAttr(
        BorrowedFd dirFd,
        ReadOnlySpan<byte> path,
        uint atFlags,
        in MountAttr attr)
    {
        bool allowEmpty = (atFlags & 0x1000u) != 0; // AT_EMPTY_PATH
        if (!LinuxPath.TryValidate(path, allowEmpty, out var err))
        {
            return err;
        }

        MountAttr localAttr = attr;
        Span<byte> buf = path.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[path.Length + 1];
        path.CopyTo(buf);
        buf[path.Length] = 0;

        fixed (byte* pPath = buf)
        {
            nint raw = LinuxSyscall.Syscall5(
                LinuxSyscallId.MountSetAttr,
                dirFd.RawFd,
                (nint)pPath,
                (nint)atFlags,
                (nint)(&localAttr),
                sizeof(MountAttr));
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Unmounts a target mount point via <c>umount2(2)</c>.</summary>
    public static LinuxResult Umount2(ReadOnlySpan<byte> target, UmountFlags flags = UmountFlags.None)
    {
        if (!LinuxPath.TryValidate(target, allowEmpty: false, out var err))
        {
            return err;
        }

        Span<byte> buf = target.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[target.Length + 1];
        target.CopyTo(buf);
        buf[target.Length] = 0;

        fixed (byte* pTarget = buf)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.Umount2, (nint)pTarget, (int)flags);
            return LinuxResult.FromRaw(raw);
        }
    }

    /// <summary>Changes the root mount of the current mount namespace via <c>pivot_root(2)</c>.</summary>
    public static LinuxResult PivotRoot(ReadOnlySpan<byte> newRoot, ReadOnlySpan<byte> putOld)
    {
        if (!LinuxPath.TryValidate(newRoot, allowEmpty: false, out var err) ||
            !LinuxPath.TryValidate(putOld, allowEmpty: false, out err))
        {
            return err;
        }

        Span<byte> newBuf = newRoot.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[newRoot.Length + 1];
        Span<byte> oldBuf = putOld.Length < StackPathThreshold ? stackalloc byte[StackPathThreshold] : new byte[putOld.Length + 1];
        newRoot.CopyTo(newBuf);
        newBuf[newRoot.Length] = 0;
        putOld.CopyTo(oldBuf);
        oldBuf[putOld.Length] = 0;

        fixed (byte* pNew = newBuf)
        fixed (byte* pOld = oldBuf)
        {
            nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.PivotRoot, (nint)pNew, (nint)pOld);
            return LinuxResult.FromRaw(raw);
        }
    }
}
