// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Firmware;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Installs the system that runs, for example from a USB stick, on another disk, which <c>melody.storage</c> has prepared for it. It never partitions or formats: a disk that is not prepared, or that has
/// a system, is refused.
/// </summary>
/// <remarks>
/// Everything is written and read back before the settings of copy A, without which the boot loader finds no copy. So after an interruption at any moment, the disk does not start, and the next call
/// begins again. The object keeps the EFI system partitions of both disks mounted until it is disposed.
/// The new disk stays open from the check to the end. So its name cannot become the one of another disk meanwhile, also when it is pulled out.
/// </remarks>
public sealed class SystemInstaller : IDisposable
{
    /// <summary>The name of the entry in the boot menu of the firmware.</summary>
    public const string BootEntryName = "Melody";

    private const char FirstCopy = 'A';
    // Everybody who has the disk can read them, until its first start.
    private static readonly string[] s_privateFiles = [SystemDiskLayout.SecretsFile, SystemDiskLayout.PairingFile, SystemDiskLayout.SettingsFile];

    private const string PrepareAdvice = "'melody setup' prepares a disk";
    private static readonly TimeSpan s_maxWait = TimeSpan.FromSeconds(10);

    private readonly IDisposable _disk;
    private readonly EspVolume _esp;
    private readonly GptPartitionRecord _espPartition;
    private readonly string _osDevicePath;
    private readonly SystemDiskSource _source;

    internal SystemInstaller(IDisposable disk, EspVolume esp, GptPartitionRecord espPartition, string osDevicePath, SystemDiskSource source)
    {
        _disk = disk;
        _esp = esp;
        _espPartition = espPartition;
        _osDevicePath = osDevicePath;
        _source = source;
    }

    /// <summary>Gets what is installed.</summary>
    public SystemImageInfo Image => _source.Image;

    /// <summary>Gets how the firmware gets the entry, for tests without a firmware.</summary>
    internal Func<EfiBootEntry, LinuxResult<ushort>> StoreEntry { get; init; } = static entry => entry.StoreFirst();

    /// <summary>Gets what happens after each single change of the disk, for tests.</summary>
    internal Action? AfterChange { get; init; }

