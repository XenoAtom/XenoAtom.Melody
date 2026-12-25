// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiscUtils.Fat;
using DiscUtils.Streams;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A disk in the folder of the test, with the variables of the firmware that starts from it. Both keep their content between the
/// machines that use them.
/// </summary>
public sealed class VmDisk : IDisposable
{
    private static readonly SemaphoreSlim Preparing = new(1);
    private static bool s_isPrepared;

    private readonly VmTestFolder _folder;
    private readonly VmImageDisk? _origin;

    // The kernel parameters of the machine that the disk has by itself, and all that are on it now.
    private string[] _ownArguments = [];
    private string _machineArguments = "";

    private VmDisk(VmTestFolder folder, QemuDiskFormat format, VmImageDisk? origin = null)
    {
        _folder = folder;
        _origin = origin;
        Format = format;
        Path = folder.NewDiskPath(format == QemuDiskFormat.Raw ? ".img" : ".qcow2");
    }

    /// <summary>
    /// Gets the path of the image file.
    /// </summary>
    public string Path { get; }

    internal QemuDiskFormat Format { get; }

    /// <summary>
    /// Gets or sets where the disk is connected. It can change between two machines, as when a stick is put into another PC.
    /// </summary>
    public QemuDiskBus Bus { get; set; }

    /// <summary>
    /// Gets or sets how fast the disk is, or <see langword="null"/> for the speed of this PC.
    /// </summary>
    public QemuDiskSpeed? Speed { get; set; }

    /// <summary>
    /// Gets whether the disk has the pairing of the machine. Otherwise it comes from QEMU, as for a virtual machine.
    /// </summary>
    internal bool HasPairing { get; private set; }

    /// <summary>
    /// Gets the file with the variables of the firmware. It exists after the first start with UEFI.
    /// </summary>
    internal string FirmwareVarsPath => Path + ".vars";

    /// <summary>
    /// Creates a disk without partitions. The setup mode of Melody prepares it at the first start.
    /// </summary>
    /// <param name="sizeMiB">The size. A larger disk makes the first start slower, because Melody reads all of it to prove that it is blank.</param>
    /// <returns>The disk.</returns>
    public static VmDisk CreateBlank(int sizeMiB = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeMiB);
        var disk = new VmDisk(VmTestFolder.Current, QemuDiskFormat.Raw);
        using var file = new FileStream(disk.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.SetLength((long)sizeMiB << 20);
        return disk;
    }

    /// <summary>
    /// Creates a disk that <see cref="VmImage.Default"/> has prepared and used once. The first start of a machine is some seconds faster than with a blank one.
    /// </summary>
    /// <returns>The disk. Its file contains only what the test changes.</returns>
    /// <remarks>The first call of a run starts a machine for it, so create the disk before the machine of the test.</remarks>
    public static async Task<VmDisk> CreatePreparedAsync()
    {
        var folder = VmTestFolder.Current;
        var origin = System.IO.Path.Combine(VmRun.Current.Folder, "prepared.img");
        await Preparing.WaitAsync(folder.CancellationToken);
        try
        {
            if (!s_isPrepared)
            {
                using var blank = CreateBlank();
                await using (var vm = await MelodyVm.StartAsync(new() { Disk = blank, IsLongTest = true })) // Other tests wait for it.
                {
                    await vm.Console.WaitForAsync("Confirmed active generation");
                    await vm.PressPowerButtonAsync();
                    await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
                }

                File.Move(blank.Path, origin, overwrite: true);
                s_isPrepared = true;
            }
        }
        finally
        {
            Preparing.Release();
        }

        var disk = new VmDisk(folder, QemuDiskFormat.Qcow2);
        await disk.CreateOverlayAsync(origin);
        return disk;
    }

    /// <summary>
    /// Creates a disk that starts with an image: the boot loader, the image as copy A, an empty copy B and an empty data partition.
    /// </summary>
    /// <param name="image">The image. Defaults to <see cref="VmImage.Default"/>.</param>
    /// <param name="sizeMiB">The size, or 0 for that of the file that <c>melody-builder</c> writes. A stick is larger than what is written to it, so nothing is at its end.</param>
    /// <returns>The disk, for <see cref="VmFirmware.Uefi"/>. Its file contains only what the test changes.</returns>
    public static async Task<VmDisk> FromImageAsync(VmImage? image = null, int sizeMiB = 0)
    {
        var origin = await (image ?? await VmImage.Default).Disk;
        var disk = new VmDisk(VmTestFolder.Current, QemuDiskFormat.Qcow2, origin);
        await disk.CreateOverlayAsync(origin.Path, sizeMiB);
        return disk;
    }

