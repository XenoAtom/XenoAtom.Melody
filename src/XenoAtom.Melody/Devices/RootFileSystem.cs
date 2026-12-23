// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Result of making the system image the read-only root.
/// </summary>
/// <param name="Succeeded">Whether <c>/</c> is now the read-only image.</param>
/// <param name="Error">Why the root did not change, or what was left behind after it did. <see langword="null"/> when there is nothing to report.</param>
/// <param name="ReleasedBytes">Estimated drop in system-wide shared memory while deleting initramfs files.</param>
public sealed record RootEntryResult(bool Succeeded, string? Error, long ReleasedBytes);

/// <summary>
/// Leaves the writable initramfs behind once early boot is done. In every boot mode <c>/</c> becomes a read-only image,
/// and the only writable places are the filesystems mounted over it.
/// </summary>
public static class RootFileSystem
{
    /// <summary>
    /// Mountpoint of the image itself, without the filesystems that cover it once it is the root: the seed of
    /// <c>/melody</c> and the shared framework of the image stay readable here.
    /// </summary>
    /// <remarks>
    /// Never grant this path to a confined component. It is the same inode as <c>/</c>, and a Landlock rule applies to an
    /// inode: the rule would open the whole system.
    /// </remarks>
    public const string ImagePath = "/mnt/os";

    // Filesystems mounted by EarlySystemInit, with the ones mounted below them (/dev/pts, /dev/shm, /sys/fs/cgroup).
    private static readonly string[] RuntimeMounts = ["/proc", "/sys", "/dev", "/run", "/tmp"];

    /// <summary>
    /// Gets the directories an image needs to be a root. Nothing can be created in it, so the mountpoints must exist.
    /// </summary>
    public static IReadOnlyList<string> RequiredDirectories { get; } =
        [.. RuntimeMounts, ImagePath, "/melody", "/etc", "/lib/modules", "/usr"];

