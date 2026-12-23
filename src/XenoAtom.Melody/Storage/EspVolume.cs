// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// The files of both copies of the system on an EFI system partition, see <see cref="SystemDiskLayout"/>. The partition is mounted as
/// long as this object lives. No directory shows it, so no other process can keep it in use.
/// </summary>
internal sealed class EspVolume : IDisposable
{
    private readonly OwnedFd? _mount;
    private readonly OwnedFd? _root;
    private readonly string _path;

    /// <summary>Uses a folder instead of a partition.</summary>
    internal EspVolume(string folder) => _path = folder;

    private EspVolume(OwnedFd mount, OwnedFd root)
    {
        _mount = mount;
        _root = root;
        using FdLease lease = root.Borrow();
        _path = $"/proc/self/fd/{lease.RawFd}";
    }

    /// <summary>
    /// Mounts a partition. The drivers of FAT are already loaded.
    /// </summary>
    /// <exception cref="LinuxException">The partition cannot be mounted.</exception>
    public static EspVolume Open(string devicePath, bool readOnly)
    {
        MountAttrFlags flags = MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec | (readOnly ? MountAttrFlags.ReadOnly : 0);
        OwnedFd mount = EarlySystemInit.OpenBlockDevice(devicePath, "vfat", flags).ThrowIfError($"mount {devicePath}");
        try
        {
            using FdLease lease = mount.Borrow();
            OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
            return new EspVolume(mount, LinuxFs.OpenAt2(lease.Fd, "."u8, in how).ThrowIfError($"open {devicePath}"));
        }
        catch
        {
            mount.Dispose();
            throw;
        }
    }

    /// <summary>Gets the path of a file, from its name in <see cref="SystemDiskLayout"/>.</summary>
    public string GetPath(string name) => Path.Combine(_path, name);

    /// <summary>Gets the path of a file of a copy.</summary>
    public string GetPath(char copy, string name) => Path.Combine(_path, SystemDiskLayout.GetCopyFolder(copy), name);

    /// <summary>Reads which copy starts, with the rule of the boot loader: A when the file is missing or wrong.</summary>
    public char ReadDefault()
    {
        try
        {
            using var file = File.OpenRead(GetPath(SystemDiskLayout.DefaultFile));
            int first = file.ReadByte();
            return first is 'A' or 'B' ? (char)first : 'A';
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return 'A';
        }
    }

    /// <summary>
    /// Changes which copy starts, in place: the content is one sector, so a power cut leaves the old letter or the new one.
    /// </summary>
    public void WriteDefault(char copy)
    {
        byte[] content = SystemDiskLayout.CreateDefaultFile(copy);
        using (var file = new FileStream(GetPath(SystemDiskLayout.DefaultFile), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            file.Write(content);
            file.SetLength(content.Length);
            file.Flush(flushToDisk: true);
        }

        Flush();
    }

    /// <summary>Gets whether the boot loader finds a copy. Its other files can still be damaged.</summary>
    public bool CanStart(char copy) => File.Exists(GetPath(copy, SystemDiskLayout.BootConfigFileName));

    /// <summary>Reads the description of a copy, or returns null when it is missing or damaged.</summary>
    public SystemImageInfo? ReadImageInfo(char copy)
    {
        const int maxLength = 64 * 1024;
        try
        {
            using var file = File.OpenRead(GetPath(copy, SystemDiskLayout.ImageInfoFileName));
            if (file.Length > maxLength) return null;
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return SystemImageInfo.Parse(content);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Waits until everything that was written is on the disk, the directories and the allocation table included.</summary>
    /// <exception cref="LinuxException">The disk did not take all of it.</exception>
    public void Flush()
    {
        if (_root is null) return;
        using FdLease lease = _root.Borrow();
        LinuxFs.SyncFs(lease.Fd).ThrowIfError("write the EFI system partition to the disk");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _root?.Dispose();
        _mount?.Dispose();
    }
}