    /// <summary>
    /// Opens the disk that runs and the new one. Nothing is written. The kernel reads the partition table of the new disk again, because it was just written. The drivers of FAT are already loaded.
    /// </summary>
    /// <param name="current">The copy that runs.</param>
    /// <param name="disks">The disks of the machine.</param>
    /// <param name="target">The path of the new disk, such as <c>/dev/nvme0n1</c>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">The system cannot be installed on this disk, or the one that runs cannot be installed anywhere. The message tells why.</exception>
    /// <exception cref="IOException">A disk cannot be read.</exception>
    /// <exception cref="InvalidDataException">The running copy has no valid description.</exception>
    /// <exception cref="LinuxException">A disk cannot be used.</exception>
    public static SystemInstaller Open(BootCopy current, IReadOnlyList<BlockDeviceInfo> disks, string target)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(target);
        if (FindProblem(current, disks, target) is { } problem) throw new InvalidOperationException(problem);
        BlockDeviceInfo disk = disks.Single(disk => disk.DevicePath == target);
        FileStream opened = OpenChecked(disk);
        SystemDiskSource? source = null;
        EspVolume? esp = null;
        try
        {
            ReadPartitionsAgain(disk);
            source = SystemDiskSource.OpenRunning(SystemCopies.FindDisk(disks, current.EspPartition)!, current.Letter);
            esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(target, 1), readOnly: false);
            if (FindProblem(esp) is { } used) throw new InvalidOperationException($"{target} stays as it is: {used}");
            return new SystemInstaller(opened, esp, disk.Inspection.Partitions[0], disk.GetOsDevicePath(FirstCopy)!, source);
        }
        catch
        {
            esp?.Dispose();
            source?.Dispose();
            opened.Dispose();
            throw;
        }
    }

    /// <summary>Opens a disk, whose name keeps its meaning from then on, and checks that it is still the one with this table.</summary>
    /// <exception cref="InvalidOperationException">It is another disk, or its table has changed.</exception>
    /// <exception cref="IOException">The disk cannot be read.</exception>
    internal static FileStream OpenChecked(BlockDeviceInfo disk)
    {
        var opened = new FileStream(disk.DevicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            GptInspectionResult table = GptDiskFormatter.Inspect(opened, disk.SizeBytes);
            if (table.BackupHeaderValid && table.DiskGuid == disk.Inspection.DiskGuid && table.Partitions.SequenceEqual(disk.Inspection.Partitions)) return opened;
            throw new InvalidOperationException($"{disk.DevicePath} stays as it is: it is not the disk anymore that was checked.");
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    /// <summary>Finds out from the partition tables why the system cannot be installed on a disk.</summary>
    /// <param name="current">The copy that runs.</param>
    /// <param name="disks">The disks of the machine.</param>
    /// <param name="target">The path of the disk.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    internal static string? FindProblem(BootCopy current, IReadOnlyList<BlockDeviceInfo> disks, string target)
    {
        if (disks.FirstOrDefault(disk => disk.DevicePath == target) is not { } disk) return $"There is no disk {target}.";
        if (SystemCopies.FindDisk(disks, current.EspPartition) is not { } running) return "The disk that this system was started from is not there.";

        // Never by the path alone: two names can be one disk, and one disk can be a copy of the other.
        if (running.DevicePath == target || HasSameIdentity(disk, running)) return $"{target} stays as it is: Melody runs from it.";
        if (disks.FirstOrDefault(other => other.DevicePath != target && HasSameIdentity(disk, other)) is { } same) return $"{target} stays as it is: it has the same partitions as {same.DevicePath}, so both can be one disk.";
        if (disk.IsReadOnly) return $"{target} stays as it is: nothing can be written to it.";

        GptInspectionResult table = disk.Inspection;
        if (!table.HasStandaloneMelodyOsLayout || !table.HasMelodyLayout || !table.BackupHeaderValid || table.Partitions[0].TypeGuid != GptDiskFormatter.EfiSystemPartitionTypeGuid)
            return $"{target} stays as it is: it was not prepared for a system. {PrepareAdvice}, and erases what is on it.";
        return null;

        static bool HasSameIdentity(BlockDeviceInfo one, BlockDeviceInfo other) =>
            (one.Inspection.DiskGuid is { } id && id == other.Inspection.DiskGuid) || one.Inspection.Partitions.Any(partition => other.Inspection.Partitions.Any(candidate => candidate.UniqueGuid == partition.UniqueGuid));
    }

    /// <summary>Finds out from its files why a disk is not a new one.</summary>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    internal static string? FindProblem(EspVolume esp)
    {
        // Also one that the boot loader does not accept: an update has left it, so the disk had a system.
        foreach (char copy in (char[])['A', 'B'])
        {
            if (File.Exists(esp.GetPath(copy, SystemDiskLayout.BootConfigFileName))) return "a system of Melody is on it. Remove the stick to start it.";
        }

        // Only what an interrupted installation leaves, so not the boot loader of another system either.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SystemDiskLayout.DefaultFile, SystemDiskLayout.MachineConfigFile, SystemDiskLayout.GetCopyFolder('B') };
        known.UnionWith(s_privateFiles);
        foreach (string name in (string[])[SystemDiskLayout.NewBootConfigFileName, SystemDiskLayout.ImageInfoFileName, SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName]) known.Add($"{SystemDiskLayout.GetCopyFolder(FirstCopy)}/{name}");
        for (string? path = GetLoaderFile(); path is { Length: > 0 }; path = Path.GetDirectoryName(path)?.Replace('\\', '/')) known.Add(path);
        known.UnionWith([.. known.Select(static name => Path.GetDirectoryName(name)!.Replace('\\', '/'))]);
        string root = esp.GetPath("");
        string? other = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).FirstOrDefault(name => !known.Contains(name));
        return other is null ? null : $"its first partition has '{other}', which is not from Melody.";
    }

    private static string GetLoaderFile() => EfiBootEntry.GetDefaultFile(RuntimeInformation.ProcessArchitecture).Trim('\\').Replace('\\', '/');

    /// <summary>
    /// Writes the running copy of the system as copy A of the new disk, with the boot loader, the kernel parameters of the machine, its pairing and its settings, and reads all of it back. It also adds the disk to the boot
    /// menu of the firmware, before all others: many machines start the boot loader without it, but some do so only from a stick.
    /// </summary>
    /// <param name="pairing">The content of <c>pairing.json</c> of the machine. The new disk has the same pairing after its first start.</param>
    /// <param name="settings">The content of <see cref="SystemDiskLayout.SettingsFile"/>, or <see langword="null"/> when this machine sets nothing. The new disk has the same settings after its first start.</param>
    /// <param name="secrets">The content of <see cref="SystemDiskLayout.SecretsFile"/>, or <see langword="null"/> when the settings have no password.</param>
    /// <param name="onStep">What to do after each step, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops between two parts of the content. The disk does not start then.</param>
    /// <returns><see langword="null"/>, or a warning for a person when the firmware does not take the entry. The disk is complete nevertheless.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pairing"/> is null.</exception>
    /// <exception cref="ArgumentException">The boot loader does not accept the kernel command line. Nothing has changed.</exception>
    /// <exception cref="InvalidDataException">The system does not fit on the disk, and nothing has changed. Or a content is damaged.</exception>
    /// <exception cref="IOException">The running system cannot be read, or the disk cannot be written.</exception>
    /// <exception cref="LinuxException">The disk cannot be written.</exception>
    public async Task<string?> WriteAsync(byte[] pairing, byte[]? settings, byte[]? secrets, Func<SystemCopyStep, Task>? onStep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        string loader = GetLoaderFile();
        var files = new List<(string Name, byte[] Content)>
        {
            (loader, _source.ReadFile(loader) ?? throw new InvalidDataException($"The disk that runs has no {loader}, so its boot loader cannot be installed.")),
            (SystemDiskLayout.DefaultFile, SystemDiskLayout.CreateDefaultFile(FirstCopy)),
            (SystemDiskLayout.PairingFile, pairing),
        };
        if (settings is not null) files.Add((SystemDiskLayout.SettingsFile, settings));
        if (secrets is not null) files.Add((SystemDiskLayout.SecretsFile, secrets));
        if (_source.ReadFile(SystemDiskLayout.MachineConfigFile) is { } parameters) files.Add((SystemDiskLayout.MachineConfigFile, parameters));

        var writer = new SystemCopyWriter(_esp, FirstCopy, AfterChange, cancellationToken);
        await using FileStream partition = writer.Open(Image, _osDevicePath);
        await StepAsync(SystemCopyStep.Checked).ConfigureAwait(false);

        // What an interrupted installation has left. The copy has no settings yet, see FindProblem.
        ErasePrivateFiles();
        foreach (string name in (string[])[SystemDiskLayout.NewBootConfigFileName, SystemDiskLayout.ImageInfoFileName, SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName]) Delete(_esp.GetPath(FirstCopy, name));
        foreach (string name in (string[])[loader, SystemDiskLayout.DefaultFile, SystemDiskLayout.MachineConfigFile]) Delete(_esp.GetPath(name));
        foreach (string folder in (string[])[Path.GetDirectoryName(loader)!, SystemDiskLayout.GetCopyFolder('A'), SystemDiskLayout.GetCopyFolder('B')])
        {
            if (Directory.Exists(_esp.GetPath(folder))) continue;
            Directory.CreateDirectory(_esp.GetPath(folder));
            _esp.Flush();
            AfterChange?.Invoke();
        }
        await StepAsync(SystemCopyStep.Removed).ConfigureAwait(false);

        await writer.WriteAsync(_source, partition).ConfigureAwait(false);
        string? warning;
        try
        {
            foreach ((string name, byte[] content) in files) await writer.WriteFileAsync(name, content).ConfigureAwait(false);
            await StepAsync(SystemCopyStep.Written).ConfigureAwait(false);

            await writer.VerifyAsync(Image, partition).ConfigureAwait(false);
            foreach ((string name, byte[] content) in files) await writer.VerifyFileAsync(name, SystemImageFile.FromBytes(content)).ConfigureAwait(false);
            await StepAsync(SystemCopyStep.Verified).ConfigureAwait(false);

            // Write the firmware entry first. Otherwise a power cut could leave a complete disk that the firmware never starts and the installer refuses to touch.
            warning = AddBootEntry();
            AfterChange?.Invoke();
            await writer.EnableAsync(Image.CommandLine).ConfigureAwait(false);
        }
        catch (Exception failure) when (!writer.IsEnabled && failure is IOException or InvalidDataException or UnauthorizedAccessException or LinuxException or OperationCanceledException)
        {
            // No first start will move these files off the readable partition.
            try
            {
                ErasePrivateFiles();
            }
            catch (IOException problem)
            {
                throw new IOException($"{failure.Message} {problem.Message}", failure);
            }
            throw;
        }
        await StepAsync(SystemCopyStep.Complete).ConfigureAwait(false);
        return warning;

        Task StepAsync(SystemCopyStep step) => onStep?.Invoke(step) ?? Task.CompletedTask;

        void Delete(string path)
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            _esp.Flush();
            AfterChange?.Invoke();
        }
    }

    private void ErasePrivateFiles()
    {
        // Try all of them even if one cannot be erased.
        Exception? problem = null;
        foreach (string name in s_privateFiles)
        {
            try
            {
                if (_esp.EraseFile(name)) AfterChange?.Invoke();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
            {
                problem ??= exception;
            }
        }
        if (problem is not null) throw new IOException($"Private files may still be on the first partition. Retry the installation. {problem.Message}", problem);
    }

    private string? AddBootEntry()
    {
        var entry = new EfiBootEntry(BootEntryName, new EfiPartition((uint)_espPartition.PartitionNumber, _espPartition.FirstLba, _espPartition.LastLba - _espPartition.FirstLba + 1, _espPartition.UniqueGuid),
            EfiBootEntry.GetDefaultFile(RuntimeInformation.ProcessArchitecture));
        LinuxResult<ushort> stored = StoreEntry(entry);
        return stored.IsSuccess ? null : $"The firmware has not taken the entry '{BootEntryName}' for its boot menu: {stored.Error}. Most machines start the disk without it. When this one does not, choose the disk in the setup of its firmware.";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _esp.Dispose();
        _source.Dispose();
        _disk.Dispose();
    }

    /// <summary>
    /// Has the kernel read the partition table, and waits until its partitions are those of the table. <c>melody.storage</c> can look at a partition at the same moment, and the kernel refuses then.
    /// </summary>
    private static void ReadPartitionsAgain(BlockDeviceInfo disk)
    {
        long start = Environment.TickCount64;
        LinuxError error;
        do
        {
            using OwnedFd device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(disk.DevicePath), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError($"open {disk.DevicePath}");
            using FdLease lease = device.Borrow();
            LinuxResult read = LinuxBlockDevice.ReReadPartitionTable(lease.Fd);
            if (read.IsSuccess && disk.Inspection.Partitions.All(partition => BlockDeviceDiscovery.IsPartitionOf(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, partition.PartitionNumber), partition))) return;
            error = read.Error;
            Thread.Sleep(50);
        }
        while (Environment.TickCount64 - start < s_maxWait.TotalMilliseconds);
        throw new IOException($"The kernel does not know the partitions of {disk.DevicePath} as its table describes them{(error == default ? "" : $": {error}")}. Restart the machine, and try again.");
    }
}
