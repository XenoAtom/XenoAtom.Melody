// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Options controlling a Melody OS disk installation onto a target block device.
/// </summary>
public sealed class MelodyInstallOptions
{
    /// <summary>Gets or sets the whole-disk target block device path (for example <c>/dev/vda</c> or <c>/dev/nvme0n1</c>).</summary>
    public required string TargetDiskPath { get; init; }

    /// <summary>Gets or sets the EFI System Partition size in bytes. Defaults to 64 MiB.</summary>
    public long EspSizeBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets or sets whether overwriting a disk that already contains a partition table or data is permitted.
    /// Defaults to <see langword="false"/> (refuses non-blank disks unless explicitly confirmed).
    /// </summary>
    public bool AllowOverwriteExisting { get; set; }

    /// <summary>Gets or sets the mount point where Partition 2 (<c>MelodyData</c>) will be mounted (defaults to <c>/melody</c>).</summary>
    public string MountPoint { get; set; } = "/melody";

    /// <summary>Gets or sets an optional source directory whose contents are copied onto the newly mounted persistent volume.</summary>
    public string? StageSourceDirectory { get; set; } = "/melody";

    /// <summary>Gets or sets the optional explicit path to <c>mkfs.fat</c> (probed automatically if null).</summary>
    public string? MkfsFatPath { get; set; }

    /// <summary>Gets or sets the optional explicit path to <c>mke2fs</c> (probed automatically if null).</summary>
    public string? Mke2fsPath { get; set; }

    /// <summary>Gets or sets how long to wait for kernel partition nodes to materialize after <c>BLKRRPART</c>.</summary>
    public TimeSpan PartitionWaitTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Result of running <see cref="MelodyInstaller"/>.
/// </summary>
public sealed record MelodyInstallResult(
    bool Succeeded,
    string TargetDiskPath,
    string EspPartitionPath,
    string DataPartitionPath,
    string Message,
    GptPartitionLayout? Layout = null,
    int CopiedFiles = 0);

/// <summary>
/// Abstraction for invoking pinned native installer commands (<c>mkfs.fat</c>, <c>mke2fs</c>) without a shell,
/// enabling deterministic unit testing on non-Linux hosts.
/// </summary>
public interface IInstallerCommandRunner
{
    /// <summary>Executes <paramref name="executablePath"/> directly with <paramref name="arguments"/> (no shell).</summary>
    Task<(int ExitCode, string Output)> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken);
}

/// <summary>
/// Platform hooks for <see cref="MelodyInstaller"/> (block-device sizing/re-read, filesystem module loading, and mount).
/// </summary>
public interface IInstallerStoragePlatform
{
    /// <summary>Returns the disk size in bytes for <paramref name="diskPath"/>.</summary>
    long GetDiskSizeBytes(string diskPath);

    /// <summary>Flushes buffers and triggers <c>BLKRRPART</c> so newly written GPT partitions appear under <c>/dev</c>.</summary>
    void ReReadPartitions(string diskPath);

    /// <summary>Waits until <paramref name="partitionPaths"/> exist, optionally pumping hotplug uevents.</summary>
    Task<bool> WaitForPartitionNodesAsync(IReadOnlyList<string> partitionPaths, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Ensures kernel support for <c>ext4</c> is loaded and mounts <paramref name="devicePath"/> at <paramref name="mountPoint"/>.</summary>
    bool MountExt4(string devicePath, string mountPoint, out string? error);

    /// <summary>Detaches the newly mounted filesystem if populating it failed.</summary>
    /// <exception cref="LinuxException">The mount could not be detached.</exception>
    void DetachMount(string mountPoint);

    /// <summary>Synchronizes the mounted filesystem at <paramref name="mountPoint"/>.</summary>
    void SyncMount(string mountPoint);
}

/// <summary>
/// Orchestrates Melody OS disk installation: validates blank/confirmed target disk, writes a pure-C# GPT
/// layout (FAT32 ESP + ext4 <c>MelodyData</c>), invokes pinned Alpine <c>mkfs.fat</c> and <c>mke2fs</c> directly
/// via <c>xenolinux_spawn</c> (zero <c>/bin/sh</c>), mounts the persistent ext4 volume onto <c>/melody</c>,
/// and copies staged OS generation files durably onto disk.
/// </summary>
public sealed class MelodyInstaller
{
    private static readonly string[] DefaultMkfsFatCandidates = ["/sbin/mkfs.fat", "/usr/sbin/mkfs.fat"];
    private static readonly string[] DefaultMke2fsCandidates = ["/sbin/mke2fs", "/usr/sbin/mke2fs"];

