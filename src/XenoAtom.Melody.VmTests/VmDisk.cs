// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A raw disk image in the folder of the test. It keeps its content between the machines that use it.
/// </summary>
public sealed class VmDisk : IDisposable
{
    private readonly VmTestFolder _folder;

    private VmDisk(VmTestFolder folder)
    {
        _folder = folder;
        Path = folder.NewDiskPath();
    }

    /// <summary>
    /// Gets the path of the image file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Creates a disk without partitions. Melody installs itself on it at the first start.
    /// </summary>
    /// <param name="sizeMiB">The size. A larger disk makes the first start slower, because the installer reads all of it to prove that it is blank.</param>
    /// <returns>The disk.</returns>
    public static VmDisk CreateBlank(int sizeMiB = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeMiB);
        var disk = new VmDisk(VmTestFolder.Current);
        using var file = new FileStream(disk.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.SetLength((long)sizeMiB << 20);
        return disk;
    }

    /// <summary>
    /// Copies the disk. No machine may use it at that time.
    /// </summary>
    /// <returns>A disk with the same content.</returns>
    public VmDisk Copy()
    {
        var copy = new VmDisk(_folder);
        File.Copy(Path, copy.Path);
        return copy;
    }

    /// <inheritdoc />
    public void Dispose() => VmTestFolder.DeleteFile(Path);
}
