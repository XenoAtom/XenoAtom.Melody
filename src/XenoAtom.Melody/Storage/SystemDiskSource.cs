// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// A copy of the system on a disk that Melody starts from: the default one of another disk, such as a USB stick, or the one that runs. Nothing on the disk changes.
/// </summary>
public sealed class SystemDiskSource : ISystemImageSource, IDisposable
{
    private readonly EspVolume _esp;
    private readonly char _copy;
    private readonly string _osDevicePath;

    internal SystemDiskSource(EspVolume esp, Func<char, string> getOsDevicePath, string? extraArguments, char? copy = null)
    {
        _esp = esp;
        _copy = copy ?? esp.ReadDefault();
        _osDevicePath = getOsDevicePath(_copy);
        SystemImageInfo image = esp.ReadImageInfo(_copy) ?? throw new InvalidDataException($"Copy {_copy} of the system on this disk has no valid {SystemDiskLayout.ImageInfoFileName}.");
        Image = image with { CommandLine = $"{image.CommandLine} {extraArguments}".Trim() };
    }

    /// <inheritdoc />
    public SystemImageInfo Image { get; }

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
    public static SystemDiskSource Open(BlockDeviceInfo disk, string? extraArguments) => Open(disk, extraArguments, copy: null);

    /// <summary>
    /// Opens the copy that runs.
    /// </summary>
    /// <param name="disk">The disk that Melody runs from.</param>
    /// <param name="copy">The letter of the copy.</param>
    /// <exception cref="InvalidOperationException">The copy is not the default one, so it has not proved yet that it works.</exception>
    internal static SystemDiskSource OpenRunning(BlockDeviceInfo disk, char copy)
    {
        SystemDiskSource source = Open(disk, extraArguments: null, copy);
        if (source._esp.ReadDefault() == copy) return source;
        source.Dispose();
        throw new InvalidOperationException($"Copy {copy} of the system runs on trial, or because the default one is damaged. Install it when it is the default one.");
    }

    private static SystemDiskSource Open(BlockDeviceInfo disk, string? extraArguments, char? copy)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (!disk.Inspection.HasStandaloneMelodyOsLayout) throw new ArgumentException($"The disk {disk.DevicePath} has no copy of the system.", nameof(disk));
        // System mounts the partition of the running copy to write, for example to answer GetCopies meanwhile, and the kernel refuses to mount it in both ways.
        EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, disk.Inspection.Partitions[0].PartitionNumber), readOnly: copy is null);
        try
        {
            return new SystemDiskSource(esp, letter => disk.GetOsDevicePath(letter)!, extraArguments, copy);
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

    /// <summary>Reads a small file of the EFI system partition, which both copies use.</summary>
    /// <param name="name">Its name in <see cref="SystemDiskLayout"/>.</param>
    /// <returns>Its content, or <see langword="null"/> when it does not exist.</returns>
    internal byte[]? ReadFile(string name) => File.Exists(_esp.GetPath(name)) ? File.ReadAllBytes(_esp.GetPath(name)) : null;

    /// <inheritdoc />
    public void Dispose() => _esp.Dispose();
}