    private readonly IInstallerCommandRunner _commandRunner;
    private readonly IInstallerStoragePlatform _platform;
    private readonly BoundedRingLogger? _logger;

    /// <summary>
    /// Initializes a new <see cref="MelodyInstaller"/>.
    /// </summary>
    public MelodyInstaller(
        IInstallerCommandRunner commandRunner,
        IInstallerStoragePlatform platform,
        BoundedRingLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(platform);

        _commandRunner = commandRunner;
        _platform = platform;
        _logger = logger;
    }

    /// <summary>
    /// Executes the full Melody installation onto <see cref="MelodyInstallOptions.TargetDiskPath"/>.
    /// </summary>
    public async Task<MelodyInstallResult> InstallAsync(MelodyInstallOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TargetDiskPath);

        string diskPath = options.TargetDiskPath;
        string espPath = BlockDeviceDiscovery.GetPartitionDevicePath(diskPath, 1);
        string dataPath = BlockDeviceDiscovery.GetPartitionDevicePath(diskPath, 2);

        if (!File.Exists(diskPath))
        {
            return new MelodyInstallResult(false, diskPath, espPath, dataPath, $"Target block device '{diskPath}' does not exist.");
        }

        string? mke2fs = ResolveTool(options.Mke2fsPath, DefaultMke2fsCandidates);
        if (mke2fs is null)
        {
            return new MelodyInstallResult(false, diskPath, espPath, dataPath, "Required ext4 formatter 'mke2fs' was not found in /sbin or /usr/sbin.");
        }

        long diskSize = _platform.GetDiskSizeBytes(diskPath);
        // One aligned MiB at each end for GPT, plus the requested ESP and minimum data volume.
        const long mib = 1024 * 1024;
        if (options.EspSizeBytes < GptLayoutOptions.MinimumEspSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "ESP is too small for FAT32.");
        long minimumMiB = (options.EspSizeBytes - 1) / mib + 1 + GptLayoutOptions.MinimumDataSizeBytes / mib + 2;
        if (diskSize / mib < minimumMiB)
        {
            return new MelodyInstallResult(
                false,
                diskPath,
                espPath,
                dataPath,
                $"Target disk '{diskPath}' ({diskSize / (1024 * 1024)} MiB) is smaller than the minimum required size ({minimumMiB} MiB).");
        }

        // 1. Inspect disk safety gate: never overwrite existing partitions/data unless explicitly permitted.
        GptInspectionResult inspection;
        using (var readStream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            inspection = GptDiskFormatter.Inspect(readStream, diskSize);
        }

        // This gate is shared with the recovery console (which requests overwrite after YES).
        // A whole-disk reinstall would destroy the ESP and the mounted OS before BLKRRPART.
        if (inspection.Kind == DiskPartitionTableKind.Gpt &&
            (!inspection.PrimaryHeaderValid || !inspection.BackupHeaderValid ||
             inspection.Partitions.Any(static p => p.Name == "MelodyOS")))
        {
            return new MelodyInstallResult(false, diskPath, espPath, dataPath,
                $"Refusing whole-disk install on '{diskPath}': protected MelodyOS or damaged GPT.");
        }

        if (!options.AllowOverwriteExisting && (inspection.Kind != DiskPartitionTableKind.Blank ||
            !IsPartitionBlank(diskPath, diskSize, cancellationToken)))
        {
            return new MelodyInstallResult(
                false,
                diskPath,
                espPath,
                dataPath,
                $"Refusing to overwrite non-blank disk '{diskPath}' (detected: {inspection.Kind}). Pass explicit overwrite confirmation to wipe.");
        }

