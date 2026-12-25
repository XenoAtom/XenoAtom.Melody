// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Storage;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Erofs;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A raw disk that starts with an image.
/// </summary>
/// <param name="Path">The file.</param>
/// <param name="EspOffset">Where the EFI system partition starts, in bytes.</param>
/// <param name="EspLength">The size of the EFI system partition, in bytes.</param>
internal sealed record VmImageDisk(string Path, long EspOffset, long EspLength);

/// <summary>
/// An image of Melody, built once for all tests of a run.
/// </summary>
public sealed class VmImage
{
    private static readonly SemaphoreSlim BuildLock = new(1);
    private static readonly ConcurrentDictionary<string, Lazy<Task<VmImage>>> Images = new(StringComparer.Ordinal);
    private static readonly Lazy<Task<VmImage>> ServicesImage = new(static () =>
        Task.Run(() => BuildCoreAsync("default", static options => options.ImageProjectPath = TestImageProject)));
    private static readonly Lazy<Task<VmImage>> DefaultImage = new(static () =>
        Environment.GetEnvironmentVariable("MELODY_VM_IMAGE") is { Length: > 0 } folder ? Task.Run(() => Open(folder)) : ServicesImage.Value);

    private static readonly Lazy<Task<VmImage>> ReleaseImage = new(static () =>
        Task.Run(() => BuildCoreAsync("release", static options => options.ImageProjectPath = ImageProject.GetDefaultPath(VmRun.Current.RepositoryRoot, isDevelopment: false))));

    private static readonly Lazy<Task<VmImage>> HardwareImage = new(static () => Task.Run(() => BuildCoreAsync("hardware", static options => (options.IncludeHardware, options.IsStick) = (VmRun.Architecture == TargetArchitecture.X64, true))));

    private static readonly Lazy<Task<VmImage>> HardwareServicesImage = new(static () => Task.Run(() => BuildCoreAsync("hardware-services",
        static options => (options.IncludeHardware, options.IsStick, options.ImageProjectPath) = (VmRun.Architecture == TargetArchitecture.X64, true, TestImageProject))));

    private static string TestImageProject => Path.Combine(VmRun.Current.RepositoryRoot, "src", "XenoAtom.Melody.TestImage", "XenoAtom.Melody.TestImage.csproj");

    private readonly Lazy<Task<VmImageDisk>> _disk;

    internal VmImage(string name, MelodyDevImage files, string? generationId, bool isStick = false)
    {
        Files = files;
        GenerationId = generationId;
        _disk = new Lazy<Task<VmImageDisk>>(() => Task.Run(() => BuildDiskAsync(name, files, isStick)));
    }

    /// <summary>
    /// Gets the image of the current sources with the services of the tests, or the one in the folder that <c>MELODY_VM_IMAGE</c> names.
    /// </summary>
    public static Task<VmImage> Default => DefaultImage.Value;

    /// <summary>
    /// Gets the image of <c>XenoAtom.Melody.TestImage</c>, which has services that only the tests need. It is <see cref="Default"/>, except with
    /// <c>MELODY_VM_IMAGE</c>.
    /// </summary>
    public static Task<VmImage> WithTestServices => ServicesImage.Value;

    /// <summary>
    /// Gets the image of <c>XenoAtom.Melody.Image</c>, which a real machine gets.
    /// </summary>
    public static Task<VmImage> Release => ReleaseImage.Value;

    /// <summary>
    /// Gets the image with the drivers and the firmware of real machines, as <c>melody usb</c> builds it. It has no services of the tests. <see cref="VmDisk.CreateStickAsync"/> makes a stick with it.
    /// On an Arm computer, it has only what a virtual machine needs, because QEMU has no parts of an Arm PC.
    /// </summary>
    public static Task<VmImage> Hardware => HardwareImage.Value;

    /// <summary>
    /// Gets the same as <see cref="Hardware"/>, with the services of <see cref="WithTestServices"/>.
    /// </summary>
    public static Task<VmImage> HardwareWithTestServices => HardwareServicesImage.Value;

    /// <summary>
    /// Gets the id of the generation in the image, or <see langword="null"/> when this run did not build it.
    /// </summary>
    public string? GenerationId { get; }

