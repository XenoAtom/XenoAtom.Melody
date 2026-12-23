// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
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
/// The two copies of the system on the disk that the boot loader was started from. Only one of them runs. The other one is started
/// once with <see cref="StartOtherOnce"/>, and becomes the default with <see cref="ConfirmCurrent"/>, when it has proved that it works.
/// </summary>
/// <remarks>
/// The rules of the boot loader are in <c>doc/01-design/02-boot-and-self-hosting.md</c>. The object keeps the EFI system partition
/// mounted until it is disposed.
/// </remarks>
public sealed class SystemCopies : IDisposable
{
    private readonly EspVolume _esp;
    private readonly Guid _espPartition;
    private readonly string _trialFolder;

    internal SystemCopies(EspVolume esp, BootCopy current, Func<char, string> getOsDevicePath, string trialFolder)
    {
        _esp = esp;
        _espPartition = current.EspPartition;
        _trialFolder = trialFolder;
        Default = esp.ReadDefault();
        Current = Read(current.Letter);
        Other = Read(SystemDiskLayout.GetOtherCopy(current.Letter));

        SystemCopy Read(char copy) => new(copy, getOsDevicePath(copy), esp.CanStart(copy), esp.ReadImageInfo(copy));
    }

    /// <summary>Gets the copy that runs.</summary>
    public SystemCopy Current { get; }

    /// <summary>Gets the copy that does not run.</summary>
    public SystemCopy Other { get; }

    /// <summary>Gets the letter of the copy that starts after a reset.</summary>
    public char Default { get; private set; }

    /// <summary>Gets how the firmware gets the order, for tests without a firmware.</summary>
    internal Action<char, Guid> WriteOrder { get; init; } = OrderOnce;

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
    /// Opens the copies on the disk that the boot loader was started from. The drivers of FAT are already loaded.
    /// </summary>
    /// <param name="current">The copy that runs.</param>
    /// <param name="disks">The disks of the machine.</param>
    /// <param name="trialFolder">The directory of <see cref="SystemTrial.FileName"/>, which both copies use.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="IOException">The disk is not there.</exception>
    /// <exception cref="LinuxException">Its EFI system partition cannot be mounted.</exception>
    public static SystemCopies Open(BootCopy current, IReadOnlyList<BlockDeviceInfo> disks, string trialFolder)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(trialFolder);
        BlockDeviceInfo disk = FindDisk(disks, current.EspPartition) ?? throw new IOException("The disk that this system was started from is not there.");
        EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly: false);
        try
        {
            return new SystemCopies(esp, current, copy => disk.GetOsDevicePath(copy)!, trialFolder);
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
        SystemTrial.Delete(_trialFolder);
    }

    /// <summary>
    /// Orders that the boot loader starts the other copy at the next start, and only at that one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The other copy cannot start, or it is the default one, which starts after any reset.</exception>
    /// <exception cref="IOException">The trial cannot be stored.</exception>
    /// <exception cref="LinuxException">The firmware does not take the order.</exception>
    public void StartOtherOnce()
    {
        if (!Other.CanStart) throw new InvalidOperationException($"Copy {Other.Letter} of the system does not exist.");
        if (Default != Current.Letter) throw new InvalidOperationException($"Copy {Other.Letter} of the system is the default one, so it cannot be tried.");

        // The file first: after a power cut between both, the log has one trial too many, and not a start that nobody can explain.
        new SystemTrial(Other.Letter, Other.Image?.Generation, DateTimeOffset.UtcNow).Save(_trialFolder);
        try
        {
            WriteOrder(Other.Letter, _espPartition);
        }
        catch
        {
            SystemTrial.Delete(_trialFolder);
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
}