        return await InstallCoreAsync(options, espPath, dataPath, diskSize, mke2fs, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Formats only the verified MelodyData GPT partition, mounts it and seeds the staged files and manifest.
    /// Overwrite never authorizes a different partition, a read-only partition or an invalid GPT.
    /// </summary>
    /// <exception cref="ArgumentException">A required path is empty.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public async Task<MelodyInstallResult> FormatExistingDataPartitionAsync(
        string targetDiskPath,
        string dataPartitionPath,
        string mountPoint = "/melody",
        string? stageSourceDirectory = "/melody",
        bool allowOverwrite = false,
        string? mke2fsPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDiskPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataPartitionPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPoint);
        cancellationToken.ThrowIfCancellationRequested();

        string espPath = BlockDeviceDiscovery.GetPartitionDevicePath(targetDiskPath, 1);
        MelodyInstallResult Refuse(string message) => new(false, targetDiskPath, espPath, dataPartitionPath, message);
        if (!File.Exists(targetDiskPath) || !File.Exists(dataPartitionPath))
        {
            return Refuse($"Disk '{targetDiskPath}' or data partition '{dataPartitionPath}' does not exist.");
        }

        long size = _platform.GetDiskSizeBytes(targetDiskPath);
        GptInspectionResult inspection;
        using (var stream = new FileStream(targetDiskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            inspection = GptDiskFormatter.Inspect(stream, size);
        }

        if (!inspection.HasMelodyLayout || !inspection.BackupHeaderValid ||
            inspection.DiskGuid is not Guid diskGuid || inspection.MelodyDataPartition is not { } data ||
            dataPartitionPath != BlockDeviceDiscovery.GetPartitionDevicePath(targetDiskPath, data.PartitionNumber) ||
            (data.Attributes & (1UL << 60)) != 0 || data.SizeBytes < GptLayoutOptions.MinimumDataSizeBytes)
        {
            return Refuse($"Refusing to format '{dataPartitionPath}': expected a writable MelodyData partition on a valid Melody GPT.");
        }

        string? mke2fs = ResolveTool(mke2fsPath, DefaultMke2fsCandidates);
        if (mke2fs is null) return Refuse("Required ext4 formatter 'mke2fs' was not found in /sbin or /usr/sbin.");
        if (!allowOverwrite && !IsPartitionBlank(dataPartitionPath, (long)data.SizeBytes, cancellationToken))
        {
            return Refuse($"Refusing to format non-blank partition '{dataPartitionPath}' or incomplete device read.");
        }

        var layout = new GptPartitionLayout(size, diskGuid, inspection.Partitions[0], data);
        return await InstallCoreAsync(new MelodyInstallOptions
        {
            TargetDiskPath = targetDiskPath, MountPoint = mountPoint, StageSourceDirectory = stageSourceDirectory,
        }, espPath, dataPartitionPath, size, mke2fs, layout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MelodyInstallResult> InstallCoreAsync(
        MelodyInstallOptions options, string espPath, string dataPath, long diskSize, string mke2fs,
        GptPartitionLayout? existingLayout, CancellationToken cancellationToken)
    {
        string diskPath = options.TargetDiskPath;
        // Preserve staged initramfs files before mounting over the source directory.
        string? tempStageDir = null;
        string? copySourceDir = null;
        bool mounted = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(options.StageSourceDirectory) && Directory.Exists(options.StageSourceDirectory))
            {
                copySourceDir = options.StageSourceDirectory;
                if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(copySourceDir)) ==
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.MountPoint)))
                {
                    tempStageDir = Path.Combine(Directory.Exists("/run") ? "/run" : Path.GetTempPath(), "melody-install-stage-" + Guid.NewGuid().ToString("N"));
                    CopyDirectoryRecursive(copySourceDir, tempStageDir);
                    copySourceDir = tempStageDir;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var layout = existingLayout;
            if (layout is null)
            {
                _logger?.Info("installer", $"Writing GPT partition table to '{diskPath}' ({diskSize / (1024 * 1024)} MiB)...");
                using (var writeStream = new FileStream(diskPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    layout = GptDiskFormatter.Format(writeStream, diskSize, new GptLayoutOptions { EspSizeBytes = options.EspSizeBytes });
                    writeStream.Flush(flushToDisk: true);
                }

                _platform.ReReadPartitions(diskPath);
                if (!await _platform.WaitForPartitionNodesAsync([espPath, dataPath], options.PartitionWaitTimeout, cancellationToken).ConfigureAwait(false))
                {
                    return new MelodyInstallResult(false, diskPath, espPath, dataPath, $"Timed out waiting for partition nodes '{espPath}' and '{dataPath}' after BLKRRPART.", layout);
                }

                if (ResolveTool(options.MkfsFatPath, DefaultMkfsFatCandidates) is { } mkfsFat)
                {
                    _logger?.Info("installer", $"Formatting EFI System Partition '{espPath}' (FAT32) via '{mkfsFat}'...");
                    var (fatExit, fatOut) = await _commandRunner.RunAsync(
                        mkfsFat, [mkfsFat, "-F", "32", "-n", "MELODYEFI", espPath], cancellationToken).ConfigureAwait(false);
                    if (fatExit != 0)
                    {
                        return new MelodyInstallResult(false, diskPath, espPath, dataPath, $"mkfs.fat failed on '{espPath}' (exit={fatExit}): {fatOut}", layout);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            _logger?.Info("installer", $"Formatting persistent data partition '{dataPath}' (ext4) via '{mke2fs}'...");
            var (extExit, extOut) = await _commandRunner.RunAsync(
                mke2fs,
                [mke2fs, "-t", "ext4", "-F", "-L", "MelodyData", "-q", dataPath],
                cancellationToken).ConfigureAwait(false);
            if (extExit != 0)
            {
                return new MelodyInstallResult(false, diskPath, espPath, dataPath, $"mke2fs failed on '{dataPath}' (exit={extExit}): {extOut}", layout);
            }

            // Both paths seed the same generation, shared frameworks and install manifest.
            if (!_platform.MountExt4(dataPath, options.MountPoint, out string? mountErr))
            {
                return new MelodyInstallResult(false, diskPath, espPath, dataPath, $"Failed to mount freshly formatted '{dataPath}' on '{options.MountPoint}': {mountErr}", layout);
            }

            mounted = true;
            foreach (string subDir in new[] { "apps", "bin", "config", "shared", "state" })
            {
                Directory.CreateDirectory(Path.Combine(options.MountPoint, subDir));
            }

            int copiedFiles = 0;
            if (copySourceDir is not null && Directory.Exists(copySourceDir))
            {
                copiedFiles = CopyDirectoryRecursive(copySourceDir, options.MountPoint);
            }

            // Persist the booted image's immutable shared framework version(s) onto /melody/shared/
            // so future OS upgrades and rollbacks never lose a previous generation's framework closure.
            copiedFiles += SyncPersistentSharedFrameworks(
                persistentSharedRoot: Path.Combine(options.MountPoint, "shared"),
                runtimeSharedRoot: MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot);

            WriteInstallManifest(options.MountPoint, diskPath, espPath, dataPath, layout);
            _platform.SyncMount(options.MountPoint);

            string summary = $"Installed Melody OS onto '{diskPath}' (ESP={espPath} {layout.EspPartition.SizeBytes / (1024UL * 1024UL)} MiB FAT32, Data={dataPath} {layout.DataPartition.SizeBytes / (1024UL * 1024UL)} MiB ext4, copied={copiedFiles} file(s)).";
            _logger?.Info("installer", summary);
            return new MelodyInstallResult(true, diskPath, espPath, dataPath, summary, layout, copiedFiles);
        }
        catch when (mounted)
        {
            _platform.DetachMount(options.MountPoint);
            throw;
        }
        finally
        {
            if (tempStageDir is not null && Directory.Exists(tempStageDir))
            {
                try
                {
                    Directory.Delete(tempStageDir, recursive: true);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="devicePath"/> contains an ext2/3/4 superblock magic (<c>0xEF53</c>) at byte offset <c>1080</c>.
    /// </summary>
    public static bool HasExt4Superblock(string devicePath)
    {
        try
        {
            if (!File.Exists(devicePath))
            {
                return false;
            }

            Span<byte> buf = stackalloc byte[2];
            using var fs = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(1024 + 0x38, SeekOrigin.Begin);
            fs.ReadExactly(buf);

            return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf) == 0xEF53;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Checks an entire partition for zeroes. Unreadable or truncated devices are never considered blank.</summary>
    public static bool IsPartitionBlank(string devicePath) => IsPartitionBlank(devicePath, null, CancellationToken.None);

    private static bool IsPartitionBlank(string devicePath, long? expectedBytes, CancellationToken cancellationToken)
    {
        // Superblocks and user data can start far beyond the first 8 KiB. Only scan on first install,
        // never on the warm ext4 mount path. Linux block devices report st_size == 0.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            using var stream = new FileStream(devicePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = stream.Read(buffer);
                if (read == 0) return total >= 8192 && (expectedBytes is null || total == expectedBytes);
                if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) return false;
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string? ResolveTool(string? explicitPath, string[] candidates)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void WriteInstallManifest(
        string mountPoint,
        string diskPath,
        string espPath,
        string dataPath,
        GptPartitionLayout layout)
    {
        string configDir = Path.Combine(mountPoint, "config");
        Directory.CreateDirectory(configDir);
        string manifestPath = Path.Combine(configDir, "install-manifest.json");
        string json = "{\n" +
                      "  \"schemaVersion\": 1,\n" +
                      $"  \"installedAtUtc\": \"{DateTimeOffset.UtcNow:O}\",\n" +
                      $"  \"diskPath\": \"{EscapeJson(diskPath)}\",\n" +
                      $"  \"diskGuid\": \"{layout.DiskGuid:D}\",\n" +
                      $"  \"espPartition\": \"{EscapeJson(espPath)}\",\n" +
                      $"  \"espGuid\": \"{layout.EspPartition.UniqueGuid:D}\",\n" +
                      $"  \"dataPartition\": \"{EscapeJson(dataPath)}\",\n" +
                      $"  \"dataGuid\": \"{layout.DataPartition.UniqueGuid:D}\",\n" +
                      "  \"dataFileSystem\": \"ext4\"\n" +
                      "}\n";
        File.WriteAllText(manifestPath, json, Encoding.UTF8);
    }

    private static string EscapeJson(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static int CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            return CopyDirectoryRecursiveCore(sourceDir, destinationDir, buffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int CopyDirectoryRecursiveCore(string sourceDir, string destinationDir, byte[] buffer)
    {
        Directory.CreateDirectory(destinationDir);
        int copied = 0;

        foreach (string entry in Directory.EnumerateFileSystemEntries(sourceDir))
        {
            string name = Path.GetFileName(entry);
            if (string.Equals(name, "lost+found", StringComparison.Ordinal))
            {
                continue;
            }

            string destEntry = Path.Combine(destinationDir, name);
            var attrs = File.GetAttributes(entry);
            bool isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;
            bool isDirectory = (attrs & FileAttributes.Directory) != 0;

            if (isReparsePoint)
            {
                string? linkTarget = isDirectory
                    ? new DirectoryInfo(entry).LinkTarget
                    : new FileInfo(entry).LinkTarget;
                if (linkTarget is not null)
                {
                    if (File.Exists(destEntry))
                    {
                        File.Delete(destEntry);
                    }
                    else if (Directory.Exists(destEntry))
                    {
                        Directory.Delete(destEntry, recursive: false);
                    }

                    if (isDirectory)
                    {
                        Directory.CreateSymbolicLink(destEntry, linkTarget);
                    }
                    else
                    {
                        File.CreateSymbolicLink(destEntry, linkTarget);
                    }

                    copied++;
                    continue;
                }
            }

            if (isDirectory)
            {
                copied += CopyDirectoryRecursiveCore(entry, destEntry, buffer);
                continue;
            }

            using (var src = File.OpenRead(entry))
            using (var dst = File.Create(destEntry))
            {
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    dst.Write(buffer, 0, read);
                }
            }

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(destEntry, File.GetUnixFileMode(entry));
                }
                catch
                {
                    // Best-effort mode preservation.
                }
            }

            copied++;
        }

        return copied;
    }

    /// <summary>
    /// Synchronizes immutable <c>XenoAtom.Melody.App</c> shared framework versions bidirectionally between
    /// the booted runtime (<paramref name="runtimeSharedRoot"/>) and persistent storage
    /// (<paramref name="persistentSharedRoot"/>) without overwriting existing immutable version directories:
    /// <list type="bullet">
    /// <item><description>Copies newly booted framework versions into persistent storage so future rollbacks retain them.</description></item>
    /// <item><description>Exposes previously persisted framework versions under <paramref name="runtimeSharedRoot"/> (via symlink or copy) so rolled-back generations run against their exact original framework closure.</description></item>
    /// </list>
    /// </summary>
    public static int SyncPersistentSharedFrameworks(
        string persistentSharedRoot = MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot,
        string runtimeSharedRoot = MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot,
        string frameworkName = MelodySharedFrameworkInfo.DefaultFrameworkName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(persistentSharedRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeSharedRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(frameworkName);

        string runtimeFwRoot = Path.Combine(runtimeSharedRoot, frameworkName);
        string persistentFwRoot = Path.Combine(persistentSharedRoot, frameworkName);
        int synced = 0;

        // 1. Persist any newly booted immutable framework version onto /melody/shared/XenoAtom.Melody.App/<ver>/
        if (Directory.Exists(runtimeFwRoot))
        {
            Directory.CreateDirectory(persistentFwRoot);
            foreach (string runtimeVerDir in Directory.EnumerateDirectories(runtimeFwRoot))
            {
                string versionName = Path.GetFileName(runtimeVerDir);
                string persistentVerDir = Path.Combine(persistentFwRoot, versionName);
                if (!Directory.Exists(persistentVerDir))
                {
                    string tempCopy = persistentVerDir + ".tmp." + Guid.NewGuid().ToString("N")[..8];
                    try
                    {
                        synced += CopyDirectoryRecursive(runtimeVerDir, tempCopy);
                        Directory.Move(tempCopy, persistentVerDir);
                    }
                    catch
                    {
                        if (Directory.Exists(tempCopy))
                        {
                            try { Directory.Delete(tempCopy, recursive: true); } catch { }
                        }

                        throw;
                    }
                }
            }
        }

        // 2. Expose previously persisted framework versions into /usr/dotnet/shared/XenoAtom.Melody.App/<ver>
        //    so any rolled-back generation resolves its exact original immutable framework version via hostfxr.
        if (Directory.Exists(persistentFwRoot))
        {
            Directory.CreateDirectory(runtimeFwRoot);
            foreach (string persistentVerDir in Directory.EnumerateDirectories(persistentFwRoot))
            {
                string versionName = Path.GetFileName(persistentVerDir);
                if (versionName.Contains(".tmp.", StringComparison.Ordinal))
                {
                    continue;
                }

                string runtimeVerDir = Path.Combine(runtimeFwRoot, versionName);
                if (!Directory.Exists(runtimeVerDir) && !File.Exists(runtimeVerDir))
                {
                    try
                    {
                        Directory.CreateSymbolicLink(runtimeVerDir, persistentVerDir);
                        synced++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        synced += CopyDirectoryRecursive(persistentVerDir, runtimeVerDir);
                    }
                }
            }
        }

        return synced;
    }
}

/// <summary>
/// Live Linux implementation of <see cref="IInstallerCommandRunner"/> that invokes pinned native tools
/// (<c>/sbin/mkfs.fat</c>, <c>/sbin/mke2fs</c>) directly via <see cref="LinuxSpawn.Spawn"/> with zero <c>/bin/sh</c>.
/// </summary>
public sealed class LinuxInstallerCommandRunner : IInstallerCommandRunner
{
    /// <inheritdoc />
    public async Task<(int ExitCode, string Output)> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);

        var pipeRes = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking);
        if (!pipeRes.TryGetValue(out var pipe))
        {
            throw new IOException($"Failed to create installer output pipe: {pipeRes.Error}");
        }

        using OwnedFd readEnd = pipe.ReadEnd;
        OwnedFd? writeEnd = pipe.WriteEnd;
        OwnedFd? devNull = null;
        var nullOpen = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec));
        if (nullOpen.TryGetValue(out OwnedFd? openedNull))
        {
            devNull = openedNull;
        }

        SpawnResult? spawnResult = null;
        try
        {
            var mappings = new List<FdMapping>(3);
            using (FdLease writeLease = writeEnd.Borrow())
            {
                if (devNull is not null)
                {
                    using FdLease nullLease = devNull.Borrow();
                    mappings.Add(new FdMapping(nullLease.Fd, 0, KeepCloExec: false));
                    mappings.Add(new FdMapping(writeLease.Fd, 1, KeepCloExec: false));
                    mappings.Add(new FdMapping(writeLease.Fd, 2, KeepCloExec: false));
                    spawnResult = SpawnDirect(executablePath, arguments, mappings);
                }
                else
                {
                    mappings.Add(new FdMapping(writeLease.Fd, 1, KeepCloExec: false));
                    mappings.Add(new FdMapping(writeLease.Fd, 2, KeepCloExec: false));
                    spawnResult = SpawnDirect(executablePath, arguments, mappings);
                }
            }

            // Close parent's write end so read reaches EOF when the child exits.
            writeEnd.Dispose();
            writeEnd = null;

            if (!spawnResult.IsSuccess || spawnResult.PidFd is null)
            {
                return (-1, $"Failed to spawn '{executablePath}' at {spawnResult.FailedStage}: {spawnResult.Error}");
            }

            var output = new StringBuilder();
            byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                while (true)
                {
                    using (FdLease readLease = readEnd.Borrow())
                    {
                        DrainPipe(readLease.Fd, buf, output);
                    }

                    LinuxResult<SigInfo> waitRes;
                    using (FdLease pidLease = spawnResult.PidFd.Borrow())
                    {
                        waitRes = PidFd.WaitId(pidLease.Fd, WaitIdOptions.Exited | WaitIdOptions.NoHang);
                    }

                    if (waitRes.IsSuccess && waitRes.Value.Pid > 0)
                    {
                        using (FdLease readLease = readEnd.Borrow())
                        {
                            DrainPipe(readLease.Fd, buf, output);
                        }

                        int exitCode = waitRes.Value.ChildCode == ChildWaitCode.Exited ? waitRes.Value.Status : 128 + waitRes.Value.Status;
                        return (exitCode, output.ToString().Trim());
                    }

                    if (waitRes.IsError && waitRes.Error != LinuxError.Interrupted)
                    {
                        return (-1, $"waitid(P_PIDFD) failed for '{executablePath}': {waitRes.Error}");
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        using (FdLease pidLease = spawnResult.PidFd.Borrow())
                        {
                            _ = PidFd.SendSignal(pidLease.Fd, 9);
                            _ = PidFd.WaitId(pidLease.Fd, WaitIdOptions.Exited);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        finally
        {
            writeEnd?.Dispose();
            devNull?.Dispose();
            spawnResult?.Dispose();
        }
    }

    private static SpawnResult SpawnDirect(string executablePath, IReadOnlyList<string> arguments, List<FdMapping> mappings)
    {
        var opts = new SpawnOptions
        {
            ExecutablePath = executablePath,
            Arguments = arguments.ToArray(),
            Environment = ["PATH=/sbin:/usr/sbin:/bin:/usr/bin"],
            Flags = SpawnFlags.CloseOtherFds | SpawnFlags.SetNoNewPrivs | SpawnFlags.ResetSignals,
            FdMappings = mappings.ToArray(),
        };
        return LinuxSpawn.Spawn(opts);
    }

    private static void DrainPipe(BorrowedFd readFd, byte[] buf, StringBuilder output)
    {
        for (int batch = 0; batch < 16; batch++)
        {
            var r = LinuxIO.Read(readFd, buf);
            if (r.IsSuccess && r.Value > 0)
            {
                if (output.Length < 64 * 1024)
                {
                    string chunk = Encoding.UTF8.GetString(buf, 0, r.Value);
                    int take = Math.Min(chunk.Length, (64 * 1024) - output.Length);
                    output.Append(chunk.AsSpan(0, take));
                }
            }
            else
            {
                break;
            }
        }
    }
}

/// <summary>
/// Live Linux implementation of <see cref="IInstallerStoragePlatform"/> backed by <see cref="LinuxBlockDevice"/>
/// and <see cref="EarlySystemInit"/>.
/// </summary>
public sealed class LinuxInstallerStoragePlatform : IInstallerStoragePlatform
{
    private readonly Action<string> _ensureFsModule;
    private readonly Func<int> _pollHotplug;

    /// <summary>
    /// Initializes a new <see cref="LinuxInstallerStoragePlatform"/>.
    /// </summary>
    public LinuxInstallerStoragePlatform(Action<string> ensureFsModule, Func<int> pollHotplug)
    {
        ArgumentNullException.ThrowIfNull(ensureFsModule);
        ArgumentNullException.ThrowIfNull(pollHotplug);
        _ensureFsModule = ensureFsModule;
        _pollHotplug = pollHotplug;
    }

    /// <inheritdoc />
    public long GetDiskSizeBytes(string diskPath)
    {
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(diskPath), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec));
        if (openRes.TryGetValue(out OwnedFd? fd))
        {
            using (fd)
            using (FdLease lease = fd.Borrow())
            {
                // The GPT reader/writer currently addresses 512-byte logical sectors only.
                if (LinuxBlockDevice.GetLogicalSectorSize(lease.Fd).TryGetValue(out int bytes) &&
                    bytes != GptDiskFormatter.SectorSize)
                    return 0;
                var sizeRes = LinuxBlockDevice.GetSizeBytes(lease.Fd);
                if (sizeRes.TryGetValue(out ulong sizeBytes))
                {
                    return (long)sizeBytes;
                }
            }
        }

        return new FileInfo(diskPath).Length;
    }

    /// <inheritdoc />
    public void ReReadPartitions(string diskPath)
    {
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(diskPath), OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec));
        if (openRes.TryGetValue(out OwnedFd? fd))
        {
            using (fd)
            using (FdLease lease = fd.Borrow())
            {
                _ = LinuxBlockDevice.FlushBuffers(lease.Fd);
                _ = LinuxBlockDevice.ReReadPartitionTable(lease.Fd);
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> WaitForPartitionNodesAsync(IReadOnlyList<string> partitionPaths, TimeSpan timeout, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            _ = _pollHotplug();
            if (partitionPaths.All(File.Exists))
            {
                return true;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return partitionPaths.All(File.Exists);
    }

    /// <inheritdoc />
    public bool MountExt4(string devicePath, string mountPoint, out string? error)
    {
        _ensureFsModule("ext4");
        MountStepResult res = EarlySystemInit.MountBlockDevice(devicePath, mountPoint, fsType: "ext4");
        error = res.Succeeded ? null : res.Error.ToString();
        return res.Succeeded;
    }

    /// <inheritdoc />
    public void DetachMount(string mountPoint) =>
        LinuxFs.Umount2(Encoding.UTF8.GetBytes(mountPoint), UmountFlags.Detach).ThrowIfError($"detach {mountPoint}");

    /// <inheritdoc />
    public void SyncMount(string mountPoint)
    {
        if (!Directory.Exists(mountPoint))
        {
            return;
        }

        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(mountPoint), in how);
        if (openRes.TryGetValue(out OwnedFd? dirFd))
        {
            using (dirFd)
            using (FdLease lease = dirFd.Borrow())
            {
                _ = LinuxFs.SyncFs(lease.Fd);
            }
        }
    }
}
