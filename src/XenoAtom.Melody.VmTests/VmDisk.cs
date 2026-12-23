// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DiscUtils.Fat;
using DiscUtils.Streams;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A disk in the folder of the test, with the variables of the firmware that starts from it. Both keep their content between the
/// machines that use them.
/// </summary>
public sealed class VmDisk : IDisposable
{
    private readonly VmTestFolder _folder;
    private readonly VmImageDisk? _origin;
    private string _machineArguments = "";

    private VmDisk(VmTestFolder folder, VmImageDisk? origin)
    {
        _folder = folder;
        _origin = origin;
        Path = folder.NewDiskPath(origin is null ? ".img" : ".qcow2");
    }

    /// <summary>
    /// Gets the path of the image file.
    /// </summary>
    public string Path { get; }

    internal QemuDiskFormat Format => _origin is null ? QemuDiskFormat.Raw : QemuDiskFormat.Qcow2;

    /// <summary>
    /// Gets the file with the variables of the firmware. It exists after the first start with UEFI.
    /// </summary>
    internal string FirmwareVarsPath => Path + ".vars";

    /// <summary>
    /// Creates a disk without partitions. Melody installs itself on it at the first start.
    /// </summary>
    /// <param name="sizeMiB">The size. A larger disk makes the first start slower, because the installer reads all of it to prove that it is blank.</param>
    /// <returns>The disk.</returns>
    public static VmDisk CreateBlank(int sizeMiB = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeMiB);
        var disk = new VmDisk(VmTestFolder.Current, origin: null);
        using var file = new FileStream(disk.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.SetLength((long)sizeMiB << 20);
        return disk;
    }

    /// <summary>
    /// Creates a disk that starts with an image: the boot loader, the image as copy A, an empty copy B and an empty data partition.
    /// </summary>
    /// <param name="image">The image. Defaults to <see cref="VmImage.Default"/>.</param>
    /// <returns>The disk, for <see cref="VmFirmware.Uefi"/>. Its file contains only what the test changes.</returns>
    public static async Task<VmDisk> FromImageAsync(VmImage? image = null)
    {
        var origin = await (image ?? await VmImage.Default).Disk;
        var disk = new VmDisk(VmTestFolder.Current, origin);
        await RunQemuImgAsync(["create", "-q", "-f", "qcow2", "-b", origin.Path, "-F", "raw", disk.Path], disk._folder.CancellationToken);
        return disk;
    }

    /// <summary>
    /// Copies the disk and the variables of its firmware. No machine may use it at that time.
    /// </summary>
    /// <returns>A disk with the same content.</returns>
    public VmDisk Copy()
    {
        var copy = new VmDisk(_folder, _origin) { _machineArguments = _machineArguments };
        File.Copy(Path, copy.Path);
        if (File.Exists(FirmwareVarsPath)) File.Copy(FirmwareVarsPath, copy.FirmwareVarsPath);
        return copy;
    }

    /// <summary>
    /// Forgets the variables of the firmware, as when the disk moves to another machine.
    /// </summary>
    public void ForgetFirmware() => VmTestFolder.DeleteFile(FirmwareVarsPath);

    /// <summary>
    /// Changes or reads the files on the EFI system partition. No machine may use the disk at that time.
    /// </summary>
    /// <param name="edit">Gets the file system. Its paths have <c>\</c> between the names.</param>
    /// <param name="loseAllocations">Whether the allocation table stays as it was, as when the power goes after the directories were written: the space of the new files is still free.</param>
    /// <exception cref="InvalidOperationException">The disk was not created with <see cref="FromImageAsync"/>.</exception>
    public async Task EditEspAsync(Action<FatFileSystem> edit, bool loseAllocations = false)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (_origin is null) throw new InvalidOperationException("Only a disk that was created from an image has a known EFI system partition.");

        // Only this partition is copied, not the whole disk.
        var esp = Path + ".esp";
        var partition = string.Create(CultureInfo.InvariantCulture,
            $"driver=raw,offset={_origin.EspOffset},size={_origin.EspLength},file.driver=qcow2,file.file.driver=file,file.file.filename={QemuProfileBuilder.EscapeOptionPath(Path)}");
        try
        {
            await RunQemuImgAsync(["convert", "--image-opts", partition, "-O", "raw", esp], _folder.CancellationToken);
            var allocations = loseAllocations ? ReadAllocations(esp) : default;
            using (var fat = new FatFileSystem(new FileStream(esp, FileMode.Open, FileAccess.ReadWrite, FileShare.None), Ownership.Dispose)) edit(fat);
            if (loseAllocations)
            {
                using var raw = new FileStream(esp, FileMode.Open, FileAccess.Write, FileShare.None) { Position = allocations.Offset };
                raw.Write(allocations.Content);
            }

            await RunQemuImgAsync(["convert", "-n", "-f", "raw", esp, "--target-image-opts", partition], _folder.CancellationToken);
        }
        finally
        {
            VmTestFolder.DeleteFile(esp);
        }
    }

    /// <summary>
    /// Writes the kernel arguments that belong to this machine, or removes those of the start before.
    /// </summary>
    internal async Task SetMachineArgumentsAsync(IReadOnlyList<string> arguments)
    {
        var path = SystemDiskLayout.MachineConfigFile.Replace('/', '\\');
        var text = string.Join(' ', arguments);
        if (text == _machineArguments) return;
        await EditEspAsync(fat =>
        {
            if (fat.FileExists(path)) fat.DeleteFile(path);
            if (text.Length == 0) return;
            using var file = fat.OpenFile(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(Encoding.ASCII.GetBytes($"cmdline={text}\n"));
        });
        _machineArguments = text;
    }

    /// <summary>
    /// Creates the variables of the firmware at the first start.
    /// </summary>
    internal void PrepareFirmware(QemuUefiFirmware firmware)
    {
        if (File.Exists(FirmwareVarsPath)) return;
        var template = firmware.VarsTemplatePath ?? throw new InvalidOperationException($"The firmware '{firmware.CodePath}' has no file with variables, so an update cannot be tested.");
        using var source = File.OpenRead(template); // A copy of the file would also be read-only when the template is.
        using var target = new FileStream(FirmwareVarsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        VmTestFolder.DeleteFile(Path);
        VmTestFolder.DeleteFile(FirmwareVarsPath);
    }

    private static (long Offset, byte[] Content) ReadAllocations(string esp)
    {
        using var file = File.OpenRead(esp);
        Span<byte> boot = stackalloc byte[512];
        file.ReadExactly(boot);
        int sectorSize = BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]);
        var content = new byte[boot[16] * BinaryPrimitives.ReadUInt32LittleEndian(boot[36..]) * sectorSize];
        file.Position = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]) * sectorSize;
        var offset = file.Position;
        file.ReadExactly(content);
        return (offset, content);
    }

    private static async Task RunQemuImgAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var name = OperatingSystem.IsWindows() ? "qemu-img.exe" : "qemu-img";
        var besideQemu = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QemuProfileBuilder.FindQemuExecutable(TargetArchitecture.X64))!, name);
        var start = new ProcessStartInfo(File.Exists(besideQemu) ? besideQemu : name, arguments)
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"'{name}' did not start.");
        try
        {
            var error = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0) throw new InvalidOperationException($"{name} ended with exit code {process.ExitCode}: {error.Trim()}");
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
    }
}
