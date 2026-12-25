// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Writes one copy of the system that does not exist, and reads it back from the disk. The copy cannot start before <see cref="EnableAsync"/>, which is the last step.
/// </summary>
/// <param name="esp">The EFI system partition with the copy.</param>
/// <param name="copy">The letter of the copy.</param>
/// <param name="afterChange">What happens after each single change of the disk, for tests.</param>
/// <param name="cancellationToken">Stops between two parts of the content.</param>
internal sealed class SystemCopyWriter(EspVolume esp, char copy, Action? afterChange, CancellationToken cancellationToken)
{
    private const int BufferSize = 1 << 20;

    /// <summary>Gets whether the boot loader can already find this copy, even if the last flush failed.</summary>
    internal bool IsEnabled { get; private set; }

    // The answer of a file to the request for a block device.
    private static readonly LinuxError NotADevice = LinuxError.InappropriateIoctl;

    /// <summary>
    /// Checks that a version fits the machine and the disk, and opens the partition for its read-only image. Nothing has changed after it.
    /// </summary>
    /// <param name="image">The version.</param>
    /// <param name="osDevicePath">The device of the partition.</param>
    /// <returns>The partition, which nobody else can use until it is closed.</returns>
    /// <exception cref="ArgumentException">The boot loader does not accept the kernel command line.</exception>
    /// <exception cref="InvalidDataException">The version is for another architecture, or too large.</exception>
    /// <exception cref="LinuxException">The partition cannot be opened alone.</exception>
    public FileStream Open(SystemImageInfo image, string osDevicePath)
    {
        _ = SystemDiskLayout.CreateBootConfig(copy, image.CommandLine);
        if (image.Architecture != SystemImageInfo.CurrentArchitecture)
            throw new InvalidDataException($"This version of the system is for {image.Architecture}, and this machine is {SystemImageInfo.CurrentArchitecture}.");

        FileStream partition = OpenPartition(osDevicePath, out long partitionSize);
        try
        {
            if (image.Os.Length > partitionSize) throw new InvalidDataException($"The image has {image.Os.Length} bytes, and its partition only {partitionSize}.");
            Int128 needed = (Int128)image.Kernel.Length + image.Initramfs.Length + BufferSize; // No length of the description can make it overflow
            if (esp.GetAvailableBytes(copy) is var available && needed > available)
                throw new InvalidDataException($"The kernel and the initramfs need {needed} bytes on the EFI system partition, and only {available} are free.");
            return partition;
        }
        catch
        {
            partition.Dispose();
            throw;
        }
    }

    /// <summary>Writes the read-only image, the kernel, the initramfs and the description. None of the three files exists.</summary>
    /// <param name="source">The version.</param>
    /// <param name="partition">The partition, from <see cref="Open"/>.</param>
    /// <exception cref="InvalidDataException">A content is too short.</exception>
    public async Task WriteAsync(ISystemImageSource source, FileStream partition)
    {
        SystemImageInfo image = source.Image;
        await using (Stream content = source.OpenOs()) await CopyAsync(content, partition, image.Os.Length).ConfigureAwait(false);
        partition.Flush(flushToDisk: true);
        await using (Stream content = source.OpenKernel()) await WriteFileAsync(GetName(SystemDiskLayout.KernelFileName), content, image.Kernel.Length).ConfigureAwait(false);
        await using (Stream content = source.OpenInitramfs()) await WriteFileAsync(GetName(SystemDiskLayout.InitramfsFileName), content, image.Initramfs.Length).ConfigureAwait(false);
        await WriteFileAsync(GetName(SystemDiskLayout.ImageInfoFileName), image.ToJson()).ConfigureAwait(false);
    }

    /// <summary>Reads what <see cref="WriteAsync"/> has written, from the disk and not from the memory of the kernel, which has what was meant.</summary>
    /// <param name="image">The version.</param>
    /// <param name="partition">The partition, from <see cref="Open"/>.</param>
    /// <exception cref="InvalidDataException">A content is not what the description says.</exception>
    public async Task VerifyAsync(SystemImageInfo image, FileStream partition)
    {
        DropCache(partition);
        partition.Position = 0;
        await VerifyAsync("The image", partition, image.Os).ConfigureAwait(false);
        await VerifyFileAsync(GetName(SystemDiskLayout.KernelFileName), image.Kernel).ConfigureAwait(false);
        await VerifyFileAsync(GetName(SystemDiskLayout.InitramfsFileName), image.Initramfs).ConfigureAwait(false);
        await VerifyFileAsync(GetName(SystemDiskLayout.ImageInfoFileName), SystemImageFile.FromBytes(image.ToJson())).ConfigureAwait(false);
    }