    internal MelodyDevImage Files { get; }

    /// <summary>
    /// Gets the output folder of the build, with <c>image.json</c> and the files that it describes, as <c>melody update</c> sends them.
    /// </summary>
    internal string Folder => System.IO.Path.GetDirectoryName(Files.OsImagePath!)!;

    /// <summary>
    /// Puts the files of an update into a new folder of the test, with more kernel parameters in <c>image.json</c>. The copy has no signature, which only a development image accepts.
    /// </summary>
    /// <param name="extraArguments">Kernel parameters to add to the command line of the image, or an empty text.</param>
    /// <returns>The folder, for <see cref="MelodyVm.UpdateAsync(string)"/>. Its three large files are links to those of the image: delete one before you write another in its place.</returns>
    internal string Copy(string extraArguments = "")
    {
        string folder = VmTestFolder.Current.NewFolder("image");
        foreach (string name in (string[])[SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName, SystemImageInfo.OsFileName])
            FileLinks.LinkOrCopy(System.IO.Path.Combine(Folder, name), System.IO.Path.Combine(folder, name));
        SystemImageInfo image = SystemImageInfo.Parse(File.ReadAllBytes(System.IO.Path.Combine(Folder, SystemDiskLayout.ImageInfoFileName)));
        if (extraArguments.Length > 0) image = image with { CommandLine = $"{image.CommandLine} {extraArguments}" };
        File.WriteAllBytes(System.IO.Path.Combine(folder, SystemDiskLayout.ImageInfoFileName), image.ToJson());
        return folder;
    }

    /// <summary>
    /// Gets a disk that starts with this image, written once. Nobody changes it: each <see cref="VmDisk"/> has only its own changes.
    /// </summary>
    internal Task<VmImageDisk> Disk => _disk.Value;

    /// <summary>
    /// Gets how long the build of one image may take. The first one also downloads the pinned artifacts.
    /// </summary>
    internal static TimeSpan BuildTimeout => TimeSpan.FromMinutes(10) * VmRun.Current.TimeoutFactor;

