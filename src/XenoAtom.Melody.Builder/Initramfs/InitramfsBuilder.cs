// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Initramfs;

/// <summary>
/// Compression algorithm applied to a Linux initramfs CPIO archive.
/// </summary>
public enum InitramfsCompression
{
    /// <summary>Uncompressed <c>initramfs.cpio</c>.</summary>
    None = 0,

    /// <summary>Gzip-compressed <c>initramfs.cpio.gz</c>.</summary>
    Gzip = 1,

    /// <summary>Zstandard-compressed <c>initramfs.cpio.zst</c> (requires <c>CONFIG_RD_ZSTD=y</c>, ~4–5× faster kernel unpack than gzip).</summary>
    Zstd = 2,
}

/// <summary>
/// Options controlling deterministic initramfs assembly.
/// </summary>
public sealed class InitramfsBuildOptions
{
    /// <summary>
    /// Default normalized modification timestamp used for deterministic CPIO output.
    /// </summary>
    public static readonly DateTimeOffset DefaultTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Gets or sets the normalized UTC modification timestamp applied to all entries before packing.
    /// </summary>
    public DateTimeOffset NormalizedTimestamp { get; set; } = DefaultTimestamp;

    /// <summary>
    /// Gets or sets whether all entries are normalized to <c>uid=0, gid=0</c>. Defaults to <see langword="true"/>.
    /// </summary>
    public bool NormalizeOwnershipToRoot { get; set; } = true;

    /// <summary>
    /// Gets or sets the kernel release string used when placing modules under <c>/lib/modules/&lt;release&gt;/</c>.
    /// </summary>
    public string? KernelRelease { get; set; }

    /// <summary>
    /// Gets or sets the compression algorithm for the output initramfs archive (defaults to <see cref="InitramfsCompression.None"/>).
    /// Setting <see cref="CompressGzip"/> to <see langword="true"/> selects <see cref="InitramfsCompression.Gzip"/>.
    /// </summary>
    public InitramfsCompression Compression { get; set; } = InitramfsCompression.None;

    /// <summary>
    /// Gets or sets whether to emit gzip-compressed output (<c>initramfs.cpio.gz</c>) instead of raw <c>initramfs.cpio</c>.
    /// </summary>
    public bool CompressGzip
    {
        get => Compression == InitramfsCompression.Gzip;
        set => Compression = value ? InitramfsCompression.Gzip : (Compression == InitramfsCompression.Gzip ? InitramfsCompression.None : Compression);
    }
}

/// <summary>
/// Assembles deterministic Linux newc CPIO initramfs archives using <see cref="UnixInMemoryFileSystem"/>
/// and <see cref="CpioWriter"/>.
/// </summary>
public sealed class InitramfsBuilder
{
    private static readonly UnixFileMode Mode0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static readonly UnixFileMode Mode0644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead |
        UnixFileMode.OtherRead;

    private static readonly UnixFileMode Mode0600 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly UnixFileMode Mode0666 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    private static readonly UnixFileMode Mode0777 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static readonly string[] BaseDirectories =
    [
        "/dev",
        "/dev/pts",
        "/dev/shm",
        "/proc",
        "/sys",
        "/run",
        "/tmp",
        "/etc",
        "/etc/melody",
        "/lib",
        "/lib/modules",
        "/lib/firmware",
        "/usr",
        "/usr/lib",
        "/mnt",
        "/melody",
        "/melody/apps",
    ];

    private const string DefaultEtcPasswd =
        "root:x:0:0:root:/root:/sbin/nologin\n" +
        "nobody:x:65534:65534:nobody:/nonexistent:/sbin/nologin\n";

    private const string DefaultEtcGroup =
        "root:x:0:\n" +
        "tty:x:5:\n" +
        "disk:x:6:\n" +
        "kmem:x:9:\n" +
        "audio:x:18:\n" +
        "video:x:27:\n" +
        "input:x:97:\n" +
        "render:x:98:\n" +
        "kvm:x:99:\n" +
        "plugdev:x:100:\n" +
        "nobody:x:65534:\n";