    /// <summary>Writes the settings of the copy, with which the boot loader finds it.</summary>
    /// <param name="commandLine">The kernel command line of the version.</param>
    public async Task EnableAsync(string commandLine)
    {
        // Under another name first, so that the boot loader never finds half of the settings. Without "overwrite", .NET copies the file
        // where a file cannot have two names, as in FAT.
        await WriteFileAsync(GetName(SystemDiskLayout.NewBootConfigFileName), SystemDiskLayout.CreateBootConfig(copy, commandLine)).ConfigureAwait(false);
        File.Move(esp.GetPath(copy, SystemDiskLayout.NewBootConfigFileName), esp.GetPath(copy, SystemDiskLayout.BootConfigFileName), overwrite: true);
        IsEnabled = true;
        esp.Flush();
        afterChange?.Invoke();
    }

    /// <summary>Writes a small file that does not exist.</summary>
    /// <param name="name">Its name on the EFI system partition.</param>
    /// <param name="content">Its content.</param>
    public Task WriteFileAsync(string name, byte[] content) => WriteFileAsync(name, new MemoryStream(content), content.Length);

    /// <summary>Reads a file from the disk, and compares it with what it should be.</summary>
    /// <param name="name">Its name on the EFI system partition.</param>
    /// <param name="expected">What it should be.</param>
    /// <exception cref="InvalidDataException">It is something else.</exception>
    public async Task VerifyFileAsync(string name, SystemImageFile expected)
    {
        await using FileStream file = File.OpenRead(esp.GetPath(name));
        DropCache(file);
        if (file.Length != expected.Length) throw new InvalidDataException($"The file {name} has {file.Length} bytes on the disk instead of {expected.Length}.");
        await VerifyAsync($"The file {name}", file, expected).ConfigureAwait(false);
    }

    private string GetName(string file) => $"{SystemDiskLayout.GetCopyFolder(copy)}/{file}";

    private async Task WriteFileAsync(string name, Stream content, long length)
    {
        await using (FileStream file = esp.Create(name))
        {
            await CopyAsync(content, file, length).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }

        esp.Flush();
        afterChange?.Invoke();
    }

    private async Task CopyAsync(Stream from, Stream to, long length)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (long left = length; left > 0;)
            {
                int count = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, BufferSize)), cancellationToken).ConfigureAwait(false);
                if (count == 0) throw new InvalidDataException($"The new version is not complete: a content of {length} bytes ends {left} bytes too early.");
                await to.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                afterChange?.Invoke();
                left -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task VerifyAsync(string what, Stream content, SystemImageFile expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (long left = expected.Length; left > 0;)
            {
                int count = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, BufferSize)), cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
                left -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected.Sha256)
            throw new InvalidDataException($"{what} on the disk is not what it should be. The new version or the disk is damaged.");
    }

    // Alone: the kernel refuses it for a partition that is mounted, so this can never be the image that runs. A file has no size of a
    // device: the tests use one as partition.
    private static FileStream OpenPartition(string path, out long size)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
            size = file.Length;
            return file;
        }

        OpenHow how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.Exclusive | OpenFlags.CloExec);
        using OwnedFd device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how).ThrowIfError($"open {path}");
        LinuxResult<ulong> deviceSize;
        using (FdLease lease = device.Borrow()) deviceSize = LinuxBlockDevice.GetSizeBytes(lease.Fd);
        size = deviceSize.Error == NotADevice ? new FileInfo(path).Length : checked((long)deviceSize.ThrowIfError($"get the size of {path}"));
        return new FileStream(new SafeFileHandle(device.Detach(), ownsHandle: true), FileAccess.ReadWrite, bufferSize: 0);
    }

    private static void DropCache(FileStream file)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        BorrowedFd fd = BorrowedFd.FromRaw((int)file.SafeFileHandle.DangerousGetHandle());
        LinuxResult dropped = LinuxBlockDevice.FlushBuffers(fd);
        if (dropped.Error == NotADevice) dropped = LinuxFs.DropCache(fd);
        dropped.ThrowIfError("drop what the kernel has of the disk in memory");
    }
}
