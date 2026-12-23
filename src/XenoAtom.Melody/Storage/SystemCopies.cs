// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Firmware;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// One of the two copies of the system on a disk.
/// </summary>
/// <param name="Letter"><c>A</c> or <c>B</c>.</param>
/// <param name="OsDevicePath">The device of the partition with its read-only image.</param>
/// <param name="CanStart">Whether the boot loader finds it. An update that was interrupted leaves a copy that cannot start.</param>
/// <param name="Image">What it contains, or <see langword="null"/> when nothing on the disk describes it.</param>
public sealed record SystemCopy(char Letter, string OsDevicePath, bool CanStart, SystemImageInfo? Image);

/// <summary>
/// A step of <see cref="SystemCopies.WriteOtherAsync"/> that is finished: it survives a power cut. After each of them, the copy that
/// runs starts again.
/// </summary>
public enum SystemCopyStep
{
    /// <summary>The new version can be written. Nothing has changed yet.</summary>
    Checked = 1,

    /// <summary>The other copy does not exist any more.</summary>
    Removed = 2,

    /// <summary>Its new content is on the disk.</summary>
    Written = 3,

    /// <summary>The content was read back from the disk, and is right.</summary>
    Verified = 4,

    /// <summary>The other copy exists again, and can be started.</summary>
    Complete = 5,
}

/// <summary>
/// The two copies of the system on the disk that the boot loader was started from. Only one of them runs. An update replaces the other
/// one with <see cref="WriteOtherAsync"/>, orders its start with <see cref="StartOtherOnce"/>, and it becomes the default with
/// <see cref="ConfirmCurrent"/>, when it has proved that it works.
/// </summary>
/// <remarks>
/// The rules of the boot loader are in <c>doc/01-design/02-boot-and-self-hosting.md</c>. The object keeps the EFI system partition
/// mounted until it is disposed.
/// </remarks>
public sealed class SystemCopies : IDisposable
{
    private const int BufferSize = 1 << 20;

    // The answer of a file to the request for a block device.
    private static readonly LinuxError NotADevice = LinuxError.InappropriateIoctl;

    private readonly EspVolume _esp;
    private readonly Guid _espPartition;
    private readonly GenerationStore _generations;

    internal SystemCopies(EspVolume esp, BootCopy current, Func<char, string> getOsDevicePath, GenerationStore generations)
    {
        _esp = esp;
        _espPartition = current.EspPartition;
        _generations = generations;
        Default = esp.ReadDefault();
        Current = Read(current.Letter);
        Other = Read(SystemDiskLayout.GetOtherCopy(current.Letter));

        SystemCopy Read(char copy) => new(copy, getOsDevicePath(copy), esp.CanStart(copy), esp.ReadImageInfo(copy));
    }

    /// <summary>Gets the copy that runs.</summary>
    public SystemCopy Current { get; }

    /// <summary>Gets the copy that does not run.</summary>
    public SystemCopy Other { get; private set; }

    /// <summary>Gets the letter of the copy that starts after a reset.</summary>
    public char Default { get; private set; }

    /// <summary>Gets how the firmware gets the order, for tests without a firmware.</summary>
    internal Action<char, Guid> WriteOrder { get; init; } = OrderOnce;

    /// <summary>Gets all disks that can be the one that was started, because they have the same identity.</summary>
    internal IReadOnlyList<BlockDeviceInfo> SameDisks { get; init; } = [];

    /// <summary>Gets what happens after each single change of the disk by <see cref="WriteOtherAsync"/>, for tests.</summary>
    internal Action? AfterChange { get; init; }

    /// <summary>
    /// Finds the disk that the boot loader was started from.
    /// </summary>
    /// <param name="disks">The disks of the machine.</param>
    /// <param name="espPartition">The partition GUID of its EFI system partition.</param>
    /// <returns>The first disk with this partition, or <see langword="null"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="disks"/> is null.</exception>
    public static BlockDeviceInfo? FindDisk(IReadOnlyList<BlockDeviceInfo> disks, Guid espPartition)
    {
        ArgumentNullException.ThrowIfNull(disks);
        return disks.FirstOrDefault(disk => disk.Inspection.HasStandaloneMelodyOsLayout && disk.Inspection.Partitions[0].UniqueGuid == espPartition);
    }

    /// <summary>
    /// Finds all disks with an EFI system partition: more than one when a disk is a copy of another. Nothing says then which one was started.
    /// </summary>
    internal static IReadOnlyList<BlockDeviceInfo> FindSameDisks(IReadOnlyList<BlockDeviceInfo> disks, Guid espPartition) =>
        [.. disks.Where(disk => disk.Inspection.Partitions.Any(partition => partition.UniqueGuid == espPartition))];

