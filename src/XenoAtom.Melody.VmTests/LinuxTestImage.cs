// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Tar;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// An image that is not Melody: its kernel, BusyBox, the .NET SDK and test projects. It runs the tests as root and writes their results
/// to the console.
/// </summary>
internal static class LinuxTestImage
{
    /// <summary>
    /// The last line that the image writes.
    /// </summary>
    public const string EndMarker = "melody-tests: done";

    // The drivers that the tests need, by their names in InitramfsFeatureCatalog.
    private static readonly string[] ModuleFeatures = ["base", "watchdog", "hid", "scsi", "ext4", "vfat"];

    // No image of Melody has these. With them, a test makes its own disks, input devices, pairs of network cards, buffers of a GPU with fences, and screens.
    private static readonly string[] TestModules = ["scsi_debug", "uinput", "veth", "vgem", "vkms"];

    private const string MetadataPrefix = "LinuxTestProject:";
    private const string DotNetFolder = "/usr/dotnet";
    private const UnixFileMode Mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    // Runs as PID 1. "verbosity=detailed" also shows why a test is inconclusive.
    private const string InitScript = """
        #!/bin/sh
        export PATH=/usr/dotnet:/bin:/sbin:/usr/bin:/usr/sbin
        mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev
        mkdir -p /dev/pts /dev/shm; mount -t devpts devpts /dev/pts; mount -t tmpfs tmpfs /dev/shm
        mount -t tmpfs tmpfs /run; mount -t tmpfs tmpfs /tmp
        mount -t cgroup2 cgroup2 /sys/fs/cgroup; mount -t tracefs tracefs /sys/kernel/tracing
        modprobe efivarfs; mount -t efivarfs efivarfs /sys/firmware/efi/efivars
        modprobe lpc_ich; modprobe iTCO_wdt; modprobe i6300esb; modprobe veth
        echo "melody-tests: stop_on_reboot=$(cat /sys/module/watchdog/parameters/stop_on_reboot)"
        echo "melody-tests: sig_enforce=$(cat /sys/module/module/parameters/sig_enforce)"
        dmesg -n 1 # Only a panic. Other messages would split the lines of the results.
        echo "+cpu +memory +pids +io" > /sys/fs/cgroup/cgroup.subtree_control
        ip link set lo up
        export DOTNET_ROOT=/usr/dotnet HOME=/root DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
        export XENOATOM_MELODY_LINUX_SHIM_PATH=/tests/libxenoatom_melody_linux.so MELODY_TEST_CGROUP_ROOT=/sys/fs/cgroup
        for test in /tests/*/; do
          name=$(basename "$test")
          echo "melody-tests: $name start"
          dotnet test "$test$name.dll" --logger "console;verbosity=detailed" </dev/null
          echo "melody-tests: $name exit=$?"
        done
        echo "melody-tests: done"
        # The host ends the machine when it has read the line above. The kernel would write "Power down" into results that the serial port has not sent yet.
        while :; do sleep 60; done

        """;