    /// <summary>
    /// Replaces the initramfs by the image mounted on <see cref="ImagePath"/> with <c>pivot_root(2)</c>, detaches the
    /// initramfs and deletes its files.
    /// </summary>
    /// <remarks>
    /// Until <c>pivot_root</c> succeeds, the initramfs and its mounts do not change. On failure, the image is detached and
    /// the caller continues in the initramfs.
    /// </remarks>
    /// <returns>The result. It succeeds with an error message when only the cleanup of the initramfs failed.</returns>
    /// <exception cref="LinuxException">A failed image could not be detached.</exception>
    public static RootEntryResult SwitchToImage()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return Failed("a root can only be switched on Linux");
        }

        return PivotTo(ImagePath, deleteInitramfs: true);
    }

    /// <summary>
    /// Detaches the image mounted on <see cref="ImagePath"/> when it cannot be the root.
    /// </summary>
    /// <exception cref="LinuxException">The image could not be detached.</exception>
    private static void DetachImage() => DetachImage(ImagePath);

    private static void DetachImage(string path) =>
        LinuxFs.Umount2(Encoding.UTF8.GetBytes(path), UmountFlags.Detach).ThrowIfError($"detach {path}");

    /// <summary>
    /// Makes the initramfs itself the read-only root, for an image that has no separate OS image. Its files stay in memory.
    /// </summary>
    /// <returns>The result. On failure <c>/</c> is still writable.</returns>
    /// <exception cref="LinuxException">The image view could not be detached after sealing failed.</exception>
    public static RootEntryResult SealInitramfs()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return Failed("a root can only be sealed on Linux");
        }

        MountStepResult view = EarlySystemInit.BindMount("/", ImagePath, readOnly: true, recursive: false);
        if (!view.Succeeded)
        {
            return Failed($"cannot mount '{ImagePath}': {view.Error}");
        }

        var attr = new MountAttr { AttrSet = MountAttrFlags.ReadOnly | MountAttrFlags.NoSuid | MountAttrFlags.NoDev };
        LinuxResult seal = LinuxFs.MountSetAttr(BorrowedFd.AtFdCwd, "/"u8, atFlags: 0, in attr);
        if (seal.IsError)
        {
            DetachImage();
            return Failed($"cannot make '/' read-only: {seal.Error}");
        }

        return new RootEntryResult(true, null, 0);
    }

    // The namespace tests use the same pivot but must never delete the test runner's old root.
    internal static RootEntryResult PivotTo(string newRoot, bool deleteInitramfs = false)
    {
        bool pivoted = false;
        try
        {
            if (deleteInitramfs && !IsInitramfsRoot(File.ReadLines("/proc/thread-self/mountinfo")))
            {
                return Failed("the current root is not the initramfs");
            }

            OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
            using OwnedFd newRootFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(newRoot), in how)
                .ThrowIfError("open the new root");
            using FdLease image = newRootFd.Borrow();

            // Validate every component before adding any mounts. A symlink in e.g. /mnt must not redirect
            // a clone outside the read-only image, where detaching the image would not undo it.
            foreach (string directory in RequiredDirectories)
            {
                using OwnedFd check = OpenDirectoryOnMount(image.Fd, Encoding.UTF8.GetBytes(directory[1..]))
                    .ThrowIfError($"open image directory '{directory}'");
            }

            MountStepResult view = EarlySystemInit.BindMount(newRoot, newRoot + ImagePath, readOnly: true, recursive: false);
            if (!view.Succeeded)
            {
                return Failed($"cannot mount '{ImagePath}' in the new root: {view.Error}");
            }

            foreach (string path in RuntimeMounts)
            {
                MountStepResult clone = EarlySystemInit.BindMount(path, newRoot + path, readOnly: false, recursive: true);
                if (!clone.Succeeded)
                {
                    return Failed($"cannot mount '{path}' in the new root: {clone.Error}");
                }
            }

            using OwnedFd oldRoot = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8, in how).ThrowIfError("open the current root");
            LinuxFs.Fchdir(image.Fd).ThrowIfError("enter the new root");
            // Stack the old root on the new one. The current directory reaches it without a separate mountpoint.
            LinuxResult pivot = LinuxFs.PivotRoot("."u8, "."u8);
            if (pivot.IsError)
            {
                using FdLease previous = oldRoot.Borrow();
                LinuxFs.Fchdir(previous.Fd).ThrowIfError("return to the old root");
                return Failed($"pivot_root failed: {pivot.Error}");
            }

            pivoted = true;
            LinuxFs.Umount2("."u8, UmountFlags.Detach).ThrowIfError("detach the old root");
            return deleteInitramfs ? DeleteInitramfsFiles(oldRoot) : new RootEntryResult(true, null, 0);
        }
        catch (Exception ex) when (pivoted || ex is LinuxException or IOException or UnauthorizedAccessException)
        {
            // Once pivot_root has committed, cleanup failures are warnings, never a request to pivot again.
            return new RootEntryResult(pivoted, ex.Message, 0);
        }
        finally
        {
            if (!pivoted)
            {
                DetachImage(newRoot);
            }
        }
    }

    private static LinuxResult<OwnedFd> OpenDirectoryOnMount(BorrowedFd parent, ReadOnlySpan<byte> path) =>
        LinuxFs.OpenAt2(parent, path, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec,
            resolve: ResolveFlags.NoCrossMount | ResolveFlags.NoSymlinks));

    /// <summary>
    /// Finds whether the root mount of a <c>mountinfo</c> file is the initramfs, which the kernel always names <c>rootfs</c>.
    /// </summary>
    internal static bool IsInitramfsRoot(IEnumerable<string> mountInfo)
    {
        bool initramfs = false;
        foreach (string line in mountInfo)
        {
            // "<id> <parent> <major:minor> <root> <mountpoint> <options> [optional fields] - <type> <source> <super options>"
            string[] fields = line.Split(' ');
            int separator = Array.IndexOf(fields, "-");
            if (separator > 4 && separator + 1 < fields.Length && fields[4] == "/")
            {
                // Never delete a subtree or guess which of several mounts on "/" is visible.
                if (initramfs || fields[3] != "/" || fields[separator + 1] != "rootfs")
                {
                    return false;
                }

                initramfs = true;
            }
        }

        return initramfs;
    }

    // Detaching the initramfs frees nothing: PID 1 still runs from it, which keeps its tmpfs and every file of it alive.
    // Once unlinked, only mapped or open files remain (including PID 1's original console node).
    internal static RootEntryResult DeleteInitramfsFiles(OwnedFd initramfs)
    {
        long before = ReadSharedMemoryBytes();
        string? error = null;
        DeleteContents(initramfs, ref error);
        return new RootEntryResult(true, error, Math.Max(0, before - ReadSharedMemoryBytes()));
    }

    private static void DeleteContents(OwnedFd directory, ref string? error)
    {
        using FdLease parent = directory.Borrow();
        foreach (string entry in Directory.EnumerateFileSystemEntries($"/proc/thread-self/fd/{parent.RawFd}"))
        {
            // unlinkat never follows a link. Only descend via a new FD on this mount, not even
            // through a bind mount of the same device. Never reopen the child by its full path.
            byte[] name = Encoding.UTF8.GetBytes(Path.GetFileName(entry));
            LinuxResult remove = LinuxFs.UnlinkAt(parent.Fd, name);
            if (remove.Error == LinuxError.IsADirectory)
            {
                var open = OpenDirectoryOnMount(parent.Fd, name);
                if (open.IsError)
                {
                    error ??= $"cannot open '{entry}': {open.Error}";
                    continue;
                }

                using OwnedFd child = open.Value;
                DeleteContents(child, ref error);
                remove = LinuxFs.UnlinkAt(parent.Fd, name, UnlinkAtFlags.RemoveDir);
            }

            if (remove.IsError)
            {
                error ??= $"cannot delete '{entry}': {remove.Error}";
            }
        }
    }

    private static long ReadSharedMemoryBytes()
    {
        const string Key = "Shmem:";
        foreach (string line in File.ReadLines("/proc/meminfo"))
        {
            if (line.StartsWith(Key, StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(Key.Length).Trim().TrimEnd(" kB"), out long kib))
            {
                return kib * 1024;
            }
        }

        return 0;
    }

    private static RootEntryResult Failed(string error) => new(false, error, 0);
}
