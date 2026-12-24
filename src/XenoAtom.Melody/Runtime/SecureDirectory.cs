// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Runtime;

// Keep directory identity stable while walking. Linux uses descriptor-relative
// openat2; Windows pins every ancestor against rename/reparse changes. macOS, which
// only builds and tests, refuses links when it opens a path, but pins no ancestor.
internal sealed partial class SecureDirectory : IDisposable
{
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly OwnedFd? _fd;
    private readonly List<SafeFileHandle> _pins = [];
    internal string PathName { get; }
    internal string AccessPath { get; }

    internal SecureDirectory(string path)
    {
        PathName = Path.GetFullPath(path);
        AccessPath = PathName;
        if (OperatingSystem.IsLinux())
        {
            var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
                resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
            _fd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(PathName), in how).ThrowIfError("open directory");
            using var lease = _fd.Borrow();
            AccessPath = $"/proc/self/fd/{lease.RawFd}";
        }
        else if (OperatingSystem.IsWindows())
        {
            try
            {
                var ancestors = new Stack<string>();
                for (DirectoryInfo? info = new(PathName); info is not null; info = info.Parent) ancestors.Push(info.FullName);
                foreach (string ancestor in ancestors)
                {
                    var handle = OpenWindows(ancestor, 0, directory: true);
                    _pins.Add(handle);
                }
            }
            catch { Dispose(); throw; }
        }
        else if (OperatingSystem.IsMacOS()) _pins.Add(OpenMacOS(PathName, directory: true));
        else throw new PlatformNotSupportedException("Secure filesystem operations require Linux, Windows or macOS.");
    }

    private SecureDirectory(string path, OwnedFd fd)
    {
        PathName = path;
        _fd = fd;
        using var lease = fd.Borrow();
        AccessPath = $"/proc/self/fd/{lease.RawFd}";
    }

    internal SecureDirectory OpenDirectory(string name)
    {
        ValidateName(name);
        if (_fd is null) return new SecureDirectory(Path.Combine(PathName, name));
        using var lease = _fd.Borrow();
        var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec | OpenFlags.NoFollow,
            resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        return new SecureDirectory(Path.Combine(PathName, name),
            LinuxFs.OpenAt2(lease.Fd, Encoding.UTF8.GetBytes(name), in how).ThrowIfError("open child directory"));
    }

    /// <summary>Opens a child directory, and creates it first when it is not there. A new one is on the disk before this method ends.</summary>
    /// <param name="name">The name of the directory.</param>
    /// <param name="isPrivate">Whether only the owner of a new directory can use it, from its first moment on. On Windows, the parent decides that.</param>
    internal SecureDirectory CreateDirectory(string name, bool isPrivate = false)
    {
        ValidateName(name);
        string path = Path.Combine(AccessPath, name);
        if (!Directory.Exists(path))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, isPrivate ? PrivateMode : PrivateMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            Flush();
        }
        return OpenDirectory(name);
    }

    internal FileStream OpenRead(string name)
    {
        ValidateName(name);
        SafeFileHandle handle;
        if (_fd is not null)
        {
            using var lease = _fd.Borrow();
            var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NoFollow | OpenFlags.NonBlocking,
                resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
            using var fd = LinuxFs.OpenAt2(lease.Fd, Encoding.UTF8.GetBytes(name), in how).ThrowIfError("open source file");
            using (var fileLease = fd.Borrow())
            {
                LinuxFs.Statx(fileLease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Type, out var stat).ThrowIfError("stat source file");
                if ((stat.Mode & 0xF000) != 0x8000) throw new IOException("Only regular source files are supported.");
            }
            handle = new SafeFileHandle((nint)fd.Detach(), ownsHandle: true);
        }
        else if (OperatingSystem.IsMacOS()) handle = OpenMacOS(Path.Combine(PathName, name), directory: false);
        else handle = OpenWindows(Path.Combine(PathName, name), 0x80000000, directory: false);
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    internal IEnumerable<(string Name, bool IsDirectory)> Entries()
    {
        foreach (string path in Directory.EnumerateFileSystemEntries(AccessPath).Order(StringComparer.Ordinal))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Source trees must not contain links or reparse points.");
            yield return (Path.GetFileName(path), (attributes & FileAttributes.Directory) != 0);
        }
    }

    internal void Exchange(string first, string second)
    {
        ValidateName(first);
        ValidateName(second);
        if (_fd is null) throw new PlatformNotSupportedException("Atomic directory exchange requires Linux.");
        using var lease = _fd.Borrow();
        LinuxFs.RenameAt2(lease.Fd, Encoding.UTF8.GetBytes(first), lease.Fd, Encoding.UTF8.GetBytes(second), RenameFlags.Exchange)
            .ThrowIfError("exchange source tree");
        // The rename is the commit point; a durability failure must not report a rollback.
        _ = LinuxFs.Fsync(lease.Fd);
    }

    internal void SetOwnerRecursively(uint uid, uint gid)
    {
        if (_fd is null) throw new PlatformNotSupportedException();
        using var lease = _fd.Borrow();
        if (Fchown(lease.RawFd, uid, gid) != 0)
            throw new IOException("Unable to set private build directory ownership.", new Win32Exception(Marshal.GetLastPInvokeError()));
        foreach (var (name, isDirectory) in Entries())
        {
            if (!isDirectory) continue; // Files created by the worker already have its ownership.
            using var child = OpenDirectory(name);
            child.SetOwnerRecursively(uid, gid);
        }
    }

    /// <summary>Creates or replaces a file. After a power cut, it has the old or the new content.</summary>
    /// <param name="name">The name of the file.</param>
    /// <param name="content">The new content.</param>
    /// <param name="isPrivate">Whether only the owner of the file can read it, from its first moment on. On Windows, the folder decides that.</param>
    internal void WriteAtomically(string name, ReadOnlySpan<byte> content, bool isPrivate = false)
    {
        ValidateName(name);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (isPrivate && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        string temporary = Path.Combine(AccessPath, $".{name}.tmp.{Guid.NewGuid():N}");
        try
        {
            using (var file = new FileStream(temporary, options))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, Path.Combine(AccessPath, name), overwrite: true);
            Flush();
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal void Flush()
    {
        if (_fd is null) return;
        using var lease = _fd.Borrow();
        LinuxFs.Fsync(lease.Fd).ThrowIfError("fsync directory");
    }

    /// <summary>Waits until the disk has everything that was written to the file system of this folder.</summary>
    internal void FlushFileSystem()
    {
        if (_fd is null) return;
        using var lease = _fd.Borrow();
        LinuxFs.SyncFs(lease.Fd).ThrowIfError("write the file system to the disk");
    }

    internal static FileStream OpenReadPath(string path)
    {
        string full = Path.GetFullPath(path);
        using var directory = new SecureDirectory(Path.GetDirectoryName(full)!);
        return directory.OpenRead(Path.GetFileName(full));
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new UnauthorizedAccessException("Expected a single filename.");
    }

    private static SafeFileHandle OpenWindows(string path, uint access, bool directory)
    {
        var handle = CreateFile(path, access, 1, 0, 3, 0x00200000 | (directory ? 0x02000000u : 0), 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException($"Cannot pin '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        try
        {
            var attributes = File.GetAttributes(handle);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory)
                throw new UnauthorizedAccessException("Links, reparse points and unexpected file types are not permitted.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static SafeFileHandle OpenMacOS(string path, bool directory)
    {
        const int NonBlocking = 0x4, Directory = 0x100000, CloExec = 0x1000000, NoFollowAny = 0x20000000; // Read only is 0.
        var handle = new SafeFileHandle(Open(HostPath.GetFullPath(path), NonBlocking | CloExec | NoFollowAny | (directory ? Directory : 0)), ownsHandle: true);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            const int TooManyLinks = 62; // ELOOP: one of the names is a link.
            if (error == TooManyLinks) throw new UnauthorizedAccessException("Links, reparse points and unexpected file types are not permitted.");
            throw new IOException($"Cannot open '{path}'.", new Win32Exception(error));
        }
        if (directory || handle.Type == FileHandleType.RegularFile) return handle;
        handle.Dispose();
        throw new IOException("Only regular source files are supported.");
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("libc", EntryPoint = "fchown", SetLastError = true)]
    private static partial int Fchown(int fd, uint uid, uint gid);

    public void Dispose()
    {
        _fd?.Dispose();
        foreach (var handle in _pins) handle.Dispose();
        _pins.Clear();
    }
}