    /// <summary>
    /// Creates a stick for a real machine, as <c>melody usb</c> does. Its first partition has the pairing of the machine.
    /// </summary>
    /// <param name="image">An image for a stick, or <see langword="null"/> for <see cref="VmImage.Hardware"/>.</param>
    /// <returns>The stick, for <see cref="VmFirmware.Uefi"/>.</returns>
    /// <remarks><c>melody usb</c> makes sticks only for x64. On an Arm computer, this is one for a virtual machine, which starts from it and installs its system in the same way.</remarks>
    public static async Task<VmDisk> CreateStickAsync(VmImage? image = null)
    {
        VmTestFolder folder = VmTestFolder.Current;
        VmImageDisk origin = await (image ?? await VmImage.Hardware).Disk;
        PairingFile pairing = folder.Pair();
        var stick = new VmDisk(folder, QemuDiskFormat.Qcow2, origin) { Bus = QemuDiskBus.Usb, HasPairing = true, _ownArguments = [UsbStick.MachineArguments] };
        await stick.CreateOverlayAsync(origin.Path, sizeMiB: 8 << 10);
        await stick.EditEspAsync(fat => Write(fat, SystemDiskLayout.PairingFile, pairing.ToJson()));
        return stick;
    }

    /// <summary>
    /// Creates a disk of a PC that <c>melody setup</c> can use: large enough, at NVMe, with the partitions of Windows, which the kernel knows. <see cref="EditEspAsync"/> works when it has the system.
    /// </summary>
    /// <returns>The disk. Its file contains only what was written.</returns>
    public static async Task<VmDisk> CreateForSetupAsync()
    {
        // The first partition begins where that of each disk does, and has the smallest size that melody.storage gives it.
        var disk = new VmDisk(VmTestFolder.Current, QemuDiskFormat.Qcow2, new VmImageDisk("", 1 << 20, 256 << 20)) { Bus = QemuDiskBus.Nvme };
        var data = disk.Path + ".data";
        try
        {
            WriteWindows(data);
            await RunQemuImgAsync(["convert", "-f", "raw", "-O", "qcow2", data, disk.Path], disk._folder.CancellationToken);
        }
        finally
        {
            VmTestFolder.DeleteFile(data);
        }
        await RunQemuImgAsync(["resize", "-q", "-f", "qcow2", disk.Path, "8G"], disk._folder.CancellationToken);
        return disk;

        static void WriteWindows(string path)
        {
            const int Size = 64 << 20, Sector = GptDiskFormatter.SectorSize;
            byte[] content = new byte[Size];
            using var stream = new MemoryStream(content);
            GptPartitionRecord[] partitions =
            [
                new(1, GptDiskFormatter.EfiSystemPartitionTypeGuid, Guid.NewGuid(), 2048, 34815, 1UL << 63, "EFI system partition"),
                new(2, new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae"), Guid.NewGuid(), 34816, 67583, 1UL << 63, "Microsoft reserved partition"),
                new(3, new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"), Guid.NewGuid(), 67584, 129023, 0, "Basic data partition"),
            ];
            GptDiskFormatter.WriteTable(stream, Size, Guid.NewGuid(), partitions, areNew: false);
            foreach (GptPartitionRecord partition in partitions) RandomNumberGenerator.Fill(content.AsSpan((int)partition.FirstLba * Sector, 1 << 20));
            File.WriteAllBytes(path, content);
        }
    }

    /// <summary>
    /// Puts the disk into the place of the one from which its system was installed: it gets the variables of the firmware. No machine may use one of both at that time.
    /// </summary>
    /// <param name="stick">The first disk of the machine that has installed the system.</param>
    public void TakePlaceOf(VmDisk stick)
    {
        ArgumentNullException.ThrowIfNull(stick);
        File.Copy(stick.FirmwareVarsPath, FirmwareVarsPath, overwrite: true);
        // The installation has copied both.
        _machineArguments = stick._machineArguments;
        HasPairing = stick.HasPairing;
    }

    /// <summary>
    /// Copies the disk and the variables of its firmware. No machine may use it at that time.
    /// </summary>
    /// <returns>A disk with the same content.</returns>
    public VmDisk Copy()
    {
        var copy = new VmDisk(_folder, Format, _origin) { _ownArguments = _ownArguments, _machineArguments = _machineArguments, HasPairing = HasPairing, Bus = Bus, Speed = Speed };
        File.Copy(Path, copy.Path);
        if (File.Exists(FirmwareVarsPath)) File.Copy(FirmwareVarsPath, copy.FirmwareVarsPath);
        return copy;
    }

    /// <summary>
    /// Fails when something was written to a part of the disk that belongs neither to the boot loader nor to the data. No machine may use the disk at that time.
    /// </summary>
    /// <exception cref="InvalidOperationException">The disk was not created with <see cref="FromImageAsync"/>.</exception>
    public async Task AssertOnlyEspAndDataChangedAsync()
    {
        if (_origin is null) throw new InvalidOperationException("Only a disk that was created from an image has known partitions.");
        long dataOffset;
        using (var origin = File.OpenRead(_origin.Path))
        {
            var data = GptDiskFormatter.Inspect(origin, origin.Length).MelodyDataPartition ?? throw new InvalidOperationException("The disk has no data partition.");
            dataOffset = (long)data.FirstLba * 512;
        }

        // The file has what is different from the image, in blocks of 64 KiB.
        using var map = JsonDocument.Parse(await RunQemuImgAsync(["map", "--output=json", "-f", "qcow2", Path], _folder.CancellationToken));
        var hasData = false;
        foreach (var range in map.RootElement.EnumerateArray())
        {
            if (range.GetProperty("depth").GetInt32() != 0) continue;
            long start = range.GetProperty("start").GetInt64(), end = start + range.GetProperty("length").GetInt64();
            hasData |= end > dataOffset;
            Assert.IsTrue(start >= dataOffset || (start >= _origin.EspOffset && end <= _origin.EspOffset + _origin.EspLength), $"The bytes {start} to {end} of the disk were written.");
        }

        Assert.IsTrue(hasData, "Nothing was written to the data partition.");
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
        var esp = Path + ".esp";
        var partition = EspOfImage;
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
        var text = string.Join(' ', [.. _ownArguments, .. arguments]);
        if (text == _machineArguments) return;
        await EditEspAsync(fat => Write(fat, SystemDiskLayout.MachineConfigFile, text.Length == 0 ? null : Encoding.ASCII.GetBytes($"cmdline={text}\n")));
        _machineArguments = text;
    }

    /// <summary>
    /// Reads a file of the first partition. A machine may use the disk: what it has flushed is there.
    /// </summary>
    /// <param name="name">The name from <see cref="SystemDiskLayout"/>.</param>
    /// <returns>The file, or <see langword="null"/> when there is none, or the machine was writing at that moment.</returns>
    internal async Task<byte[]?> ReadEspFileAsync(string name)
    {
        var esp = Path + ".read";
        try
        {
            await RunQemuImgAsync(["convert", "-U", "--image-opts", EspOfImage, "-O", "raw", esp], _folder.CancellationToken);
            using var fat = new FatFileSystem(new FileStream(esp, FileMode.Open, FileAccess.Read, FileShare.None), Ownership.Dispose);
            var path = name.Replace('/', '\\');
            if (!fat.FileExists(path)) return null;
            using var file = fat.OpenFile(path, FileMode.Open, FileAccess.Read);
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return content;
        }
        catch (IOException) when (_folder.HasRunningVm)
        {
            return null;
        }
        finally
        {
            VmTestFolder.DeleteFile(esp);
        }
    }

    /// <summary>
    /// Gets whether the first partition has a text somewhere, also in space that is free. No machine may use the disk at that time.
    /// </summary>
    internal async Task<bool> EspContainsAsync(string text)
    {
        var esp = Path + ".read";
        try
        {
            await RunQemuImgAsync(["convert", "--image-opts", EspOfImage, "-O", "raw", esp], _folder.CancellationToken);
            return File.ReadAllBytes(esp).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;
        }
        finally
        {
            VmTestFolder.DeleteFile(esp);
        }
    }

    /// <summary>
    /// Finds a text on the whole disk, also in space that is free. No machine may use the disk at that time.
    /// </summary>
    /// <param name="text">The text, which has only ASCII characters.</param>
    /// <param name="contextLength">How many bytes before the text belong to the result.</param>
    /// <returns>What is before the text, for each place that has it.</returns>
    internal async Task<string[]> FindAsync(string text, int contextLength)
    {
        var raw = Path + ".read";
        try
        {
            await RunQemuImgAsync(["convert", "-f", Format == QemuDiskFormat.Raw ? "raw" : "qcow2", "-O", "raw", Path, raw], _folder.CancellationToken);
            using var content = new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
            return await FindAsync(content, text, contextLength, partLength: 64 << 20, _folder.CancellationToken);
        }
        finally
        {
            VmTestFolder.DeleteFile(raw);
        }
    }

    /// <summary>
    /// Finds a text in a stream, which can be larger than an array.
    /// </summary>
    /// <param name="content">The stream.</param>
    /// <param name="text">The text, which has only ASCII characters.</param>
    /// <param name="contextLength">How many bytes before the text belong to the result.</param>
    /// <param name="partLength">How many bytes are read at once. It is more than the length of the text and of its context together.</param>
    /// <param name="cancellationToken">Ends the search.</param>
    internal static async Task<string[]> FindAsync(Stream content, string text, int contextLength, int partLength, CancellationToken cancellationToken)
    {
        byte[] searched = Encoding.ASCII.GetBytes(text), buffer = new byte[partLength];
        var places = new List<string>();

        // Each part begins with the end of the one before, for a text on the border of two parts.
        int kept = 0, begin = 0;
        while (await content.ReadAtLeastAsync(buffer.AsMemory(kept), partLength - kept, throwOnEndOfStream: false, cancellationToken) is > 0 and var read)
        {
            int length = kept + read;
            for (; buffer.AsSpan(begin, length - begin).IndexOf(searched) is >= 0 and var next; begin += searched.Length)
            {
                begin += next;
                int context = Math.Min(begin, contextLength);
                places.Add(Encoding.Latin1.GetString(buffer, begin - context, context));
            }
            kept = Math.Min(length, contextLength + searched.Length - 1);
            begin = Math.Max(begin - (length - kept), Math.Max(0, kept - searched.Length + 1));
            buffer.AsSpan(length - kept, kept).CopyTo(buffer);
        }
        return [.. places];
    }

    /// <summary>Gets the first partition for <c>--image-opts</c> of <c>qemu-img</c>. So only this partition is copied, not the whole disk.</summary>
    private string EspOfImage => _origin is null
        ? throw new InvalidOperationException("Only a disk that was created from an image has a known EFI system partition.")
        : string.Create(CultureInfo.InvariantCulture, $"driver=raw,offset={_origin.EspOffset},size={_origin.EspLength},file.driver=qcow2,file.file.driver=file,file.file.filename={QemuProfileBuilder.EscapeOptionPath(Path)}");

    private static void Write(FatFileSystem fat, string name, byte[]? content)
    {
        var path = name.Replace('/', '\\');
        if (fat.FileExists(path)) fat.DeleteFile(path);
        if (content is null) return;
        using var file = fat.OpenFile(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(content);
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

    private Task CreateOverlayAsync(string origin, int sizeMiB = 0) =>
        RunQemuImgAsync(["create", "-q", "-f", "qcow2", "-b", origin, "-F", "raw", Path, .. (string[])(sizeMiB > 0 ? [$"{sizeMiB}M"] : [])], _folder.CancellationToken);

    private static async Task<string> RunQemuImgAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var name = OperatingSystem.IsWindows() ? "qemu-img.exe" : "qemu-img";
        var besideQemu = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QemuProfileBuilder.FindQemuExecutable(VmRun.Architecture))!, name);
        var start = new ProcessStartInfo(File.Exists(besideQemu) ? besideQemu : name, arguments)
        {
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"'{name}' did not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0) throw new InvalidOperationException($"{name} ended with exit code {process.ExitCode}: {error.Trim()}");
            return await output;
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
    }
}
