// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService;

/// <summary>What the service needs from the kernel and from the programs of the image. A test replaces it.</summary>
internal interface IDiskMachine
{
    /// <summary>Finds out from which device Melody runs.</summary>
    SystemDevice GetSystemDevice();

    /// <summary>Opens a disk or a partition to read it. Others can use it at the same time.</summary>
    /// <param name="path">The device file.</param>
    /// <exception cref="IOException">The device cannot be opened, for example because it has no medium.</exception>
    OpenedDevice OpenToRead(string path);

    /// <summary>
    /// Opens a disk or a partition to read and write it, for nobody else at the same time. What it reads comes from the disk itself and not from a cache, and <see cref="Stream.Flush"/> returns when
    /// the disk itself has the data.
    /// </summary>
    /// <param name="path">The device file.</param>
    /// <exception cref="DiskInUseException">The disk or one of its partitions is mounted, or somebody else has it in the same way.</exception>
    /// <exception cref="IOException">The device cannot be opened.</exception>
    OpenedDevice OpenAlone(string path);

    /// <summary>Runs a program of the image until it ends.</summary>
    /// <param name="program">Its name.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <returns><see langword="null"/> when it has succeeded, otherwise what it said.</returns>
    Task<string?> RunAsync(string program, string[] arguments);
}

/// <summary>A disk or a partition that is open. Until it is closed, the kernel gives neither its number nor its name to another disk, also when it was pulled out.</summary>
/// <param name="stream">Its content.</param>
/// <param name="facts">What the kernel knows of the device behind the stream, whatever its name means now.</param>
internal sealed class OpenedDevice(Stream stream, DeviceFacts facts) : IDisposable
{
    internal Stream Stream { get; } = stream;

    internal DeviceFacts Facts { get; } = facts;

    /// <summary>Reads the partition table.</summary>
    /// <exception cref="IOException">The start or the end of the disk cannot be read.</exception>
    internal GptInspectionResult ReadTable()
    {
        // Without its last sector, a disk would look like one without a table.
        Stream.Seek(Facts.Bytes - GptDiskFormatter.SectorSize, SeekOrigin.Begin);
        Stream.ReadExactly(new byte[GptDiskFormatter.SectorSize]);
        return GptDiskFormatter.Inspect(Stream, Facts.Bytes);
    }

    public void Dispose() => Stream.Dispose();
}

/// <summary>The number of a device in the kernel.</summary>
internal readonly record struct DeviceNumber(uint Major, uint Minor);

/// <summary>What the kernel knows of a disk or a partition.</summary>
/// <param name="Number">The number of the device.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="StartSector">Where it begins on its disk, in sectors of 512 bytes: 0 for a whole disk, or -1 when the driver does not tell.</param>
/// <param name="SectorSize">The smallest number of bytes that it reads or writes.</param>
/// <param name="IsReadOnly">Whether nothing can be written to it.</param>
internal sealed record DeviceFacts(DeviceNumber Number, long Bytes, long StartSector, int SectorSize, bool IsReadOnly)
{
    /// <summary>Gets what the kernel has counted the disk as. The next disk with the same number and the same name has another one.</summary>
    internal ulong Sequence { get; init; }
}

/// <summary>From where Melody runs.</summary>
/// <param name="IsKnown">Whether it could be found out. If not, it could be any disk.</param>
/// <param name="Number">The disk or the partition, or <see langword="null"/> when Melody runs from memory.</param>
internal readonly record struct SystemDevice(bool IsKnown, DeviceNumber? Number);

/// <summary>Somebody uses the disk.</summary>
internal sealed class DiskInUseException(string path) : IOException($"{path} is in use");