    /// <summary>
    /// Gets the names of the test projects in the image: all of them, or those that <c>MELODY_LINUX_TESTS</c> names.
    /// </summary>
    public static IReadOnlyList<string> Projects { get; } =
    [
        .. typeof(LinuxTestImage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(static metadata => metadata.Key.StartsWith(MetadataPrefix, StringComparison.Ordinal))
            .Select(static metadata => metadata.Key[MetadataPrefix.Length..])
            .Where(static project => Environment.GetEnvironmentVariable("MELODY_LINUX_TESTS") is not { Length: > 0 } names || names.Split(',').Contains(project, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>
    /// Builds the image with the kernel and the native library of the default image.
    /// </summary>
    public static async Task<VmImage> BuildAsync(CancellationToken cancellationToken)
    {
        var melody = (await VmImage.Default).Files;
        return await VmImage.BuildWithTimeoutAsync("linux-tests", VmImage.BuildTimeout, token => BuildAsync(melody, token), cancellationToken);
    }

    private static async Task<VmImage> BuildAsync(MelodyDevImage melody, CancellationToken cancellationToken)
    {
        var melodyFolder = Path.GetDirectoryName(melody.KernelPath)!;
        var folder = Directory.CreateDirectory(Path.Combine(VmRun.Current.Folder, "images", "linux-tests")).FullName;
        var options = VmRun.Current.CreateOptions(folder);
        var manifest = SubstrateLockManager.Load(options.LockPath);
        using var http = new HttpClient();
        var cache = new ArtifactCache(options.CacheDirectory, offline: false, http);

        var builder = new InitramfsBuilder(new UnixInMemoryFileSystem(), initializeSkeleton: true);
        var architecture = manifest.Alpine.Architectures[VmRun.Architecture == TargetArchitecture.X64 ? "x86_64" : "aarch64"];
        foreach (var package in architecture.Packages.Where(static package => IsNeeded(package.Name)).Concat(architecture.OptionalPackages!["linux-tests"]))
        {
            await using var stream = File.OpenRead(await cache.EnsureArtifactAsync(package.Url, package.Sha256, null, cancellationToken));
            ApkExtractor.ExtractToFileSystem(stream, builder.FileSystem, new ApkExtractionOptions
            {
                StripDocumentationAndHeaders = true,
                AllowAbsoluteSymlinks = true,
                AllowOverwrite = true, // Both lists contain musl.
            });
        }

        var kernel = architecture.KernelFlavors[options.KernelFlavor ?? manifest.Alpine.DefaultKernelFlavor];
        var kernelFileSystem = new UnixInMemoryFileSystem();
        await using (var stream = File.OpenRead(await cache.EnsureArtifactAsync(kernel.Url, kernel.Sha256, null, cancellationToken)))
            ApkExtractor.ExtractToFileSystem(stream, kernelFileSystem, new ApkExtractionOptions { AllowAbsoluteSymlinks = true });
        var release = ((UnixDirectory)kernelFileSystem.GetEntry("/lib/modules")).Entries.OfType<UnixDirectory>().Single().Name;
        builder.AddKernelModulePackage(KernelModulePlanner.BuildPackageSet(kernelFileSystem, release, ModuleFeatures, TestModules), writeBootModulesList: false);

        // The package creates the commands in a script. This file has their paths, without the first slash.
        foreach (var command in Encoding.UTF8.GetString(ReadFile(builder.FileSystem, "/etc/busybox-paths.d/busybox")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = "/" + command.TrimStart('/');
            if (!builder.FileSystem.TryGetEntry(path, out _)) builder.FileSystem.CreateSymbolicLink(path, "/bin/busybox", createIntermediateDirectories: true);
        }

        var sdk = manifest.DotNetSdk[NativeAotCrossBuilder.GetLinuxMuslRid(VmRun.Architecture)];
        AddSdk(builder.FileSystem, await cache.EnsureArtifactAsync(sdk.Url, sdk.Sha256, sdk.Sha512, cancellationToken));

        foreach (var project in Projects) AddProject(builder, project);
        builder.AddOrReplaceFile("/tests/libxenoatom_melody_linux.so", await File.ReadAllBytesAsync(Path.Combine(melodyFolder, "libxenoatom_melody_linux.so"), cancellationToken), InitramfsBuilder.Mode0755);

        builder.AddOrReplaceFile("/init", Encoding.UTF8.GetBytes(InitScript.ReplaceLineEndings("\n")), InitramfsBuilder.Mode0755);

        File.Copy(melody.KernelPath, Path.Combine(folder, "vmlinuz"), overwrite: true);
        builder.WriteToFile(Path.Combine(folder, "initramfs.cpio.zst"), new InitramfsBuildOptions { Compression = InitramfsCompression.Zstd });
        return new VmImage("linux-tests", MelodyDevOrchestrator.ResolveImage(options), generationId: null);
    }

    // The drivers of real GPUs find no device here.
    private static bool IsNeeded(string package)
        => package is not ("mesa-vulkan-ati" or "mesa-vulkan-intel" or "mesa-vulkan-nouveau" or "mesa-vulkan-virtio");

    private static void AddSdk(UnixInMemoryFileSystem fileSystem, string tarballPath)
    {
        using var file = File.OpenRead(tarballPath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        fileSystem.CreateDirectory(DotNetFolder, createIntermediateDirectories: true).ReadFrom(tar, new TarReadOptions
        {
            MaxTotalBytes = long.MaxValue,
            EntryFilter = static path => path.StartsWith(DotNetFolder + "/", StringComparison.Ordinal) && IsNeededToRunTests(path[(DotNetFolder.Length + 1)..]),
        });
    }

    // Everything that builds a project is left out, and the translations.
    private static bool IsNeededToRunTests(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts switch
        {
            ["dotnet"] or ["host", ..] or ["sdk"] or ["shared"] or ["shared", "Microsoft.NETCore.App", ..] or ["sdk", _] => true,
            ["sdk", _, "Roslyn" or "FSharp" or "Sdks" or "DotnetTools" or "Containers", ..] => false,
            ["sdk", _, "cs" or "de" or "es" or "fr" or "it" or "ja" or "ko" or "pl" or "pt-BR" or "ru" or "tr" or "zh-Hans" or "zh-Hant", ..] => false,
            ["sdk", ..] => true,
            _ => false,
        };
    }

    private static void AddProject(InitramfsBuilder builder, string project)
    {
        // <project>/bin/<configuration>/<framework>, like the folder of this assembly.
        var own = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var output = Path.Combine(own.Parent!.Parent!.Parent!.Parent!.FullName, project, "bin", own.Parent.Name, own.Name);
        if (!File.Exists(Path.Combine(output, project + ".dll"))) throw new FileNotFoundException($"The tests '{project}' are not built.", Path.Combine(output, project + ".dll"));

        foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(output, file).Replace('\\', '/');
            if (path.EndsWith(".exe", StringComparison.Ordinal) || path.EndsWith(".resources.dll", StringComparison.Ordinal)) continue;
            if (path.StartsWith("runtimes/", StringComparison.Ordinal) && !IsRuntimeOfTheMachine(path.Split('/')[1])) continue;
            builder.AddOrReplaceFile($"/tests/{project}/{path}", File.ReadAllBytes(file), Mode0644);
        }
    }

    private static bool IsRuntimeOfTheMachine(string rid)
    {
        var architecture = VmRun.Architecture == TargetArchitecture.X64 ? "x64" : "arm64";
        return rid is "linux" or "unix" || rid == $"linux-{architecture}" || rid == $"linux-musl-{architecture}";
    }

    private static byte[] ReadFile(UnixInMemoryFileSystem fileSystem, string path)
    {
        using var content = new MemoryStream();
        ((UnixFile)fileSystem.GetEntry(path)).Content.CopyTo(content);
        return content.ToArray();
    }
}
