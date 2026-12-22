// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Result of making the system image the read-only root.
/// </summary>
/// <param name="Succeeded">Whether <c>/</c> is now the read-only image.</param>
/// <param name="Error">Why the root did not change, or what was left behind after it did. <see langword="null"/> when there is nothing to report.</param>
/// <param name="ReleasedBytes">Memory released by deleting the files of the initramfs.</param>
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
    public static RootEntryResult SwitchToImage()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return Failed("a root can only be switched on Linux");
        }

        // The files of the old root are deleted below: be certain that it is the initramfs.
        if (!IsInitramfsRoot(File.ReadLines("/proc/self/mountinfo")))
        {
            DetachImage();
            return Failed("the current root is not the initramfs");
        }

        RootEntryResult result = PivotTo(ImagePath, out OwnedFd? initramfs);
        using (initramfs)
        {
            return result.Succeeded && result.Error is null ? DeleteInitramfsFiles(initramfs!) : result;
        }
    }

    /// <summary>
    /// Detaches the image mounted on <see cref="ImagePath"/> when it cannot be the root.
    /// </summary>
    public static void DetachImage() => _ = LinuxFs.Umount2(Encoding.UTF8.GetBytes(ImagePath), UmountFlags.Detach);

    /// <summary>
    /// Makes the initramfs itself the read-only root, for an image that has no separate OS image. Its files stay in memory.
    /// </summary>
    /// <returns>The result. On failure <c>/</c> is still writable.</returns>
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

    /// <summary>
    /// Makes <paramref name="newRoot"/> the root of the mount namespace and detaches the previous one.
    /// </summary>
    /// <param name="newRoot">Mountpoint of the new root.</param>
    /// <param name="oldRoot">The previous root directory, once it is detached.</param>
    internal static RootEntryResult PivotTo(string newRoot, out OwnedFd? oldRoot)
    {
        oldRoot = null;
        RootEntryResult Abandon(string error)
        {
            _ = LinuxFs.Umount2(Encoding.UTF8.GetBytes(newRoot), UmountFlags.Detach);
            return Failed(error);
        }

        foreach (string directory in RequiredDirectories)
        {
            if (!Directory.Exists(newRoot + directory))
            {
                return Abandon($"the image has no '{directory}' directory");
            }
        }

        // Mount clones instead of moving the mounts, so that a failure leaves the current root complete.
        MountStepResult view = EarlySystemInit.BindMount(newRoot, newRoot + ImagePath, readOnly: true, recursive: false);
        if (!view.Succeeded)
        {
            return Abandon($"cannot mount '{ImagePath}' in the new root: {view.Error}");
        }

        foreach (string path in RuntimeMounts)
        {
            MountStepResult clone = EarlySystemInit.BindMount(path, newRoot + path, readOnly: false, recursive: true);
            if (!clone.Succeeded)
            {
                return Abandon($"cannot mount '{path}' in the new root: {clone.Error}");
            }
        }

        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
        LinuxResult<OwnedFd> oldRootOpen = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8, in how);
        if (oldRootOpen.IsError)
        {
            return Abandon($"cannot open the current root: {oldRootOpen.Error}");
        }

        OwnedFd oldRootFd = oldRootOpen.Value;
        using FdLease oldRootLease = oldRootFd.Borrow();
        LinuxResult<OwnedFd> newRootOpen = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(newRoot), in how);
        if (newRootOpen.IsError)
        {
            oldRootFd.Dispose();
            return Abandon($"cannot open the new root: {newRootOpen.Error}");
        }

        using OwnedFd newRootFd = newRootOpen.Value;
        using FdLease newRootLease = newRootFd.Borrow();
        LinuxResult pivot = LinuxFs.Fchdir(newRootLease.Fd);
        if (pivot.IsSuccess)
        {
            // Stacks the old root on the new one, where the current directory reaches it without a mountpoint.
            pivot = LinuxFs.PivotRoot("."u8, "."u8);
        }

        if (pivot.IsError)
        {
            _ = LinuxFs.Fchdir(oldRootLease.Fd);
            oldRootFd.Dispose();
            return Abandon($"pivot_root failed: {pivot.Error}");
        }

        oldRoot = oldRootFd;
        LinuxResult detach = LinuxFs.Umount2("."u8, UmountFlags.Detach);
        return new RootEntryResult(true, detach.IsError ? $"cannot detach the old root: {detach.Error}" : null, 0);
    }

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
                // The last mount listed on "/" is the visible one.
                initramfs = fields[separator + 1] == "rootfs";
            }
        }

        return initramfs;
    }

    // Detaching the initramfs frees nothing: PID 1 still runs from it, which keeps its tmpfs and every file of it alive.
    // Once deleted, only the files that PID 1 has mapped stay in memory.
    private static RootEntryResult DeleteInitramfsFiles(OwnedFd initramfs)
    {
        long before = ReadSharedMemoryBytes();
        string? error = null;
        using FdLease lease = initramfs.Borrow();
        foreach (string entry in Directory.EnumerateFileSystemEntries($"/proc/self/fd/{lease.RawFd}"))
        {
            // Only empty mountpoints remain in these directories.
            if (Path.GetFileName(entry) is "proc" or "sys" or "dev" or "run" or "tmp" or "mnt")
            {
                continue;
            }

            try
            {
                if (File.GetAttributes(entry) is var attributes &&
                    (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error ??= $"cannot delete the files of the initramfs: {ex.Message}";
            }
        }

        return new RootEntryResult(true, error, Math.Max(0, before - ReadSharedMemoryBytes()));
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
