// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Another disk that Melody starts from, such as a USB stick: its default copy is the source of an update. Nothing on the disk changes.
/// </summary>
public sealed class SystemDiskSource : ISystemImageSource, IDisposable
{
    private readonly EspVolume _esp;
    private readonly char _copy;
    private readonly string _osDevicePath;

    internal SystemDiskSource(EspVolume esp, Func<char, string> getOsDevicePath, string? extraArguments)
    {
        _esp = esp;
        _copy = esp.ReadDefault();
        _osDevicePath = getOsDevicePath(_copy);
        Image = esp.ReadImageInfo(_copy) ?? throw new InvalidDataException($"Copy {_copy} of the system on this disk has no valid {SystemDiskLayout.ImageInfoFileName}.");
        CommandLine = $"{SystemDiskLayout.ReadCommandLine(File.ReadAllBytes(esp.GetPath(_copy, SystemDiskLayout.BootConfigFileName)))} {extraArguments}".Trim();
    }

    /// <inheritdoc />
    public SystemImageInfo Image { get; }

    /// <inheritdoc />
    public string CommandLine { get; }

    /// <summary>
    /// Opens a disk. The drivers of FAT are already loaded.
    /// </summary>
    /// <param name="disk">The disk.</param>
    /// <param name="extraArguments">Kernel parameters to add to those of its copy, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="disk"/> is null.</exception>
    /// <exception cref="ArgumentException">Melody does not start from this disk.</exception>
    /// <exception cref="IOException">Its files cannot be read.</exception>
    /// <exception cref="InvalidDataException">Its default copy is not complete.</exception>
    /// <exception cref="LinuxException">Its EFI system partition cannot be mounted.</exception>
    public static SystemDiskSource Open(BlockDeviceInfo disk, string? extraArguments)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (!disk.Inspection.HasStandaloneMelodyOsLayout) throw new ArgumentException($"The disk {disk.DevicePath} has no copy of the system.", nameof(disk));
        EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly: true);
        try
        {
            return new SystemDiskSource(esp, copy => disk.GetOsDevicePath(copy)!, extraArguments);
        }
        catch
        {
            esp.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public Stream OpenOs() => File.OpenRead(_osDevicePath);

    /// <inheritdoc />
    public Stream OpenKernel() => File.OpenRead(_esp.GetPath(_copy, SystemDiskLayout.KernelFileName));

    /// <inheritdoc />
    public Stream OpenInitramfs() => File.OpenRead(_esp.GetPath(_copy, SystemDiskLayout.InitramfsFileName));

    /// <inheritdoc />
    public void Dispose() => _esp.Dispose();
}
