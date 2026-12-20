// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.SystemHost;

// Setup shared by the demo and SDK runner. Never mkdir/chown through an untrusted
// pathname: pin each ancestor and reject links before creating the next segment.
internal static partial class PrivateDirectory
{
    internal static OwnedFd OpenOrCreate(string path, uint uid = 0, uint gid = 0)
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
                var mkdir = LinuxFs.MkdirAt(parent.Fd, name, leaf && uid != 0 ? 0x1C0u : 0x1EDu); // 0700 / 0755
                if (mkdir.IsError && mkdir.Error != LinuxError.FileExists)
                    mkdir.ThrowIfError("create private directory");

                var childHow = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
                    resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks |
                        (leaf ? ResolveFlags.NoCrossMount : ResolveFlags.None));
                OwnedFd next = LinuxFs.OpenAt2(parent.Fd, name, in childHow).ThrowIfError("open private directory without links");
                current.Dispose();
                current = next;
            }

            using (var leaf = current.Borrow())
            {
                LinuxFs.Statx(leaf.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var stat).ThrowIfError("stat private directory");
                if (stat.Uid != 0 && stat.Uid != uid)
                    throw new UnauthorizedAccessException("Private directory has an unexpected owner.");
                if (Fchown(leaf.RawFd, uid, gid) != 0 || Fchmod(leaf.RawFd, uid == 0 ? 0x1EDu : 0x1C0u) != 0)
                    throw new IOException($"Unable to set private directory identity/mode (errno={Marshal.GetLastPInvokeError()}).");
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    // Root-owned sticky /tmp is safe for creation: another UID cannot rename our entries.
    internal static bool IsTrustedParent(uint uid, ushort mode) =>
        uid == 0 && ((mode & 0x12) == 0 || (mode & 0x200) != 0);

    [LibraryImport("libc", EntryPoint = "fchown", SetLastError = true)]
    private static partial int Fchown(int fd, uint uid, uint gid);

    [LibraryImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static partial int Fchmod(int fd, uint mode);
}
