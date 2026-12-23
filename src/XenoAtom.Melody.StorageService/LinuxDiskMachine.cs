// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.StorageService;

/// <summary>The disks of the machine. The service opens them as a member of the group <c>disk</c>, and has no other right.</summary>
/// <param name="systemDirectory">A directory of the read-only image that each service sees. So it is on the device from which Melody runs.</param>
internal sealed class LinuxDiskMachine(string systemDirectory = "/usr/dotnet") : IDiskMachine
{
    private const int MaxOutput = 2000;

    /// <inheritdoc />
    public SystemDevice GetSystemDevice()
    {
        if (LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(systemDirectory), StatxAtFlags.None, StatxMask.BasicStats, out StatxBuffer stat).IsError) return default;
        if (stat.DevMajor != 0) return new SystemDevice(IsKnown: true, new DeviceNumber(stat.DevMajor, stat.DevMinor));

        // A file system without a device of its own is in memory, or it hides on which disk it is.
        return new SystemDevice(IsKnown: new DriveInfo(systemDirectory).DriveFormat is "tmpfs" or "ramfs" or "rootfs", null);
    }

    /// <inheritdoc />
    public DeviceFacts GetFacts(string path)
    {
        using OwnedFd device = Open(path, OpenFlags.ReadOnly);
        using FdLease lease = device.Borrow();
        try
        {
            LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out StatxBuffer stat).ThrowIfError($"read the attributes of '{path}'");
            return new DeviceFacts(
                new DeviceNumber(stat.RDevMajor, stat.RDevMinor),
                checked((long)LinuxBlockDevice.GetSizeBytes(lease.Fd).ThrowIfError($"read the size of '{path}'")),
                LinuxBlockDevice.GetLogicalSectorSize(lease.Fd).ThrowIfError($"read the size of a sector of '{path}'"),
                LinuxBlockDevice.IsReadOnly(lease.Fd).ThrowIfError($"read whether '{path}' can be written"));
        }
        catch (LinuxException exception)
        {
            throw new IOException(exception.Message, exception);
        }
    }

    /// <inheritdoc />
    public Stream OpenToRead(string path) => CreateStream(Open(path, OpenFlags.ReadOnly), FileAccess.Read);

    /// <inheritdoc />
    public Stream OpenAlone(string path) => CreateStream(Open(path, OpenFlags.ReadWrite | OpenFlags.Exclusive), FileAccess.ReadWrite);

    /// <inheritdoc />
    public async Task<string?> RunAsync(string program, string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo($"/sbin/{program}", arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string text = $"{await output}{await error}".Trim();
        return process.ExitCode == 0 ? null : $"{program} ended with the exit code {process.ExitCode}: {(text.Length > MaxOutput ? text[..MaxOutput] : text)}";
    }

    private static OwnedFd Open(string path, OpenFlags flags)
    {
        // The kernel refuses O_EXCL for a disk while one of its partitions is mounted or open in the same way, and for a partition while its disk is.
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(flags | OpenFlags.CloExec, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks));
        if (opened.TryGetValue(out OwnedFd? device)) return device;
        throw opened.Error == LinuxError.Busy ? new DiskInUseException(path) : new IOException($"{path} cannot be opened: {opened.Error}");
    }

    private static DeviceStream CreateStream(OwnedFd device, FileAccess access) => new(new SafeFileHandle(device.Detach(), ownsHandle: true), access);

    private sealed class DeviceStream(SafeFileHandle device, FileAccess access) : FileStream(device, access, bufferSize: 0)
    {
        public override void Flush() => Flush(flushToDisk: true);
    }
}