    /// <summary>
    /// Initializes a new <see cref="InitramfsBuilder"/> with an empty in-memory Unix filesystem
    /// populated with the required base directory skeleton and early device nodes (<c>/dev/console</c>, <c>/dev/null</c>).
    /// </summary>
    public InitramfsBuilder()
        : this(new UnixInMemoryFileSystem(), initializeSkeleton: true)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="InitramfsBuilder"/> wrapping an existing <see cref="UnixInMemoryFileSystem"/>.
    /// </summary>
    /// <param name="fileSystem">The backing Unix in-memory filesystem.</param>
    /// <param name="initializeSkeleton">When <see langword="true"/>, ensures standard mountpoints and <c>/dev/console</c> + <c>/dev/null</c> exist.</param>
    public InitramfsBuilder(UnixInMemoryFileSystem fileSystem, bool initializeSkeleton = true)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        FileSystem = fileSystem;

        if (initializeSkeleton)
        {
            InitializeBaseSkeleton();
        }
    }

    /// <summary>
    /// Gets the underlying <see cref="UnixInMemoryFileSystem"/>.
    /// </summary>
    public UnixInMemoryFileSystem FileSystem { get; }

    /// <summary>
    /// Ensures standard early-boot directories and <c>/dev/console</c> (char 5:1) + <c>/dev/null</c> (char 1:3) exist.
    /// </summary>
    public void InitializeBaseSkeleton()
    {
        FileSystem.RootDirectory.Mode = Mode0755;

        foreach (var dirPath in BaseDirectories)
        {
            if (FileSystem.TryGetEntry(dirPath, out var existing))
            {
                if (existing is not UnixDirectory)
                    throw new InvalidDataException($"Initramfs mountpoint '{dirPath}' must be a directory.");
            }
            else
            {
                var dir = FileSystem.CreateDirectory(dirPath, createIntermediateDirectories: true);
                dir.Mode = dirPath is "/tmp" or "/dev/shm" ? Mode0777 | UnixFileMode.StickyBit : Mode0755;
            }
        }

        EnsureCharDevice("/dev/console", new DeviceId(5, 1), Mode0600);
        EnsureCharDevice("/dev/null", new DeviceId(1, 3), Mode0666);
        EnsureCharDevice("/dev/zero", new DeviceId(1, 5), Mode0666);
        EnsureCharDevice("/dev/full", new DeviceId(1, 7), Mode0666);
        EnsureCharDevice("/dev/random", new DeviceId(1, 8), Mode0666);
        EnsureCharDevice("/dev/urandom", new DeviceId(1, 9), Mode0666);
        EnsureCharDevice("/dev/tty", new DeviceId(5, 0), Mode0666);
        EnsureCharDevice("/dev/ptmx", new DeviceId(5, 2), Mode0666);

        if (!FileSystem.TryGetEntry("/etc/passwd", out _))
        {
            AddOrReplaceFile("/etc/passwd", Encoding.UTF8.GetBytes(DefaultEtcPasswd), Mode0644);
        }

        if (!FileSystem.TryGetEntry("/etc/group", out _))
        {
            AddOrReplaceFile("/etc/group", Encoding.UTF8.GetBytes(DefaultEtcGroup), Mode0644);
        }
    }

    private void EnsureCharDevice(string path, DeviceId deviceId, UnixFileMode mode)
    {
        if (!FileSystem.TryGetEntry(path, out _))
        {
            var dev = FileSystem.CreateDevice(path, UnixFileKind.CharacterSpecialDevice, deviceId, createIntermediateDirectories: true);
            dev.Mode = mode;
        }
        else if (FileSystem.GetEntry(path) is not UnixDeviceFile existing ||
                 existing.FileKind != UnixFileKind.CharacterSpecialDevice ||
                 existing.Device != deviceId)
        {
            throw new InvalidDataException($"{path} must be character device {deviceId.Major}:{deviceId.Minor}.");
        }
    }

    /// <summary>
    /// Installs the Stage 1 <c>/init</c> executable with mode <c>0755</c>.
    /// </summary>
    /// <param name="initBinaryBytes">Raw ELF executable bytes for <c>/init</c>.</param>
    public void SetInitBinary(byte[] initBinaryBytes)
    {
        ArgumentNullException.ThrowIfNull(initBinaryBytes);
        AddOrReplaceFile("/init", initBinaryBytes, Mode0755);
    }

    /// <summary>
    /// Installs the freestanding native shim (<c>libxenoatom_linux.so</c>) into <c>/lib/libxenoatom_linux.so</c>
    /// along with its versioned SONAME symlink if specified.
    /// </summary>
    /// <param name="shimBytes">Raw ELF shared object bytes.</param>
    /// <param name="soname">Optional SONAME symlink name (defaults to <c>libxenoatom_linux.so.1</c>).</param>
    public void SetNativeShim(byte[] shimBytes, string? soname = "libxenoatom_linux.so.1")
    {
        ArgumentNullException.ThrowIfNull(shimBytes);
        if (soname is not null && (string.IsNullOrWhiteSpace(soname) ||
            soname.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0 || soname is "." or ".."))
            throw new ArgumentException("SONAME must be a single filename.", nameof(soname));
        AddOrReplaceFile("/lib/libxenoatom_linux.so", shimBytes, Mode0755);

        if (!string.IsNullOrWhiteSpace(soname) && !string.Equals(soname, "libxenoatom_linux.so", StringComparison.Ordinal))
        {
            var linkPath = "/lib/" + soname;
            if (FileSystem.TryGetEntry(linkPath, out var existing))
            {
                existing.Delete();
            }

            var link = FileSystem.CreateSymbolicLink(linkPath, "libxenoatom_linux.so", createIntermediateDirectories: true);
            link.Mode = Mode0777;
        }
    }

    /// <summary>
    /// Installs a productized <see cref="KernelModulePackageSet"/> (compressed <c>.ko.*</c> modules preserved verbatim
    /// plus filtered <c>modules.dep</c>, <c>modules.alias</c>, <c>modules.softdep</c>, <c>modules.builtin</c>, and
    /// <c>modules.order</c>) under <c>/lib/modules/&lt;kernelRelease&gt;/</c> for plug-and-play <c>MODALIAS</c> loading.
    /// </summary>
    public void AddKernelModulePackage(KernelModulePackageSet packageSet)
    {
        ArgumentNullException.ThrowIfNull(packageSet);
        var kernelRelease = packageSet.KernelRelease;
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelRelease);
        if (kernelRelease.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0 || kernelRelease is "." or "..")
            throw new ArgumentException("Kernel release must be a single path component.", nameof(packageSet));

        var baseDir = $"/lib/modules/{kernelRelease.Trim('/')}";

        foreach (var module in packageSet.Modules)
        {
            KernelModulePlanner.ValidateModulePath(module.RelativePath);
            var targetPath = $"{baseDir}/{module.RelativePath.TrimStart('/')}";
            AddOrReplaceFile(targetPath, module.Data, Mode0644);
        }

        AddOrReplaceFile($"{baseDir}/modules.dep", Encoding.UTF8.GetBytes(packageSet.ModulesDepContent), Mode0644);
        AddOrReplaceFile($"{baseDir}/modules.alias", Encoding.UTF8.GetBytes(packageSet.ModulesAliasContent), Mode0644);
        AddOrReplaceFile($"{baseDir}/modules.softdep", Encoding.UTF8.GetBytes(packageSet.ModulesSoftDepContent), Mode0644);
        AddOrReplaceFile($"{baseDir}/modules.builtin", Encoding.UTF8.GetBytes(packageSet.ModulesBuiltinContent), Mode0644);
        AddOrReplaceFile($"{baseDir}/modules.order", Encoding.UTF8.GetBytes(packageSet.ModulesOrderContent), Mode0644);

        var loadList = new StringBuilder();
        loadList.Append("# Explicit Stage 1 early boot modules (hardware drivers are autoloaded via MODALIAS)\n");
        foreach (var relPath in packageSet.EarlyBootModuleRelativePaths)
        {
            KernelModulePlanner.ValidateModulePath(relPath);
            loadList.Append(baseDir).Append('/').Append(relPath.TrimStart('/')).Append('\n');
        }

        AddOrReplaceFile("/etc/melody/boot-modules.list", Encoding.UTF8.GetBytes(loadList.ToString()), Mode0644);
    }

    /// <summary>
    /// Installs host-decompressed kernel modules under <c>/lib/modules/&lt;kernelRelease&gt;/</c>
    /// and writes their topological load order to <c>/etc/melody/boot-modules.list</c>.
    /// </summary>
    /// <param name="kernelRelease">Kernel release string (e.g. <c>6.12.21-0-lts</c>).</param>
    /// <param name="modules">Ordered list of prepared uncompressed <c>.ko</c> modules.</param>
    public void AddBootModules(string kernelRelease, IReadOnlyList<PreparedKernelModule> modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelRelease);
        ArgumentNullException.ThrowIfNull(modules);
        if (kernelRelease.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0 || kernelRelease is "." or "..")
            throw new ArgumentException("Kernel release must be a single path component.", nameof(kernelRelease));

        var loadList = new StringBuilder();
        var baseDir = $"/lib/modules/{kernelRelease.Trim('/')}";

        foreach (var module in modules)
        {
            KernelModulePlanner.ValidateModulePath(module.UncompressedRelativePath);
            if (!module.UncompressedRelativePath.EndsWith(".ko", StringComparison.Ordinal))
                throw new InvalidDataException("Boot modules must already be decompressed.");
            var targetPath = $"{baseDir}/{module.UncompressedRelativePath.TrimStart('/')}";
            AddOrReplaceFile(targetPath, module.Data, Mode0644);
            loadList.Append(targetPath).Append('\n');
        }

        AddOrReplaceFile("/etc/melody/boot-modules.list", Encoding.UTF8.GetBytes(loadList.ToString()), Mode0644);
    }

    /// <summary>
    /// Adds or replaces a regular file at <paramref name="unixPath"/> with explicit Unix permissions.
    /// </summary>
    /// <param name="unixPath">Absolute Unix path inside initramfs.</param>
    /// <param name="content">File bytes.</param>
    /// <param name="mode">Unix permission bits.</param>
    public void AddOrReplaceFile(string unixPath, byte[] content, UnixFileMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unixPath);
        ArgumentNullException.ThrowIfNull(content);
        if (!unixPath.StartsWith('/') || ApkExtractor.ValidateAndNormalizeEntryPath(unixPath[1..]) != unixPath)
            throw new ArgumentException("Expected a normalized absolute Unix file path.", nameof(unixPath));
        var parent = unixPath[..Math.Max(1, unixPath.LastIndexOf('/'))];
        while (parent != "/")
        {
            if (FileSystem.TryGetEntry(parent, out var ancestor) && ancestor is not UnixDirectory)
                throw new InvalidDataException($"File path traverses a non-directory: '{parent}'.");
            parent = parent[..Math.Max(1, parent.LastIndexOf('/'))];
        }

        if (FileSystem.TryGetEntry(unixPath, out var existing))
        {
            if (existing is UnixDirectory) throw new InvalidDataException($"Cannot replace directory '{unixPath}' with a file.");
            existing.Delete();
        }

        var file = FileSystem.CreateFile(unixPath, new UnixFileContent(content), createIntermediateDirectories: true);
        file.Mode = mode;
    }

    /// <summary>
    /// Normalizes timestamps and ownership across the entire filesystem for deterministic builds,
    /// then writes the newc CPIO archive (optionally gzip-compressed) to <paramref name="outputStream"/>.
    /// </summary>
    /// <param name="outputStream">Destination stream.</param>
    /// <param name="options">Optional build and compression options.</param>
    public void WriteTo(Stream outputStream, InitramfsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        options ??= new InitramfsBuildOptions();
        if (options.NormalizedTimestamp.ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "newc timestamps must fit an unsigned 32-bit Unix timestamp.");

        NormalizeTree(FileSystem.RootDirectory, options);

        switch (options.Compression)
        {
            case InitramfsCompression.Gzip:
            {
                using var gzip = new GZipStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
                WriteArchive(gzip);
                break;
            }
            case InitramfsCompression.Zstd:
            {
                using var zstd = new ZstandardStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
                WriteArchive(zstd);
                break;
            }
            default:
                WriteArchive(outputStream);
                break;
        }
    }

    /// <summary>
    /// Builds the deterministic initramfs archive and writes it atomically to <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="outputPath">Destination file path.</param>
    /// <param name="options">Optional build and compression options.</param>
    public void WriteToFile(string outputPath, InitramfsBuildOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var fullPath = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = fullPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                WriteTo(fs, options);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            throw;
        }
    }

    private static void NormalizeTree(UnixDirectory root, InitramfsBuildOptions options)
    {
        var stack = new Stack<UnixFileSystemEntry>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var entry = stack.Pop();
            entry.LastModifiedTime = options.NormalizedTimestamp;
            if (options.NormalizeOwnershipToRoot)
            {
                entry.Uid = 0;
                entry.Gid = 0;
            }

            if (entry is UnixDirectory dir)
            {
                foreach (var child in dir.Entries)
                {
                    stack.Push(child);
                }
            }
        }
    }

    private void WriteArchive(Stream output)
    {
        using var modeStream = new CpioModePreservingStream(output);
        using var writer = new CpioWriter(modeStream, leaveOpen: true);
        var entries = new List<UnixFileSystemEntry>();
        void Collect(UnixFileSystemEntry entry)
        {
            entries.Add(entry);
            if (entry is UnixDirectory directory)
                foreach (var child in directory.Entries.OrderBy(e => e.Name, StringComparer.Ordinal)) Collect(child);
        }
        Collect(FileSystem.RootDirectory);
        var inodes = new Dictionary<UnixInode, uint>();
        var remainingLinks = entries.OfType<UnixFile>().GroupBy(e => e.Inode).ToDictionary(g => g.Key, g => g.Count());
        using var scratchContent = new MemoryStream();
        foreach (var entry in entries)
        {
            if (!inodes.TryGetValue(entry.Inode, out var inode))
            {
                inode = (uint)inodes.Count + 1;
                inodes.Add(entry.Inode, inode);
            }
            Stream? dataStream = null;
            MemoryStream? directByteStream = null;
            uint dataLength = 0;
            if (entry is UnixFile file)
            {
                if (--remainingLinks[entry.Inode] == 0)
                {
                    if (file.Content.Data is byte[] rawBytes)
                    {
                        directByteStream = new MemoryStream(rawBytes, writable: false);
                        dataStream = directByteStream;
                        dataLength = checked((uint)rawBytes.Length);
                    }
                    else
                    {
                        scratchContent.SetLength(0);
                        file.Content.CopyTo(scratchContent);
                        scratchContent.Position = 0;
                        dataStream = scratchContent;
                        dataLength = checked((uint)scratchContent.Length);
                    }
                }
                else
                {
                    scratchContent.SetLength(0);
                    dataStream = scratchContent;
                }
            }
            try
            {
                var cpioEntry = new CpioEntry
                {
                    Name = entry == FileSystem.RootDirectory ? "." : entry.FullPath[1..],
                    InodeNumber = inode,
                    FileType = entry.FileKind switch
                    {
                        UnixFileKind.Directory => CpioFileType.Directory,
                        UnixFileKind.RegularFile => CpioFileType.RegularFile,
                        UnixFileKind.SymbolicLink => CpioFileType.SymbolicLink,
                        UnixFileKind.BlockSpecialDevice => CpioFileType.BlockSpecialDevice,
                        UnixFileKind.CharacterSpecialDevice => CpioFileType.CharacterSpecialDevice,
                        _ => throw new InvalidDataException($"Unsupported initramfs entry '{entry.FullPath}'."),
                    },
                    Mode = entry.Mode,
                    Uid = entry.Uid,
                    Gid = entry.Gid,
                    ModificationTime = entry.LastModifiedTime,
                    Dev = default,
                    Device = entry is UnixDeviceFile device ? device.Device : default,
                    HardLinkCount = entry.HardLinkCount,
                    Length = dataLength,
                    DataStream = dataStream,
                    LinkName = entry is UnixSymbolicLink link ? link.Target : null,
                };
                modeStream.NextMode = (uint)cpioEntry.FileType | ((uint)cpioEntry.Mode & 0xFFF);
                writer.AddEntry(cpioEntry);
            }
            finally
            {
                directByteStream?.Dispose();
            }
        }
    }
}
