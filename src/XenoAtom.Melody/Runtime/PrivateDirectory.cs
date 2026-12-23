// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Runtime;

// Setup shared by the services, the demo and the SDK runner. Never mkdir/chown through an untrusted
// pathname: pin each ancestor and reject links before creating the next segment.
internal static class PrivateDirectory
{
    internal static OwnedFd OpenOrCreate(string path, uint uid = 0, uint gid = 0)
    {
        OwnedFd current = Open(path, isCreated: true, leafMode: uid != 0 ? 0x1C0u : 0x1EDu); // 0700 / 0755
        try
        {
            using (var leaf = current.Borrow())
            {
                LinuxFs.Statx(leaf.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var stat).ThrowIfError("stat private directory");
                if (stat.Uid != 0 && stat.Uid != uid)
                    throw new UnauthorizedAccessException("Private directory has an unexpected owner.");
                LinuxFs.Fchown(leaf.Fd, uid, gid).ThrowIfError("set the owner of a private directory");
                LinuxFs.Fchmod(leaf.Fd, uid == 0 ? 0x1EDu : 0x1C0u).ThrowIfError("set the mode of a private directory");
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>Opens a directory that exists, with the checks of <see cref="OpenOrCreate"/> on the way, but without creating or changing anything, and whoever its owner is.</summary>
    /// <param name="path">The directory, as a canonical absolute path.</param>
    /// <returns>The directory.</returns>
    /// <exception cref="ArgumentException">The path is not canonical.</exception>
    /// <exception cref="UnauthorizedAccessException">A parent belongs to somebody else than root, or others may write in it.</exception>
    /// <exception cref="LinuxException">It does not exist, a part of it is a link, or it is on another file system than its parent.</exception>
    internal static OwnedFd OpenExisting(string path) => Open(path, isCreated: false, leafMode: 0);

    /// <summary>Opens each part of the path in the one before, from the root: a parent must belong to root and not be freely writable, and no part may be a link.</summary>
    private static OwnedFd Open(string path, bool isCreated, uint leafMode)
    {
        if (!path.StartsWith('/') || path == "/" || path.Contains('\\') || path.Contains('\0') ||
            path[1..].Split('/').Any(static part => part.Length == 0 || part is "." or ".."))
            throw new ArgumentException("Expected a canonical non-root Linux directory.", nameof(path));

        var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
            resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        OwnedFd current = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8, in how).ThrowIfError("open private directory root");
        try
        {
            string[] parts = path[1..].Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                using var parent = current.Borrow();
                LinuxFs.Statx(parent.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var parentStat)
                    .ThrowIfError("stat private directory parent");
                if (!IsTrustedParent(parentStat.Uid, parentStat.Mode))
                    throw new UnauthorizedAccessException("Private directory ancestors must be supervisor-owned and not freely writable.");

                byte[] name = Encoding.UTF8.GetBytes(parts[i]);
                bool leaf = i == parts.Length - 1;
                if (isCreated)
                {
                    var mkdir = LinuxFs.MkdirAt(parent.Fd, name, leaf ? leafMode : 0x1EDu);
                    if (mkdir.IsError && mkdir.Error != LinuxError.FileExists)
                        mkdir.ThrowIfError("create private directory");
                }

                var childHow = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
                    resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks |
                        (leaf ? ResolveFlags.NoCrossMount : ResolveFlags.None));
                OwnedFd next = LinuxFs.OpenAt2(parent.Fd, name, in childHow).ThrowIfError("open private directory without links");
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>Creates a directory that only its owner can enter, or restricts an existing one. Its parent must belong to somebody who is trusted.</summary>
    /// <exception cref="UnauthorizedAccessException">It is a link, or belongs to somebody else.</exception>
    /// <exception cref="IOException">It cannot be created.</exception>
    internal static void CreateOrRestrict(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, OwnerOnly);
        // Do not chmod the target of a link, or trust the directory of another owner.
        if (OperatingSystem.IsLinux() &&
            (LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow,
                StatxMask.Type | StatxMask.Uid, out StatxBuffer stat).IsError || !stat.IsDirectory || stat.Uid != LinuxProcess.GetEuid()))
        {
            throw new UnauthorizedAccessException($"Expected a private directory at '{path}'.");
        }

        File.SetUnixFileMode(path, OwnerOnly);
    }

    // Root-owned sticky /tmp is safe for creation: another UID cannot rename our entries.
    internal static bool IsTrustedParent(uint uid, ushort mode) =>
        uid == 0 && ((mode & 0x12) == 0 || (mode & 0x200) != 0);
}