    /// <summary>
    /// Builds the image of Melody, without the services of the tests, and with another generation. Updates also use it.
    /// </summary>
    /// <param name="label">Letters, digits and dashes. Each label gives another generation.</param>
    /// <returns>The image. A second call with the same label returns the same one.</returns>
    public static Task<VmImage> BuildAsync(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (label.Any(static c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException($"'{label}' is not a label.", nameof(label));
        return Images.GetOrAdd(label, static label => new Lazy<Task<VmImage>>(() => Task.Run(() => BuildCoreAsync($"label-{label}", options => options.GenerationLabel = label)))).Value;
    }

    /// <summary>
    /// Builds the generations of <see cref="WithTestServices"/> for the PC to deploy, as the builder command <c>generation</c> does.
    /// </summary>
    /// <param name="folder">The folder for the result. Each generation has a folder of its own in it, with the name of its label.</param>
    /// <param name="labels">Letters, digits and dashes. Each label gives another generation with a framework of its own, as after a change in XenoAtom.Melody. An empty one gives the generation of the image.</param>
    /// <returns>The ids of the generations, in the order of the labels.</returns>
    internal static async Task<string[]> BuildGenerationsAsync(string folder, params string[] labels)
    {
        MelodyDevOptions image = VmRun.Current.CreateOptions(folder);
        var options = new GenerationBuildOptions(image.LockPath, image.CacheDirectory, folder, image.TargetArchitecture, TestImageProject, Offline: false)
        {
            StageDirectory = GetFolder("generation"),
            ArtifactsDirectory = image.ArtifactsDirectory,
        };
        await BuildLock.WaitAsync();
        try
        {
            using var limit = new CancellationTokenSource(BuildTimeout);
            GenerationPrograms programs = await GenerationBuilder.PublishAsync(options, VmRun.Log, limit.Token);
            return [.. labels.Select(label =>
            {
                if (label.Length > 0)
                {
                    MelodyDevOrchestrator.WriteGenerationLabel(programs.SystemDirectory, label);

                    // System and each service have a copy, and all of them have to be the same.
                    const string assembly = "XenoAtom.Melody.dll";
                    string changed = Path.Combine(programs.SystemDirectory, assembly);
                    BuiltService.ChangeModuleId(changed);
                    foreach (string copy in Directory.GetFiles(options.StageDirectory, assembly, SearchOption.AllDirectories).Where(copy => copy != changed)) File.Copy(changed, copy, overwrite: true);
                }
                return GenerationBuilder.Write(Path.Combine(folder, label.Length > 0 ? label : "same"), programs).Id;
            })];
        }
        finally
        {
            BuildLock.Release();
        }
    }

    /// <summary>
    /// Builds an image, and ends the build when it takes too long. Without that, all tests would wait for it in silence.
    /// </summary>
    /// <param name="name">The name of the image, for the message.</param>
    /// <param name="timeout">How long the build may take.</param>
    /// <param name="buildAsync">Builds the image.</param>
    /// <param name="cancellationToken">Ends the build too.</param>
    /// <exception cref="TimeoutException">The time is over. The message says what was running.</exception>
    internal static async Task<VmImage> BuildWithTimeoutAsync(string name, TimeSpan timeout, Func<CancellationToken, Task<VmImage>> buildAsync, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await buildAsync(limit.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The build of the image '{name}' did not end within {timeout}. {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Reads the files of the image.
    /// </summary>
    internal UnixInMemoryFileSystem ReadFiles()
    {
        var files = new UnixInMemoryFileSystem();
        using var reader = new ErofsReader(File.OpenRead(Files.OsImagePath!));
        files.ReadFrom(reader);
        return files;
    }

    private static VmImage Open(string folder)
        => new("given", MelodyDevOrchestrator.ResolveImage(VmRun.Current.CreateOptions(Path.GetFullPath(folder))), generationId: null);

    private static async Task<VmImage> BuildCoreAsync(string name, Action<MelodyDevOptions>? configure = null)
    {
        var options = VmRun.Current.CreateOptions(GetFolder(name));
        configure?.Invoke(options);
        await BuildLock.WaitAsync();
        try
        {
            return await BuildWithTimeoutAsync(name, BuildTimeout, async token =>
            {
                var result = await MelodyDevOrchestrator.BuildDevImageAsync(options, ZigProvisioner.EnsureCachedZigAsync, VmRun.Log, token);
                return new VmImage(name, MelodyDevOrchestrator.ResolveImage(options), result.GenerationId, options.IsStick);
            });
        }
        finally
        {
            BuildLock.Release();
        }
    }

    private static async Task<VmImageDisk> BuildDiskAsync(string name, MelodyDevImage files, bool isStick)
    {
        var options = VmRun.Current.CreateOptions(GetFolder(name));
        options.IncludeUefiDataPartition = true;
        options.IsStick = isStick;
        // The data partition receives the three files of an image, 475 MB, and melody.devlink takes files up to half of the free space.
        options.DiskSizeMiB = 1536;
        Directory.CreateDirectory(options.OutputDirectory);
        var path = Path.Combine(options.OutputDirectory, "disk.img");
        File.Delete(path);

        using var limit = new CancellationTokenSource(BuildTimeout);
        var zig = await ZigProvisioner.EnsureCachedZigAsync(null, options.LockPath, options.CacheDirectory, Path.Combine(options.CacheDirectory, "tools"), offline: false, VmRun.Log, limit.Token)
            ?? throw new FileNotFoundException("Zig is not available, so the boot loader cannot be built.");
        var result = await MelodyDevOrchestrator.BuildStandaloneDiskAsync(options, files, path, zig, disk =>
        {
            // Smaller than a real disk, because it is written at each run.
            disk.EspSizeBytes = 128L << 20;
            disk.OsPartitionSizeBytes = Math.Max(512L << 20, new FileInfo(files.OsImagePath!).Length + (64L << 20) & -(1L << 20));
        }, VmRun.Log, limit.Token);
        return new VmImageDisk(path, result.EspFirstSector * 512, (result.EspLastSector - result.EspFirstSector + 1) * 512);
    }

    private static string GetFolder(string name) => Path.Combine(VmRun.Current.Folder, "images", name);
}
