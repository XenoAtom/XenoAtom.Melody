// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Runtime;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.Melody.Runtime;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Dev;

/// <summary>What the command <c>generation</c> builds.</summary>
/// <param name="LockPath">The path of <c>substrate.lock.json</c>, in the folder of the repository.</param>
/// <param name="CacheDirectory">The folder with the downloaded files.</param>
/// <param name="OutputDirectory">The folder for the result.</param>
/// <param name="Architecture">The architecture of the machine.</param>
/// <param name="ImageProjectPath">The project with the services of the image, or <see langword="null"/> for the one of Melody.</param>
/// <param name="Offline">Whether to work without the network.</param>
internal sealed record GenerationBuildOptions(string LockPath, string CacheDirectory, string OutputDirectory, TargetArchitecture Architecture, string? ImageProjectPath, bool Offline)
{
    /// <summary>Gets the folder for the published programs, or <see langword="null"/> for the one in <c>out/</c>. What it contains is deleted.</summary>
    internal string? StageDirectory { get; init; }

    /// <summary>Gets the folder for the intermediate files, or <see langword="null"/> to use <c>bin/</c> and <c>obj/</c> of the projects.</summary>
    internal string? ArtifactsDirectory { get; init; }
}

/// <summary>Published programs, before they are packed as a generation.</summary>
/// <param name="SystemDirectory">The files of System.</param>
/// <param name="Services">The services of the image.</param>
/// <param name="Rid">The runtime identifier of the machine.</param>
/// <param name="RuntimeVersion">The version of <c>Microsoft.NETCore.App</c> on the machine.</param>
internal sealed record GenerationPrograms(string SystemDirectory, ImageServices Services, string Rid, string RuntimeVersion);

/// <summary>A generation in a folder on the PC.</summary>
/// <param name="Id">The id of the generation. It is the one that <c>dev</c> gives to the same files.</param>
/// <param name="FrameworkVersion">The version of <c>XenoAtom.Melody.App</c> that it runs with.</param>
/// <param name="FileCount">The number of files, those of the framework included.</param>
/// <param name="Size">The length of all files.</param>
internal sealed record GenerationBuildResult(string Id, string FrameworkVersion, int FileCount, long Size);

/// <summary>Builds only what changes when System or a service changes: a generation and its framework, for a machine that already runs.</summary>
internal static class GenerationBuilder
{
    // The same prefix as `dev`, so that sources without a change have the id of the generation that the machine has.
    private const string Prefix = "dev";
    private const string RuntimeName = "Microsoft.NETCore.App";

    /// <summary>Builds System and the services of an image, and writes <c>bin/gen-&lt;id&gt;/</c> and <c>shared/XenoAtom.Melody.App/&lt;version&gt;/</c>.</summary>
    /// <param name="options">What to build.</param>
    /// <param name="logger">The logger. It gets the time of each step.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <exception cref="InvalidDataException">The lock file has no .NET for the architecture, or the image has mistakes.</exception>
    internal static async Task<GenerationBuildResult> BuildAsync(GenerationBuildOptions options, Logger logger, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        GenerationPrograms programs = await PublishAsync(options, logger, cancellationToken).ConfigureAwait(false);
        long published = Stopwatch.GetTimestamp();
        GenerationBuildResult result = Write(options.OutputDirectory, programs);
        logger.Info($"Built the generation '{result.Id}' in {Stopwatch.GetElapsedTime(start).TotalSeconds:F1} s, of which {Stopwatch.GetElapsedTime(published).TotalSeconds:F1} s to pack and write it.");
        return result;
    }

    /// <summary>Builds and publishes System and the services of an image.</summary>
    /// <param name="options">What to build.</param>
    /// <param name="logger">The logger. It gets the time of each step.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <exception cref="InvalidDataException">The lock file has no .NET for the architecture, or the image has mistakes.</exception>
    internal static async Task<GenerationPrograms> PublishAsync(GenerationBuildOptions options, Logger logger, CancellationToken cancellationToken)
    {
        string repoRoot = Path.GetDirectoryName(Path.GetFullPath(options.LockPath))!, rid = NativeAotCrossBuilder.GetLinuxMuslRid(options.Architecture);
        long last = Stopwatch.GetTimestamp();
        string times = "";

        string runtimeVersion = await GetRuntimeVersionAsync(options, rid, cancellationToken).ConfigureAwait(false);
        Measure("runtime version");
        ImageProject[] images = await ImageProject.ReadAsync(options.ImageProjectPath ?? ImageProject.GetDefaultPath(repoRoot, isDevelopment: true), options.ArtifactsDirectory, cancellationToken).ConfigureAwait(false);
        Measure("image project");
        // Always the same folder: MSBuild keeps a list of the published files in obj/ for each one.
        Stage2Output output = await Stage2Publisher.PublishAsync(repoRoot, options.StageDirectory ?? Path.Combine(repoRoot, "out", $"generation-stage-{rid}"), images, options.Architecture, options.ArtifactsDirectory, options.Offline, logger, cancellationToken).ConfigureAwait(false);
        Measure("publish");
        ImageServices services = await ImageServices.ReadAsync(images, output.ServiceDirectories, logger, cancellationToken).ConfigureAwait(false);
        Measure("services");
        logger.Info($"Published the programs ({times}).");
        return new GenerationPrograms(output.SystemDirectory, services, rid, runtimeVersion);

        void Measure(string step)
        {
            long now = Stopwatch.GetTimestamp();
            times += $"{(times.Length > 0 ? ", " : "")}{step} {Stopwatch.GetElapsedTime(last, now).TotalSeconds:F1}";
            last = now;
        }
    }

