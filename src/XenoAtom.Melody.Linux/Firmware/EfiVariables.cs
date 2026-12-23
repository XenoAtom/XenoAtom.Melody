// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Firmware;

/// <summary>
/// The variables that a UEFI firmware keeps, through <c>efivarfs</c> mounted on <see cref="MountPoint"/>. They survive a reset and
/// the end of the power, and a boot loader reads the same ones.
/// </summary>
/// <remarks>
/// Without a UEFI firmware, or before the file system is mounted, the operations fail with
/// <see cref="LinuxError.NoSuchFileOrDirectory"/>.
/// </remarks>
public static class EfiVariables
{
    /// <summary>The directory on which <c>efivarfs</c> is mounted. The kernel creates it on a UEFI machine.</summary>
    public const string MountPoint = "/sys/firmware/efi/efivars";

    /// <summary>The largest value that <see cref="Write"/> accepts. Each firmware has its own limit, which can be lower.</summary>
    public const int MaxValueLength = 1024;

    // Kept without power, and visible to a boot loader and to the running system.
    private const uint Attributes = 0x1 | 0x2 | 0x4;
    private const int AttributesLength = sizeof(uint);

    // linux/fs.h. The size in both requests is that of a long, but the kernel reads and writes an int.
    private const uint ImmutableFlag = 0x10;
    private static readonly uint GetFlags = LinuxIoctl.IoR<long>((byte)'f', 1);
    private static readonly uint SetFlags = LinuxIoctl.IoW<long>((byte)'f', 2);

    /// <summary>
    /// Gets the names of all variables of a vendor.
    /// </summary>
    /// <param name="vendor">The identity of who defines the names.</param>
    /// <returns>The names in no order, or <see cref="LinuxError.NoSuchFileOrDirectory"/> without a UEFI firmware.</returns>
    public static LinuxResult<string[]> GetNames(Guid vendor)
    {
        string end = $"-{vendor:D}";
        try
        {
            return LinuxResult<string[]>.Success([.. Directory.EnumerateFiles(MountPoint).Select(static path => Path.GetFileName(path)).Where(name => name.Length > end.Length && name.EndsWith(end, StringComparison.OrdinalIgnoreCase)).Select(name => name[..^end.Length])]);
        }
        catch (DirectoryNotFoundException)
        {
            return LinuxError.NoSuchFileOrDirectory;
        }
        catch (UnauthorizedAccessException)
        {
            return LinuxError.PermissionDenied;
        }
        catch (IOException)
        {
            return LinuxError.IOError;
        }
    }

    /// <summary>
    /// Reads a variable.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="vendor">The identity of who defines this name.</param>
    /// <returns>The value, or <see cref="LinuxError.NoSuchFileOrDirectory"/> when the variable does not exist.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a file name of printable ASCII characters.</exception>
    public static LinuxResult<byte[]> Read(string name, Guid vendor)
    {
        byte[] path = GetPath(name, vendor);
        LinuxResult<OwnedFd> opened = Open(path, OpenFlags.ReadOnly);
        if (!opened.TryGetValue(out OwnedFd? file)) return opened.Error;
        using (file)
        {
            using FdLease lease = file.Borrow();
            LinuxResult described = LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Size, out var stat);
            if (described.IsError) return described.Error;

            // One read returns everything: the firmware gives the value as a whole.
            byte[] content = new byte[checked((int)stat.Size) + 1];
            LinuxResult<int> read = LinuxIO.Read(lease.Fd, content);
            if (!read.TryGetValue(out int length)) return read.Error;
            if (length == 0) return LinuxError.NoSuchFileOrDirectory; // A file that nobody has written yet is not a variable.
            return length <= AttributesLength || length == content.Length ? LinuxError.IOError : LinuxResult<byte[]>.Success(content[AttributesLength..length]);
        }
    }

    /// <summary>
    /// Creates or replaces a variable that survives the end of the power and that a boot loader can read.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="vendor">The identity of who defines this name.</param>
    /// <param name="value">The value, which is not empty: a firmware deletes a variable without a value.</param>
    /// <returns>Success once the firmware has stored it, <see cref="LinuxError.InvalidArgument"/> for an empty or too long value, or the error of the firmware.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a file name of printable ASCII characters.</exception>
    public static LinuxResult Write(string name, Guid vendor, ReadOnlySpan<byte> value)
    {
        byte[] path = GetPath(name, vendor);
        if (value.IsEmpty || value.Length > MaxValueLength) return LinuxError.InvalidArgument;
        LinuxResult writable = Unprotect(path);
        if (writable.IsError && writable.Error != LinuxError.NoSuchFileOrDirectory) return writable;

        LinuxResult<OwnedFd> opened = Open(path, OpenFlags.WriteOnly | OpenFlags.Create);
        if (!opened.TryGetValue(out OwnedFd? file)) return opened.Error;
        using (file)
        {
            // One write is one call of the firmware, so the attributes and the value go together.
            Span<byte> content = stackalloc byte[AttributesLength + value.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(content, Attributes);
            value.CopyTo(content[AttributesLength..]);
            using FdLease lease = file.Borrow();
            LinuxResult<int> written = LinuxIO.Write(lease.Fd, content);
            if (written.IsError) return written.Error;
            return written.Value == content.Length ? LinuxResult.Success : LinuxError.IOError;
        }
    }

    /// <summary>
    /// Deletes a variable.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="vendor">The identity of who defines this name.</param>
    /// <returns>Success, or <see cref="LinuxError.NoSuchFileOrDirectory"/> when the variable does not exist.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a file name of printable ASCII characters.</exception>
    public static LinuxResult Delete(string name, Guid vendor)
    {
        byte[] path = GetPath(name, vendor);
        LinuxResult writable = Unprotect(path);
        return writable.IsError ? writable : LinuxFs.UnlinkAt(BorrowedFd.AtFdCwd, path);
    }

    // efivarfs protects each variable that it does not know, because some machines do not start any more without theirs.
    private static LinuxResult Unprotect(ReadOnlySpan<byte> path)
    {
        LinuxResult<OwnedFd> opened = Open(path, OpenFlags.ReadOnly);
        if (!opened.TryGetValue(out OwnedFd? file)) return opened.Error;
        using (file)
        {
            using FdLease lease = file.Borrow();
            LinuxResult read = LinuxIoctl.InvokeRead(lease.Fd, GetFlags, out long flags);
            if (read.IsError || (flags & ImmutableFlag) == 0) return read;
            return LinuxIoctl.InvokeWrite(lease.Fd, SetFlags, flags & ~ImmutableFlag);
        }
    }

    private static LinuxResult<OwnedFd> Open(ReadOnlySpan<byte> path, OpenFlags flags)
    {
        // openat2 refuses the mode of a file that it does not create.
        uint mode = flags.HasFlag(OpenFlags.Create) ? 0x180u /* 0600 */ : 0;
        OpenHow how = OpenHow.Create(flags | OpenFlags.CloExec | OpenFlags.NoFollow, mode: mode);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, path, in how);
    }

    private static byte[] GetPath(string name, Guid vendor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.AsSpan().ContainsAnyExceptInRange('!', '~') || name.Contains('/')) throw new ArgumentException("The name of a firmware variable must have printable ASCII characters without '/'.", nameof(name));
        return Encoding.ASCII.GetBytes($"{MountPoint}/{name}-{vendor:D}");
    }
}
