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
using XenoAtom.Melody.Runtime;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Cpio;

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

    /// <summary>
    /// Gets or sets the updates for the processors of real machines: archives like <c>intel-ucode.img</c>, which are not compressed. The
    /// kernel reads them before it can decompress anything, so they come first in the file. By default there are none.
    /// </summary>
    public IReadOnlyList<byte[]> ProcessorUpdates { get; set; } = [];
}

/// <summary>
/// Assembles deterministic Linux newc CPIO initramfs archives using <see cref="UnixInMemoryFileSystem"/>
/// and <see cref="CpioWriter"/>.
/// </summary>
public sealed class InitramfsBuilder
{
    internal static readonly UnixFileMode Mode0755 =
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
        "/mnt/os",
        "/melody",
    ];

    // The image is read-only, and melody.network learns the name servers from the network.
    private const string ResolverPath = "/etc/resolv.conf";

    // The name also has to work without a network and without a name server.
    private const string DefaultEtcHosts =
        "127.0.0.1 localhost\n" +
        "::1 localhost\n";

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
    /// Ensures standard early-boot directories and <c>/dev/console</c> (char 5:1), <c>/dev/kmsg</c> (char 1:11) + <c>/dev/null</c> (char 1:3) exist.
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
        EnsureCharDevice("/dev/kmsg", new DeviceId(1, 11), Mode0600);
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

        if (!FileSystem.TryGetEntry("/etc/hosts", out _))
        {
            AddOrReplaceFile("/etc/hosts", Encoding.UTF8.GetBytes(DefaultEtcHosts), Mode0644);
        }

        if (!FileSystem.TryGetEntry(ResolverPath, out _))
        {
            FileSystem.CreateSymbolicLink(ResolverPath, $"{ServiceNetwork.DirectoryPath}/resolv.conf", createIntermediateDirectories: true).Mode = Mode0777;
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
    /// Installs the freestanding native shim (<c>libxenoatom_melody_linux.so</c>) into <c>/lib/libxenoatom_melody_linux.so</c>
    /// along with its versioned SONAME symlink if specified.
    /// </summary>
    /// <param name="shimBytes">Raw ELF shared object bytes.</param>
    /// <param name="soname">Optional SONAME symlink name (defaults to <c>libxenoatom_melody_linux.so.1</c>).</param>
    public void SetNativeShim(byte[] shimBytes, string? soname = "libxenoatom_melody_linux.so.1")
    {
        ArgumentNullException.ThrowIfNull(shimBytes);
        if (soname is not null && (string.IsNullOrWhiteSpace(soname) ||
            soname.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0 || soname is "." or ".."))
            throw new ArgumentException("SONAME must be a single filename.", nameof(soname));
        AddOrReplaceFile("/lib/libxenoatom_melody_linux.so", shimBytes, Mode0755);

        if (!string.IsNullOrWhiteSpace(soname) && !string.Equals(soname, "libxenoatom_melody_linux.so", StringComparison.Ordinal))
        {
            var linkPath = "/lib/" + soname;
            if (FileSystem.TryGetEntry(linkPath, out var existing))
            {
                existing.Delete();
            }

            var link = FileSystem.CreateSymbolicLink(linkPath, "libxenoatom_melody_linux.so", createIntermediateDirectories: true);
            link.Mode = Mode0777;
        }
    }

    /// <summary>
    /// Installs a productized <see cref="KernelModulePackageSet"/> (compressed <c>.ko.*</c> modules preserved verbatim
    /// plus filtered <c>modules.dep</c>, <c>modules.alias</c>, <c>modules.softdep</c>, <c>modules.builtin</c>, and
    /// <c>modules.order</c>) under <c>/lib/modules/&lt;kernelRelease&gt;/</c> for plug-and-play <c>MODALIAS</c> loading.
    /// </summary>
    public void AddKernelModulePackage(KernelModulePackageSet packageSet) =>
        AddKernelModulePackage(packageSet, writeBootModulesList: true);

    /// <summary>
    /// Installs a productized <see cref="KernelModulePackageSet"/> under <c>/lib/modules/&lt;kernelRelease&gt;/</c>,
    /// optionally writing <c>/etc/melody/boot-modules.list</c> (set <paramref name="writeBootModulesList"/> to
    /// <see langword="false"/> when packing post-firmware modules into an EROFS OS image).
    /// </summary>
    public void AddKernelModulePackage(KernelModulePackageSet packageSet, bool writeBootModulesList)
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

        if (writeBootModulesList)
        {
            var loadList = new StringBuilder();
            loadList.Append("# Explicit Stage 1 early boot modules (hardware drivers are autoloaded via MODALIAS)\n");
            foreach (var relPath in packageSet.EarlyBootModuleRelativePaths)
            {
                KernelModulePlanner.ValidateModulePath(relPath);
                loadList.Append(baseDir).Append('/').Append(relPath.TrimStart('/')).Append('\n');
            }

            AddOrReplaceFile("/etc/melody/boot-modules.list", Encoding.UTF8.GetBytes(loadList.ToString()), Mode0644);
        }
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
    /// then writes the newc CPIO archive (optionally compressed) to <paramref name="outputStream"/>, after
    /// <see cref="InitramfsBuildOptions.ProcessorUpdates"/>.
    /// </summary>
    /// <param name="outputStream">Destination stream.</param>
    /// <param name="options">Optional build and compression options.</param>
    /// <exception cref="ArgumentException">An update for the processors is not an uncompressed newc archive.</exception>
    public void WriteTo(Stream outputStream, InitramfsBuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        options ??= new InitramfsBuildOptions();
        if (options.NormalizedTimestamp.ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "newc timestamps must fit an unsigned 32-bit Unix timestamp.");

        foreach (byte[] update in options.ProcessorUpdates)
        {
            if (!update.AsSpan().StartsWith("070701"u8)) throw new ArgumentException("An update for the processors has to be a newc archive that is not compressed.", nameof(options));
            outputStream.Write(update);
            // The kernel looks for the next archive only at multiples of 4 bytes, and skips zeros between two of them.
            outputStream.Write([0, 0, 0], 0, -update.Length & 3);
        }

        switch (options.Compression)
        {
            case InitramfsCompression.Gzip:
            {
                using var gzip = new GZipStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
                WriteArchive(gzip, options);
                break;
            }
            case InitramfsCompression.Zstd:
            {
                using var zstd = new ZstandardStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
                WriteArchive(zstd, options);
                break;
            }
            default:
                WriteArchive(outputStream, options);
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

    private void WriteArchive(Stream output, InitramfsBuildOptions options)
    {
        using var writer = new CpioWriter(output, leaveOpen: true);
        FileSystem.WriteTo(writer, new CpioWriteOptions
        {
            NormalizedTimestamp = options.NormalizedTimestamp,
            NormalizeOwnershipToRoot = options.NormalizeOwnershipToRoot,
            DeterministicOrder = true,
            NormalizeInodeNumbers = true,
        });
    }
}
