// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// The files of both copies of the system on an EFI system partition, see <see cref="SystemDiskLayout"/>. The partition is mounted as
/// long as this object lives. No directory shows it, so no other process can keep it in use.
/// </summary>
internal sealed class EspVolume : IDisposable
{
    // MAX_CONFIG_BYTES of melody_boot.c, which refuses a larger file.
    private const int MaxConfigBytes = 16 * 1024;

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

        // A power cut in the middle of an update can leave files whose space is still free. By default, Linux makes the partition
        // read-only when it finds one, so the next update could not even delete them.
        OwnedFd mount = EarlySystemInit.OpenBlockDevice(devicePath, "vfat", flags, "errors=continue").ThrowIfError($"mount {devicePath}");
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

    /// <summary>Mounts the partition that the boot loader was started from. The drivers of FAT are already loaded.</summary>
    /// <param name="partition">The GUID of the partition, which the boot loader has written on the kernel command line.</param>
    /// <param name="readOnly">Whether nothing can be written.</param>
    /// <returns>The partition, or <see langword="null"/> when its disk is not there.</returns>
    /// <exception cref="IOException">A disk cannot be read.</exception>
    /// <exception cref="LinuxException">The partition cannot be mounted.</exception>
    public static EspVolume? OpenRunning(Guid partition, bool readOnly) => SystemCopies.FindDisk(BlockDeviceDiscovery.EnumerateDisks(), partition) is { } disk
        ? Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly)
        : null;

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
            if (file.Length > MaxConfigBytes) return 'A';
            int first = file.ReadByte();
            return first is 'A' or 'B' ? (char)first : 'A';
        }
        catch (IOException)
        {
            return 'A'; // Missing, or the disk cannot read it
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

    /// <summary>Gets whether a copy has settings that the boot loader can accept. Its other files can still be damaged.</summary>
    public bool CanStart(char copy)
    {
        try
        {
            using var file = File.OpenRead(GetPath(copy, SystemDiskLayout.BootConfigFileName));
            if (file.Length is 0 or > MaxConfigBytes) return false;
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return Array.TrueForAll(content, static value => value is (byte)'\t' or (byte)'\r' or (byte)'\n' or (>= (byte)' ' and <= (byte)'~'));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Makes the settings of a copy unusable for the boot loader, in place: it writes zeros over their first sector, which a power cut
    /// leaves old or new. <see cref="Delete"/> does not have this property, because FAT removes the name of a file and frees its space
    /// separately. The settings could still work then, in space that the next file gets.
    /// </summary>
    public void DisableStart(char copy)
    {
        using (var file = new FileStream(GetPath(copy, SystemDiskLayout.BootConfigFileName), FileMode.Open, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            file.Write(new byte[Math.Min(file.Length, SystemDiskLayout.SectorSize)]);
            file.Flush(flushToDisk: true);
        }

        Flush();
    }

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

    /// <summary>Reads a small file.</summary>
    /// <param name="name">The name from <see cref="SystemDiskLayout"/>.</param>
    /// <param name="maxLength">More than the file can have.</param>
    /// <returns>The content, or <see langword="null"/> when there is no such file.</returns>
    /// <exception cref="InvalidDataException">The file is larger.</exception>
    public byte[]? ReadFile(string name, int maxLength)
    {
        try
        {
            using var file = File.OpenRead(GetPath(name));
            if (file.Length > maxLength) throw new InvalidDataException($"{name} has {file.Length} bytes, and {maxLength} are possible.");
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return content;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Creates or replaces a file. When the power fails meanwhile, the old content is still there under this name, or the new one is under the name with <c>.new</c>.</summary>
    /// <param name="name">The name from <see cref="SystemDiskLayout"/>.</param>
    /// <param name="content">The new content.</param>
    public void ReplaceFile(string name, ReadOnlySpan<byte> content)
    {
        string path = GetPath(name), next = path + ".new";
        using (var file = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(next, path, overwrite: true);
        Flush();
    }

    /// <summary>Deletes a file with a secret. It first writes zeros over it, because FAT only frees the space. A stick can still have the old content in a place that only its own controller can read.</summary>
    /// <param name="name">The name from <see cref="SystemDiskLayout"/>.</param>
    /// <returns>Whether the file was there.</returns>
    public bool EraseFile(string name)
    {
        string path = GetPath(name);
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, bufferSize: 0);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        using (file)
        {
            // A file that was too large to read must still be erased without allocating its size.
            long length = file.Length;
            byte[] zeros = new byte[Math.Min(length, 64 * 1024)];
            while (file.Position < length) file.Write(zeros, 0, (int)Math.Min(zeros.Length, length - file.Position));
            file.Flush(flushToDisk: true);
        }

        File.Delete(path);
        Flush();
        return true;
    }

    /// <summary>Gets how many bytes a copy can use: what is free, and the files that it already has.</summary>
    public long GetAvailableBytes(char copy)
    {
        long used = 0;
        foreach (string name in (ReadOnlySpan<string>)[SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName])
        {
            var file = new FileInfo(GetPath(copy, name));
            if (file.Exists) used += file.Length;
        }

        return new DriveInfo(Path.GetFullPath(_path)).AvailableFreeSpace + used;
    }

    /// <summary>Deletes a file of a copy, if it exists.</summary>
    public void Delete(char copy, string name)
    {
        string path = GetPath(copy, name);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>Creates a file, from its name in <see cref="SystemDiskLayout"/>. Its folder exists: those of both copies are there since the disk was made.</summary>
    public FileStream Create(string name) => new(GetPath(name), FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);

    /// <summary>
    /// Waits until everything that was written is on the disk, the directories and the allocation table included.
    /// </summary>
    /// <exception cref="LinuxException">The disk did not take all of it.</exception>
    public void Flush()
    {
        if (_root is null) return;
        using FdLease lease = _root.Borrow();
        LinuxFs.SyncFs(lease.Fd).ThrowIfError("write the EFI system partition to the disk");

        // For FAT, only this one also empties the cache of the disk itself.
        LinuxFs.Fsync(lease.Fd).ThrowIfError("write the EFI system partition to the disk");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _root?.Dispose();
        _mount?.Dispose();
    }
}