    /// <summary>Packs published programs, and writes the two folders. An earlier generation in the output folder is deleted, so there is only one to deploy.</summary>
    /// <param name="outputDirectory">The folder for the result.</param>
    /// <param name="programs">The programs.</param>
    internal static GenerationBuildResult Write(string outputDirectory, GenerationPrograms programs)
    {
        // The packer reads the version of the runtime from the name of its folder, and nothing else of it.
        var image = new InitramfsBuilder(new UnixInMemoryFileSystem(), initializeSkeleton: false);
        image.FileSystem.CreateDirectory($"/usr/dotnet/shared/{RuntimeName}/{programs.RuntimeVersion}", createIntermediateDirectories: true);
        MelodySharedFrameworkPackageResult framework = MelodySharedFrameworkPacker.PackSharedFramework(image, programs.SystemDirectory, programs.Rid);
        (string id, _) = MelodySharedFrameworkPacker.PackGeneration(image, Prefix, programs.SystemDirectory, programs.Services, framework);

        string bin = Path.Combine(outputDirectory, "bin"), frameworks = Path.Combine(outputDirectory, "shared", framework.FrameworkName);
        Directory.CreateDirectory(bin);
        foreach (string generation in Directory.GetDirectories(bin, "gen-*")) Directory.Delete(generation, recursive: true);
        if (Directory.Exists(frameworks)) Directory.Delete(frameworks, recursive: true);

        int count = 0;
        long size = 0;
        Copy($"/usr/dotnet/shared/{framework.FrameworkName}/{framework.FrameworkVersion}", Path.Combine(frameworks, framework.FrameworkVersion));
        Copy($"/melody/bin/gen-{id}", Path.Combine(bin, $"gen-{id}"));
        return new GenerationBuildResult(id, framework.FrameworkVersion, count, size);

        void Copy(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (UnixFileSystemEntry entry in ((UnixDirectory)image.FileSystem.GetEntry(source)).Entries)
            {
                string path = Path.Combine(target, entry.Name);
                if (entry is not UnixFile file)
                {
                    Copy($"{source}/{entry.Name}", path);
                    continue;
                }
                using FileStream stream = File.Create(path);
                file.Content.CopyTo(stream);
                count++;
                size += stream.Length;
            }
        }
    }

    /// <summary>Gets the version of the .NET runtime in the image, which is a part of the version of the framework.</summary>
    /// <remarks>It is only in the archive of the SDK, where it takes seconds to find, so it is remembered beside the archive. The name of both has the hash of the archive.</remarks>
    private static async Task<string> GetRuntimeVersionAsync(GenerationBuildOptions options, string rid, CancellationToken cancellationToken)
    {
        if (!SubstrateLockManager.Load(options.LockPath).DotNetSdk.TryGetValue(rid, out var sdk)) throw new InvalidDataException($".NET SDK artifact for '{rid}' is not defined in '{options.LockPath}'.");
        using var http = new HttpClient();
        var cache = new ArtifactCache(options.CacheDirectory, options.Offline, http);
        string remembered = cache.GetCachePath(sdk.Url, sdk.Sha256, sdk.Sha512) + ".runtime-version";
        if (File.Exists(remembered) && await File.ReadAllTextAsync(remembered, cancellationToken).ConfigureAwait(false) is { Length: > 0 } known) return known;

        string archive = await cache.EnsureArtifactAsync(sdk.Url, sdk.Sha256, sdk.Sha512, cancellationToken).ConfigureAwait(false);
        string version = ReadRuntimeVersion(archive);
        await File.WriteAllTextAsync(remembered, version, cancellationToken).ConfigureAwait(false);
        return version;
    }

    /// <summary>Reads the version of the runtime from an archive of the SDK.</summary>
    /// <exception cref="InvalidDataException">The archive has no runtime.</exception>
    internal static string ReadRuntimeVersion(string archive)
    {
        const string folder = $"shared/{RuntimeName}/";
        using var reader = new TarReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress));
        while (reader.GetNextEntry() is { } entry)
        {
            string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            if (name.StartsWith(folder, StringComparison.Ordinal) && name[folder.Length..].Split('/')[0] is { Length: > 0 } version) return version;
        }
        throw new InvalidDataException($"No {RuntimeName} was found in '{archive}'.");
    }
}
