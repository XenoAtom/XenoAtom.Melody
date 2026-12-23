// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Gives the state directory of a service to the user of the service. The data belongs to the id of a service, and System decides who its user is: a package that replaces a service of
/// the image runs as the user of that service, and gets a user of its own when a later image no longer has it; a later image can have a service that was a package before. Only for the
/// state directories of services: <see cref="PrivateDirectory"/> still refuses a directory of another owner everywhere else.
/// </summary>
/// <remarks>
/// Everything in the directory that belongs to somebody else than root changes, without looking at who it is. Only the earlier users of this id can have written there: a service sees no
/// other state directory, and the kernel refuses a hard link from another mount, which each state directory is in the sandbox.
/// </remarks>
internal static class StateOwner
{
    /// <summary>The deepest folder in a state directory. Each level keeps a descriptor open while its content is walked.</summary>
    internal const int MaxDepth = 256;

    /// <summary>
    /// The owner of a state directory while its content is given to another user: no service is this user, and <see cref="PrivateDirectory"/> refuses it. A start after a power cut finds it,
    /// also on the other copy of the system that goes back to the user from before, and does it again.
    /// </summary>
    internal const uint Nobody = 65534;

    private const uint AtSymlinkNoFollow = 0x100;

    // The name of one entry of a folder that is open: no link, and no other file system.
    private static readonly OpenHow s_folder = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
        resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks | ResolveFlags.NoCrossMount);

    /// <summary>Finds whether the state directory of a service belongs to another user. It is one <c>statx</c>, which follows no link, so it can run before each start.</summary>
    /// <param name="path">The state directory, such as <c>/melody/state/sample.clock</c>.</param>
    /// <param name="uid">The user of the service.</param>
    /// <returns>The other owner, or <see langword="null"/> when there is no directory, or it belongs to the user or to root.</returns>
    /// <exception cref="LinuxException">The directory cannot be read.</exception>
    internal static uint? FindOtherOwner(string path, uint uid)
    {
        LinuxResult found = LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow, StatxMask.Type | StatxMask.Uid, out StatxBuffer stat);
        if (found.IsError && found.Error == LinuxError.NoSuchFileOrDirectory) return null;
        found.ThrowIfError($"read the owner of '{path}'");

        // Something else than a directory is refused by PrivateDirectory, with its own error.
        return !stat.IsDirectory || stat.Uid == 0 || stat.Uid == uid ? null : stat.Uid;
    }

    /// <summary>
    /// Gives the state directory and all its content to the user: first the directory to <see cref="Nobody"/>, then what is in it, folder by folder, and the directory itself last. A start
    /// after a power cut in between finds <see cref="Nobody"/>, whatever its user is, and does it again. It follows no link: a link gets the user, and what it points to keeps its owner.
    /// It crosses no mount, and what belongs to root keeps its owner.
    /// </summary>
    /// <param name="path">The state directory. Its parents must belong to root, and nobody else may write in them.</param>
    /// <param name="uid">The user, who also becomes the group.</param>
    /// <returns>How many files and folders have changed.</returns>
    /// <exception cref="LinuxException">A file or a folder cannot be read or changed.</exception>
    /// <exception cref="IOException">A folder is deeper than <see cref="MaxDepth"/>, or the kernel has listed it wrong.</exception>
    /// <exception cref="UnauthorizedAccessException">A parent belongs to somebody else, or others may write in it.</exception>
    internal static long GiveTo(string path, uint uid)
    {
        // A folder, and where its list goes on after the folder in it that is walked now. Nothing is looked up by its path again.
        var folders = new Stack<(OwnedFd Folder, long Next)>();
        folders.Push((PrivateDirectory.OpenExisting(path), 0));
        byte[] buffer = new byte[32 * 1024];
        long changed = 0;
        try
        {
            using (FdLease lease = folders.Peek().Folder.Borrow())
            {
                LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Uid, out StatxBuffer stat).ThrowIfError($"read the owner of '{path}'");
                if (stat.Uid != 0 && stat.Uid != uid && stat.Uid != Nobody)
                {
                    LinuxFs.Fchown(lease.Fd, Nobody, Nobody).ThrowIfError($"give '{path}' to nobody while its content changes");
                    LinuxFs.Fsync(lease.Fd).ThrowIfError($"write the owner of '{path}' to the disk");
                }
            }

            while (folders.Count > 0)
            {
                (OwnedFd folder, long next) = folders.Peek();
                OwnedFd? inner = null;
                using (FdLease lease = folder.Borrow())
                {
                    LinuxIO.LSeek(lease.Fd, next, SeekWhence.Set).ThrowIfError($"go on in a folder of '{path}'");
                    while (inner is null)
                    {
                        int length = LinuxFs.GetDents64(lease.Fd, buffer).ThrowIfError($"list a folder of '{path}'");
                        if (length == 0) break;
                        var entries = new GetDents64Enumerator(buffer.AsSpan(0, length));
                        while (entries.MoveNext())
                        {
                            LinuxDirectoryEntry entry = entries.Current;
                            if (entry.IsDotOrDotDot) continue;
                            LinuxResult found = LinuxFs.Statx(lease.Fd, entry.Name, StatxAtFlags.SymlinkNoFollow, StatxMask.Type | StatxMask.Uid, out StatxBuffer stat);
                            if (found.IsError && found.Error == LinuxError.NoSuchFileOrDirectory) continue;
                            found.ThrowIfError($"read the owner of a file in '{path}'");
                            if ((stat.Attributes & StatxAttributes.MountRoot) != 0) continue;
                            if (stat.IsDirectory)
                            {
                                if (folders.Count >= MaxDepth) throw new IOException($"'{path}' has folders more than {MaxDepth} levels deep.");
                                inner = LinuxFs.OpenAt2(lease.Fd, entry.Name, in s_folder).ThrowIfError($"open a folder in '{path}'");
                                folders.Pop();
                                folders.Push((folder, entry.Offset));
                                break;
                            }
                            if (stat.Uid != 0 && stat.Uid != uid)
                            {
                                LinuxFs.FchownAt(lease.Fd, entry.Name, uid, uid, AtSymlinkNoFollow).ThrowIfError($"give a file in '{path}' to the user {uid}");
                                changed++;
                            }
                        }
                        if (entries.IsMalformed) throw new IOException($"The kernel has listed a folder of '{path}' wrong.");
                    }
                }
                if (inner is not null)
                {
                    folders.Push((inner, 0));
                    continue;
                }

                // Everything in it has its user: the folder itself is last. The state directory waits until all of its content is on the disk.
                folders.Pop();
                bool isState = folders.Count == 0;
                using (folder)
                using (FdLease lease = folder.Borrow())
                {
                    LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Uid, out StatxBuffer stat).ThrowIfError($"read the owner of a folder in '{path}'");
                    if (stat.Uid != 0 && stat.Uid != uid)
                    {
                        if (isState) LinuxFs.SyncFs(lease.Fd).ThrowIfError($"write the owners in '{path}' to the disk");
                        LinuxFs.Fchown(lease.Fd, uid, uid).ThrowIfError($"give a folder in '{path}' to the user {uid}");
                        if (isState) LinuxFs.Fsync(lease.Fd).ThrowIfError($"write the owner of '{path}' to the disk");
                        changed++;
                    }
                }
            }
            return changed;
        }
        finally
        {
            foreach ((OwnedFd folder, _) in folders) folder.Dispose();
        }
    }
}
