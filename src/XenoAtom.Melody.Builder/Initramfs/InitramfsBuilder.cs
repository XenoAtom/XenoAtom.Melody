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
    /// Gets or sets whether to emit gzip-compressed output (<c>initramfs.cpio.gz</c>) instead of raw <c>initramfs.cpio</c>.
    /// </summary>
    public bool CompressGzip { get; set; }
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
        "/proc",
        "/sys",
        "/run",
        "/tmp",
        "/etc",
        "/etc/melody",
        "/lib",
        "/usr",
        "/usr/lib",
        "/mnt",
        "/melody",
    ];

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
                dir.Mode = dirPath == "/tmp" ? Mode0777 | UnixFileMode.StickyBit : Mode0755;
            }
        }

        if (!FileSystem.TryGetEntry("/dev/console", out _))
        {
            var console = FileSystem.CreateDevice("/dev/console", UnixFileKind.CharacterSpecialDevice, new DeviceId(5, 1), createIntermediateDirectories: true);
            console.Mode = Mode0600;
        }
        else if (FileSystem.GetEntry("/dev/console") is not UnixDeviceFile existingConsole ||
                 existingConsole.FileKind != UnixFileKind.CharacterSpecialDevice || existingConsole.Device != new DeviceId(5, 1))
            throw new InvalidDataException("/dev/console must be character device 5:1.");

        if (!FileSystem.TryGetEntry("/dev/null", out _))
        {
            var devNull = FileSystem.CreateDevice("/dev/null", UnixFileKind.CharacterSpecialDevice, new DeviceId(1, 3), createIntermediateDirectories: true);
            devNull.Mode = Mode0666;
        }
        else if (FileSystem.GetEntry("/dev/null") is not UnixDeviceFile existingNull ||
                 existingNull.FileKind != UnixFileKind.CharacterSpecialDevice || existingNull.Device != new DeviceId(1, 3))
            throw new InvalidDataException("/dev/null must be character device 1:3.");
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

        if (options.CompressGzip)
        {
            using var gzip = new GZipStream(outputStream, CompressionLevel.Optimal, leaveOpen: true);
            WriteArchive(gzip);
        }
        else
        {
            WriteArchive(outputStream);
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
        foreach (var entry in entries)
        {
            if (!inodes.TryGetValue(entry.Inode, out var inode))
            {
                inode = (uint)inodes.Count + 1;
                inodes.Add(entry.Inode, inode);
            }
            using var content = new MemoryStream();
            if (entry is UnixFile file && --remainingLinks[entry.Inode] == 0)
                file.Content.CopyTo(content);
            content.Position = 0;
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
                Length = checked((uint)content.Length),
                DataStream = entry is UnixFile ? content : null,
                LinkName = entry is UnixSymbolicLink link ? link.Target : null,
            };
            modeStream.NextMode = (uint)cpioEntry.FileType | ((uint)cpioEntry.Mode & 0xFFF);
            writer.AddEntry(cpioEntry);
        }
    }
}