    /// <summary>
    /// Opens the copies on the disk that the boot loader was started from. The drivers of FAT are already loaded.
    /// </summary>
    /// <param name="current">The copy that runs.</param>
    /// <param name="disks">The disks of the machine.</param>
    /// <param name="generations">The generations and the boot records in the directory that both copies use, with the image that runs.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">The disk is not there.</exception>
    /// <exception cref="LinuxException">Its EFI system partition cannot be mounted.</exception>
    public static SystemCopies Open(BootCopy current, IReadOnlyList<BlockDeviceInfo> disks, GenerationStore generations)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(generations);
        BlockDeviceInfo disk = FindDisk(disks, current.EspPartition) ?? throw new IOException("The disk that this system was started from is not there.");
        EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly: false);
        try
        {
            return new SystemCopies(esp, current, copy => disk.GetOsDevicePath(copy)!, generations) { SameDisks = FindSameDisks(disks, current.EspPartition) };
        }
        catch
        {
            esp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Makes the copy that runs the default one, because it works.
    /// </summary>
    /// <exception cref="IOException">The disk cannot be written.</exception>
    /// <exception cref="LinuxException">The disk cannot be written.</exception>
    public void ConfirmCurrent()
    {
        if (Default != Current.Letter)
        {
            _esp.WriteDefault(Current.Letter);
            Default = Current.Letter;
        }

        // Last: a copy that finds the file of its own trial knows that it was confirmed.
        SystemTrial.Delete(_generations.RootDirectory);
    }

    /// <summary>
    /// Replaces the copy that does not run. It cannot start until all of it was written and read back, so the machine starts the copy
    /// that runs after an interruption at any moment. The next call then begins again.
    /// </summary>
    /// <param name="source">The new version.</param>
    /// <param name="onStep">What to do after each step, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops between two parts of the content. The other copy then does not exist.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="ArgumentException">The boot loader does not accept the kernel command line. Nothing has changed.</exception>
    /// <exception cref="InvalidOperationException">The copy that runs is not the default one, so the other copy is needed. Or another disk has the same identity, so this one could be the wrong one. Nothing has changed.</exception>
    /// <exception cref="InvalidDataException">The version does not fit this machine, and nothing has changed. Or its content is damaged.</exception>
    /// <exception cref="IOException">The source cannot be read, or the disk cannot be written.</exception>
    /// <exception cref="LinuxException">The disk cannot be written.</exception>
    public async Task WriteOtherAsync(ISystemImageSource source, Func<SystemCopyStep, Task>? onStep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Default != Current.Letter || !Current.CanStart)
            throw new InvalidOperationException($"Copy {Current.Letter} of the system does not start after a reset, so copy {Other.Letter} cannot be replaced.");
        if (SameDisks.Count > 1)
            throw new InvalidOperationException($"The disks {string.Join(", ", SameDisks.Select(static disk => disk.DevicePath))} have the same identity, because one is a copy of another. An update could write to the wrong one. Remove the others first.");

        char copy = Other.Letter;
        SystemImageInfo image = source.Image;
        byte[] bootConfig = SystemDiskLayout.CreateBootConfig(copy, image.CommandLine);
        string architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        if (image.Architecture != architecture) throw new InvalidDataException($"This version of the system is for {image.Architecture}, and this machine is {architecture}.");

        await using FileStream partition = OpenPartition(Other.OsDevicePath, out long partitionSize);
        if (image.Os.Length > partitionSize) throw new InvalidDataException($"The image has {image.Os.Length} bytes, and its partition only {partitionSize}.");
        Int128 needed = (Int128)image.Kernel.Length + image.Initramfs.Length + BufferSize; // No length of the description can make it overflow
        if (_esp.GetAvailableBytes(copy) is var available && needed > available)
            throw new InvalidDataException($"The kernel and the initramfs need {needed} bytes on the EFI system partition, and only {available} are free.");
        await StepAsync(SystemCopyStep.Checked).ConfigureAwait(false);

        // The settings first: without them, the boot loader does not look at the rest. Then all the others, because a power cut can have
        // damaged what the partition says of their content, and nothing can be written to such a file.
        Other = Other with { CanStart = false, Image = null };
        if (_esp.CanStart(copy))
        {
            _esp.DisableStart(copy);
            AfterChange?.Invoke();
        }

        foreach (string name in (string[])[SystemDiskLayout.BootConfigFileName, SystemDiskLayout.NewBootConfigFileName, SystemDiskLayout.ImageInfoFileName, SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName])
        {
            _esp.Delete(copy, name);
            _esp.Flush();
            AfterChange?.Invoke();
        }

        // What an image has failed before does not count when it is written again.
        _generations.ForgetOtherImages([]);
        AfterChange?.Invoke();
        await StepAsync(SystemCopyStep.Removed).ConfigureAwait(false);

        await using (Stream content = source.OpenOs()) await CopyAsync(content, partition, image.Os.Length).ConfigureAwait(false);
        partition.Flush(flushToDisk: true);
        await using (Stream content = source.OpenKernel()) await WriteFileAsync(SystemDiskLayout.KernelFileName, content, image.Kernel.Length).ConfigureAwait(false);
        await using (Stream content = source.OpenInitramfs()) await WriteFileAsync(SystemDiskLayout.InitramfsFileName, content, image.Initramfs.Length).ConfigureAwait(false);
        byte[] description = image.ToJson();
        await WriteFileAsync(SystemDiskLayout.ImageInfoFileName, new MemoryStream(description), description.Length).ConfigureAwait(false);
        await StepAsync(SystemCopyStep.Written).ConfigureAwait(false);

        // From the disk, and not from the memory of the kernel, which has what was meant.
        DropCache(partition);
        partition.Position = 0;
        await VerifyAsync("The image", partition, image.Os).ConfigureAwait(false);
        await VerifyFileAsync(SystemDiskLayout.KernelFileName, image.Kernel).ConfigureAwait(false);
        await VerifyFileAsync(SystemDiskLayout.InitramfsFileName, image.Initramfs).ConfigureAwait(false);
        await VerifyFileAsync(SystemDiskLayout.ImageInfoFileName, SystemImageFile.FromBytes(description)).ConfigureAwait(false);
        await StepAsync(SystemCopyStep.Verified).ConfigureAwait(false);

        // Under another name first, so that the boot loader never finds half of the settings. Without "overwrite", .NET copies the file
        // where a file cannot have two names, as in FAT.
        await WriteFileAsync(SystemDiskLayout.NewBootConfigFileName, new MemoryStream(bootConfig), bootConfig.Length).ConfigureAwait(false);
        File.Move(_esp.GetPath(copy, SystemDiskLayout.NewBootConfigFileName), _esp.GetPath(copy, SystemDiskLayout.BootConfigFileName), overwrite: true);
        _esp.Flush();
        AfterChange?.Invoke();
        Other = Other with { CanStart = true, Image = image };
        await StepAsync(SystemCopyStep.Complete).ConfigureAwait(false);

        Task StepAsync(SystemCopyStep step) => onStep?.Invoke(step) ?? Task.CompletedTask;

        async Task WriteFileAsync(string name, Stream content, long length)
        {
            await using (FileStream file = _esp.Create(copy, name))
            {
                await CopyAsync(content, file, length).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            _esp.Flush();
            AfterChange?.Invoke();
        }

        async Task VerifyFileAsync(string name, SystemImageFile expected)
        {
            await using FileStream file = File.OpenRead(_esp.GetPath(copy, name));
            DropCache(file);
            if (file.Length != expected.Length) throw new InvalidDataException($"The file {name} has {file.Length} bytes on the disk instead of {expected.Length}.");
            await VerifyAsync($"The file {name}", file, expected).ConfigureAwait(false);
        }

        async Task CopyAsync(Stream from, Stream to, long length)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                for (long left = length; left > 0;)
                {
                    int count = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, BufferSize)), cancellationToken).ConfigureAwait(false);
                    if (count == 0) throw new InvalidDataException($"The new version is not complete: a content of {length} bytes ends {left} bytes too early.");
                    await to.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    AfterChange?.Invoke();
                    left -= count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        async Task VerifyAsync(string what, Stream content, SystemImageFile expected)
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
                throw new InvalidDataException($"{what} on the disk is not what {SystemDiskLayout.ImageInfoFileName} describes. The new version or the disk is damaged.");
        }
    }

    /// <summary>
    /// Orders that the boot loader starts the other copy at the next start, and only at that one.
    /// </summary>
    /// <param name="waitForPc">Whether the copy only counts as working after the PC has confirmed it. See <see cref="SystemTrial.WaitForPc"/>.</param>
    /// <exception cref="InvalidOperationException">The other copy cannot start, or it is the default one, which starts after any reset.</exception>
    /// <exception cref="IOException">The trial cannot be stored.</exception>
    /// <exception cref="LinuxException">The firmware does not take the order.</exception>
    public void StartOtherOnce(bool waitForPc)
    {
        if (!Other.CanStart) throw new InvalidOperationException($"Copy {Other.Letter} of the system does not exist.");
        if (Default != Current.Letter) throw new InvalidOperationException($"Copy {Other.Letter} of the system is the default one, so it cannot be tried.");

        // The file first: after a power cut between both, the log has one trial too many, and not a start that nobody can explain.
        new SystemTrial(Other.Letter, Other.Image?.Generation, DateTimeOffset.UtcNow) { WaitForPc = waitForPc }.Save(_generations.RootDirectory);
        try
        {
            WriteOrder(Other.Letter, _espPartition);
        }
        catch
        {
            SystemTrial.Delete(_generations.RootDirectory);
            throw;
        }
    }

    /// <summary>
    /// Gives the firmware the order to start a copy once. It needs neither the disk nor its drivers, and does not check that the copy
    /// exists: the boot loader starts the default one when this one cannot be started.
    /// </summary>
    /// <param name="copy">The letter of the copy.</param>
    /// <param name="espPartition">The partition GUID of the EFI system partition with this copy.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    /// <exception cref="LinuxException">The firmware does not take the order.</exception>
    public static void OrderOnce(char copy, Guid espPartition) =>
        EfiVariables.Write(SystemDiskLayout.BootOnceVariable, SystemDiskLayout.BootOnceVendor, SystemDiskLayout.CreateBootOnce(copy, espPartition))
            .ThrowIfError($"order copy {copy} from the firmware");

    /// <inheritdoc />
    public void Dispose() => _esp.Dispose();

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
