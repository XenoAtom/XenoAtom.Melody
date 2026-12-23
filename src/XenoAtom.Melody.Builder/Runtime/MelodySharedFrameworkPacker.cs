// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Services;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Runtime;

/// <summary>
/// Metadata describing a packed <c>XenoAtom.Melody.App</c> layered .NET shared framework inside an OS image.
/// </summary>
/// <param name="FrameworkName">Shared framework name (for example <c>XenoAtom.Melody.App</c>).</param>
/// <param name="FrameworkVersion">Immutable content-addressed shared framework version (for example <c>0.1.0-g1a2b3c4d</c>).</param>
/// <param name="ParentRuntimeVersion">Exact parent <c>Microsoft.NETCore.App</c> version detected in <c>/usr/dotnet/shared/Microsoft.NETCore.App/</c>.</param>
/// <param name="TargetRid">Target runtime identifier (for example <c>linux-musl-x64</c>).</param>
/// <param name="SharedAssemblies">Ordered filenames of managed assemblies installed into the shared framework.</param>
/// <param name="AssemblyHashes">Case-insensitive map from shared assembly filename to lowercase SHA-256 hex digest.</param>
public sealed record MelodySharedFrameworkPackageResult(
    string FrameworkName,
    string FrameworkVersion,
    string ParentRuntimeVersion,
    string TargetRid,
    IReadOnlyList<string> SharedAssemblies,
    IReadOnlyDictionary<string, string> AssemblyHashes);

/// <summary>
/// Metadata describing a Melody distributed application manifest (<c>melody-app.json</c>) packed into <c>/melody/apps/&lt;id&gt;/</c>.
/// </summary>
/// <param name="Id">Stable application identifier (for example <c>melody.demo</c>).</param>
/// <param name="Version">Application semantic version.</param>
/// <param name="EntryAssembly">Entry managed assembly filename (for example <c>XenoAtom.Melody.DemoApp.dll</c>).</param>
/// <param name="Description">Optional short description.</param>
public sealed record MelodyAppPackageSpec(
    string Id,
    string Version,
    string EntryAssembly,
    string? Description = null);

/// <summary>
/// Result of packing a framework-dependent OS host or distributed user application referencing <c>XenoAtom.Melody.App</c>.
/// </summary>
/// <param name="GuestDirectory">Target directory inside the guest filesystem.</param>
/// <param name="PackedFiles">Sorted guest file paths written to <paramref name="GuestDirectory"/>.</param>
/// <param name="FileHashes">Map from relative filename inside <paramref name="GuestDirectory"/> to lowercase SHA-256 hex digest.</param>
public sealed record MelodyModulePackageResult(
    string GuestDirectory,
    IReadOnlyList<string> PackedFiles,
    IReadOnlyDictionary<string, string> FileHashes);

/// <summary>A file of a module or of a generation, as the image gets it.</summary>
/// <param name="Path">The path below the folder of the module, with <c>/</c>.</param>
/// <param name="Content">The content.</param>
/// <param name="Mode">The permissions.</param>
internal sealed record PackedFile(string Path, byte[] Content, UnixFileMode Mode)
{
    /// <summary>Gets the lowercase SHA-256 hex digest of the content.</summary>
    internal string Sha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(Content));
}

/// <summary>
/// Builds and packs the layered Melody OS .NET shared framework (<c>/usr/dotnet/shared/XenoAtom.Melody.App/&lt;version&gt;/</c>)
/// parented to <c>Microsoft.NETCore.App</c>, and packages framework-dependent OS hosts (<c>/melody/bin/gen-&lt;id&gt;/</c>)
/// and distributed user apps (<c>/melody/apps/&lt;id&gt;/</c>) that reuse the shared runtime without duplicating OS assemblies.
/// </summary>
public static class MelodySharedFrameworkPacker
{
    /// <summary>Canonical shared framework name for Melody OS.</summary>
    public const string DefaultFrameworkName = "XenoAtom.Melody.App";

    /// <summary>Default base semantic version for Melody OS V1.</summary>
    public const string DefaultFrameworkVersion = "0.1.0";

    /// <summary>Canonical guest directory for installed Melody applications.</summary>
    public const string DefaultAppsDirectory = "/melody/apps";

    /// <summary>Canonical filename for a generation integrity manifest inside <c>/melody/bin/gen-&lt;id&gt;/</c>.</summary>
    public const string GenerationManifestFileName = "generation-manifest.json";

    private static readonly UnixFileMode Mode0644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead |
        UnixFileMode.OtherRead;

    private static readonly UnixFileMode Mode0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// Detects the highest installed <c>Microsoft.NETCore.App</c> version beneath <c>/usr/dotnet/shared/Microsoft.NETCore.App</c>
    /// inside <paramref name="rootFs"/> using numeric SemVer comparison.
    /// </summary>
    /// <param name="rootFs">Guest in-memory filesystem containing the packed .NET runtime.</param>
    /// <returns>The highest semantic version directory name.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="rootFs"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown when <c>/usr/dotnet/shared/Microsoft.NETCore.App</c> is missing or empty.</exception>
    public static string DetectInstalledNetCoreAppVersion(UnixInMemoryFileSystem rootFs)
    {
        ArgumentNullException.ThrowIfNull(rootFs);
        const string netCoreRoot = "/usr/dotnet/shared/Microsoft.NETCore.App";
        if (!rootFs.TryGetEntry(netCoreRoot, out var entry) || entry is not UnixDirectory dir)
        {
            throw new InvalidDataException($"Missing .NET runtime shared framework directory '{netCoreRoot}'. Pack the .NET runtime first.");
        }

        var versions = dir.Entries
            .OfType<UnixDirectory>()
            .Select(static d => d.Name)
            .OrderBy(static n => ParseSemVerKey(n))
            .ToArray();
        if (versions.Length == 0)
        {
            throw new InvalidDataException($"No Microsoft.NETCore.App version directory found under '{netCoreRoot}'.");
        }

        return versions[^1];
    }

    /// <summary>
    /// Collects the shared Melody OS managed assemblies from <paramref name="systemPublishDirectory"/>
    /// (every top-level <c>.dll</c> except <paramref name="excludedEntryAssemblies"/>), derives an immutable
    /// content-addressed semantic version (<c>&lt;base&gt;-g&lt;hash8&gt;</c> by default so persistent upgrades never
    /// overwrite rolled-back frameworks), generates <c>XenoAtom.Melody.App.runtimeconfig.json</c> and
    /// <c>XenoAtom.Melody.App.deps.json</c>, and packs them into <c>/usr/dotnet/shared/XenoAtom.Melody.App/&lt;version&gt;/</c>.
    /// </summary>
    /// <param name="initramfs">Target initramfs builder containing <c>/usr/dotnet/shared/Microsoft.NETCore.App/</c>.</param>
    /// <param name="systemPublishDirectory">Framework-dependent publish directory for <c>XenoAtom.Melody.System</c>.</param>
    /// <param name="targetRid">Target runtime identifier (for example <c>linux-musl-x64</c>).</param>
    /// <param name="excludedEntryAssemblies">Optional entry assembly filenames excluded from the shared framework.</param>
    /// <param name="frameworkName">Shared framework name (defaults to <see cref="DefaultFrameworkName"/>).</param>
    /// <param name="frameworkVersion">Base semantic version (defaults to <see cref="DefaultFrameworkVersion"/>).</param>
    /// <param name="useContentAddressedVersion">When <see langword="true"/> (default), appends a deterministic <c>-g&lt;hash8&gt;</c> suffix derived from the shared assembly digests and parent runtime version.</param>
    /// <returns>Metadata and SHA-256 digests of the packed shared framework.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="initramfs"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when string parameters are empty or contain path traversal.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="systemPublishDirectory"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the parent .NET runtime or shared assemblies are missing.</exception>
    public static MelodySharedFrameworkPackageResult PackSharedFramework(
        InitramfsBuilder initramfs,
        string systemPublishDirectory,
        string targetRid,
        IReadOnlySet<string>? excludedEntryAssemblies = null,
        string frameworkName = DefaultFrameworkName,
        string frameworkVersion = DefaultFrameworkVersion,
        bool useContentAddressedVersion = true)
    {
        ArgumentNullException.ThrowIfNull(initramfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPublishDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRid);
        ArgumentException.ThrowIfNullOrWhiteSpace(frameworkName);
        ArgumentException.ThrowIfNullOrWhiteSpace(frameworkVersion);

        if (!Directory.Exists(systemPublishDirectory))
        {
            throw new DirectoryNotFoundException($"Stage 2 publish directory not found: '{systemPublishDirectory}'.");
        }

        string parentRuntimeVersion = DetectInstalledNetCoreAppVersion(initramfs.FileSystem);
        var excluded = excludedEntryAssemblies ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "XenoAtom.Melody.System.dll",
            "XenoAtom.Melody.DemoApp.dll",
        };

        var versionMetadata = ReadAssemblyVersionsFromDepsFiles(systemPublishDirectory);

        var sharedDllPaths = Directory.EnumerateFiles(systemPublishDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .Select(static p => (FullPath: p, FileName: Path.GetFileName(p)))
            .Where(x => !excluded.Contains(x.FileName))
            .OrderBy(static x => x.FileName, StringComparer.Ordinal)
            .ToList();

        if (sharedDllPaths.Count == 0)
        {
            throw new InvalidDataException($"No shared Melody framework assemblies were found in '{systemPublishDirectory}'.");
        }

        var assemblyPayloadList = new List<(string FileName, byte[] Bytes, string Sha256)>(sharedDllPaths.Count);
        var assemblyHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, fileName) in sharedDllPaths)
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length == 0)
            {
                throw new InvalidDataException($"Shared framework assembly '{fileName}' in '{systemPublishDirectory}' is empty.");
            }

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            assemblyPayloadList.Add((fileName, bytes, sha256));
            assemblyHashes[fileName] = sha256;
        }

        string resolvedVersion = useContentAddressedVersion
            ? ComputeContentAddressedVersion(frameworkVersion, parentRuntimeVersion, targetRid, assemblyPayloadList)
            : frameworkVersion;

        string guestFrameworkDir = $"/usr/dotnet/shared/{frameworkName}/{resolvedVersion}";
        var packedNames = new List<string>(assemblyPayloadList.Count);
        foreach (var (fileName, bytes, _) in assemblyPayloadList)
        {
            initramfs.AddOrReplaceFile($"{guestFrameworkDir}/{fileName}", bytes, Mode0644);
            packedNames.Add(fileName);
        }

        byte[] runtimeConfigBytes = BuildSharedFrameworkRuntimeConfig(parentRuntimeVersion);
        byte[] depsJsonBytes = BuildSharedFrameworkDepsJson(frameworkName, resolvedVersion, targetRid, packedNames, versionMetadata);

        initramfs.AddOrReplaceFile($"{guestFrameworkDir}/{frameworkName}.runtimeconfig.json", runtimeConfigBytes, Mode0644);
        initramfs.AddOrReplaceFile($"{guestFrameworkDir}/{frameworkName}.deps.json", depsJsonBytes, Mode0644);

        return new MelodySharedFrameworkPackageResult(
            frameworkName,
            resolvedVersion,
            parentRuntimeVersion,
            targetRid,
            packedNames,
            assemblyHashes);
    }

    /// <summary>
    /// Packs a framework-dependent OS host or distributed user application from <paramref name="publishDirectory"/>
    /// into <paramref name="guestDirectory"/>, verifying content-hash compatibility before stripping assemblies
    /// already provided by <paramref name="sharedFramework"/>, strictly rewriting <c>.runtimeconfig.json</c> and
    /// <c>.deps.json</c>, and optionally emitting <c>melody-app.json</c>.
    /// </summary>
    /// <param name="initramfs">Target initramfs builder.</param>
    /// <param name="publishDirectory">Framework-dependent publish output directory.</param>
    /// <param name="guestDirectory">Target guest directory (for example <c>/melody/bin/gen-dev-1a2b3c4d</c> or <c>/melody/apps/melody.demo</c>).</param>
    /// <param name="entryAssemblyFileName">Entry managed assembly filename (must end with <c>.dll</c>).</param>
    /// <param name="sharedFramework">Previously packed shared framework metadata.</param>
    /// <param name="appManifest">Optional distributed application manifest spec (<c>melody-app.json</c>).</param>
    /// <param name="rollForward">RuntimeConfig <c>rollForward</c> policy (<c>"Disable"</c> for pinned OS generations, <c>"LatestPatch"</c> for user apps).</param>
    /// <returns>Metadata and SHA-256 digests of the packed module files.</returns>
    /// <exception cref="ArgumentNullException">Thrown when required object parameters are null.</exception>
    /// <exception cref="ArgumentException">Thrown when string parameters are invalid or inconsistent.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="publishDirectory"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when required entry files are missing/empty, a shared assembly has a conflicting hash, or config/deps JSON is invalid or unsupported.</exception>
    public static MelodyModulePackageResult PackFrameworkDependentModule(
        InitramfsBuilder initramfs,
        string publishDirectory,
        string guestDirectory,
        string entryAssemblyFileName,
        MelodySharedFrameworkPackageResult sharedFramework,
        MelodyAppPackageSpec? appManifest = null,
        string rollForward = "LatestPatch")
    {
        ArgumentNullException.ThrowIfNull(initramfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(guestDirectory);

        // Everything is read before the first file is written, so failures never leave partial files in initramfs.
        return WriteFiles(initramfs, guestDirectory, ReadFrameworkDependentModule(publishDirectory, entryAssemblyFileName, sharedFramework, appManifest, rollForward));
    }

    /// <summary>Reads a published module and changes it as <see cref="PackFrameworkDependentModule"/> does, without writing it.</summary>
    private static List<PackedFile> ReadFrameworkDependentModule(
        string publishDirectory,
        string entryAssemblyFileName,
        MelodySharedFrameworkPackageResult sharedFramework,
        MelodyAppPackageSpec? appManifest,
        string rollForward)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryAssemblyFileName);
        ArgumentNullException.ThrowIfNull(sharedFramework);
        ArgumentException.ThrowIfNullOrWhiteSpace(rollForward);

        if (!Directory.Exists(publishDirectory))
        {
            throw new DirectoryNotFoundException($"Module publish directory not found: '{publishDirectory}'.");
        }

        if (!entryAssemblyFileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            entryAssemblyFileName.Contains('/') ||
            entryAssemblyFileName.Contains('\\'))
        {
            throw new ArgumentException($"Entry assembly '{entryAssemblyFileName}' must be a local '.dll' filename.", nameof(entryAssemblyFileName));
        }

        if (sharedFramework.AssemblyHashes.ContainsKey(entryAssemblyFileName))
        {
            throw new InvalidDataException(
                $"Entry assembly '{entryAssemblyFileName}' collides with a shared framework assembly in '{sharedFramework.FrameworkName} {sharedFramework.FrameworkVersion}'.");
        }

        if (appManifest is not null &&
            !string.Equals(appManifest.EntryAssembly, entryAssemblyFileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"App manifest entryAssembly '{appManifest.EntryAssembly}' does not match '{entryAssemblyFileName}'.");
        }

        string entryBaseName = entryAssemblyFileName[..^4];
        string runtimeConfigName = entryBaseName + ".runtimeconfig.json";
        string depsJsonName = entryBaseName + ".deps.json";

        // Preflight completeness: validate all required files exist and are non-empty.
        string[] requiredFiles = [entryAssemblyFileName, runtimeConfigName, depsJsonName];
        foreach (string req in requiredFiles)
        {
            string reqPath = Path.Combine(publishDirectory, req);
            if (!File.Exists(reqPath))
            {
                throw new InvalidDataException($"Incomplete framework-dependent publish in '{publishDirectory}': missing required '{req}'.");
            }

            if (new FileInfo(reqPath).Length == 0)
            {
                throw new InvalidDataException($"Incomplete framework-dependent publish in '{publishDirectory}': '{req}' is empty.");
            }
        }

        var sharedSet = new HashSet<string>(sharedFramework.SharedAssemblies, StringComparer.OrdinalIgnoreCase);

        var allFiles = Directory.EnumerateFiles(publishDirectory, "*", SearchOption.AllDirectories)
            .Select(p => (FullPath: p, RelPath: Path.GetRelativePath(publishDirectory, p).Replace('\\', '/')))
            .OrderBy(static x => x.RelPath, StringComparer.Ordinal)
            .ToList();

        // Track sibling .dll relative paths so we only skip XML documentation files paired with a .dll,
        // preserving arbitrary application .xml configuration or data files.
        var dllRelPaths = new HashSet<string>(
            allFiles
                .Where(static x => x.RelPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(static x => x.RelPath),
            StringComparer.OrdinalIgnoreCase);

        var files = new List<PackedFile>();

        foreach (var (fullPath, relPath) in allFiles)
        {
            string fileName = Path.GetFileName(relPath);

            // Skip debug symbols, XML docs paired with a sibling .dll, and the top-level native apphost binary
            // (Melody invokes /usr/dotnet/dotnet <entry.dll>).
            if (fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(relPath, entryBaseName, StringComparison.Ordinal))
            {
                continue;
            }

            if (fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                dllRelPaths.Contains(relPath[..^4] + ".dll"))
            {
                continue;
            }

            // Skip top-level .dll files provided by XenoAtom.Melody.App ONLY after verifying exact SHA-256 parity.
            if (!relPath.Contains('/') &&
                fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                sharedFramework.AssemblyHashes.TryGetValue(fileName, out string? expectedSharedHash))
            {
                byte[] candidateBytes = File.ReadAllBytes(fullPath);
                string candidateHash = Convert.ToHexStringLower(SHA256.HashData(candidateBytes));
                if (!string.Equals(candidateHash, expectedSharedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Shared framework assembly conflict for '{fileName}' in '{publishDirectory}': " +
                        $"module copy SHA-256 ({candidateHash}) does not match '{sharedFramework.FrameworkName} {sharedFramework.FrameworkVersion}' ({expectedSharedHash}). " +
                        "Rebuild the module against the matching OS framework or keep incompatible dependencies out of the shared framework.");
                }

                continue;
            }

            byte[] content;
            if (string.Equals(relPath, runtimeConfigName, StringComparison.OrdinalIgnoreCase))
            {
                content = RewriteModuleRuntimeConfig(
                    File.ReadAllBytes(fullPath),
                    sharedFramework.FrameworkName,
                    sharedFramework.FrameworkVersion,
                    rollForward);
            }
            else if (string.Equals(relPath, depsJsonName, StringComparison.OrdinalIgnoreCase))
            {
                content = RewriteModuleDepsJson(File.ReadAllBytes(fullPath), sharedSet);
            }
            else
            {
                content = File.ReadAllBytes(fullPath);
            }

            UnixFileMode mode = Mode0644;
            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode hostMode = File.GetUnixFileMode(fullPath);
                if ((hostMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                {
                    mode = Mode0755;
                }
            }

            files.Add(new PackedFile(relPath, content, mode));
        }

        if (appManifest is not null)
        {
            files.Add(new PackedFile("melody-app.json", BuildAppManifestJson(appManifest, sharedFramework.FrameworkName, sharedFramework.FrameworkVersion), Mode0644));
        }

        return files;
    }

    private static MelodyModulePackageResult WriteFiles(InitramfsBuilder initramfs, string guestDirectory, IReadOnlyList<PackedFile> files)
    {
        string normalizedGuestDir = "/" + guestDirectory.Trim('/');
        var packedFiles = new List<string>(files.Count);
        var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (PackedFile file in files)
        {
            string guestPath = $"{normalizedGuestDir}/{file.Path}";
            initramfs.AddOrReplaceFile(guestPath, file.Content, file.Mode);
            packedFiles.Add(guestPath);
            fileHashes.Add(file.Path, file.Sha256);
        }

        packedFiles.Sort(StringComparer.Ordinal);
        return new MelodyModulePackageResult(normalizedGuestDir, packedFiles, fileHashes);
    }

    /// <summary>
    /// Packs a generation into <c>/melody/bin/gen-&lt;id&gt;/</c>: System, its services in <c>services/&lt;id&gt;/</c>, <c>boot-plan.json</c>, <c>policy.json</c> and
    /// <c>generation-manifest.json</c>.
    /// </summary>
    /// <param name="initramfs">Target initramfs builder.</param>
    /// <param name="generationPrefix">Short generation prefix (for example <c>dev</c> or <c>os</c>).</param>
    /// <param name="systemPublishDirectory">Framework-dependent publish directory for <c>XenoAtom.Melody.System</c>.</param>
    /// <param name="services">The services of the image.</param>
    /// <param name="sharedFramework">Pinned shared framework metadata.</param>
    /// <returns>The id, which is a hash of all files, and what was written.</returns>
    /// <exception cref="InvalidDataException">A program is not complete, or has another version of an assembly of the shared framework.</exception>
    internal static (string GenerationId, MelodyModulePackageResult Pack) PackGeneration(
        InitramfsBuilder initramfs,
        string generationPrefix,
        string systemPublishDirectory,
        ImageServices services,
        MelodySharedFrameworkPackageResult sharedFramework)
    {
        // A generation always runs with the framework that it was built with, and so do its services.
        const string entryAssembly = "XenoAtom.Melody.System.dll", rollForward = "Disable";
        List<PackedFile> files = ReadFrameworkDependentModule(systemPublishDirectory, entryAssembly, sharedFramework, appManifest: null, rollForward);
        files.Add(new PackedFile(BootPlan.FileName, Encoding.UTF8.GetBytes(services.Plan.ToJson()), Mode0644));
        files.Add(new PackedFile(ServicePolicy.FileName, Encoding.UTF8.GetBytes(services.Policy.ToJson()), Mode0644));
        foreach (ServiceEntry service in services.Plan.Services)
        {
            files.AddRange(ReadFrameworkDependentModule(services.Directories[service.Id], service.Manifest.Entry, sharedFramework, appManifest: null, rollForward)
                .Select(file => new PackedFile($"{service.Path}/{file.Path}", file.Content, file.Mode)));
        }

        string generationId = ComputeGenerationId(generationPrefix, files.ToDictionary(static file => file.Path, static file => file.Sha256, StringComparer.Ordinal), sharedFramework);
        MelodyModulePackageResult pack = WriteFiles(initramfs, $"/melody/bin/gen-{generationId}", files);
        WriteGenerationManifest(initramfs, generationId, entryAssembly, pack, sharedFramework);
        return (generationId, pack);
    }

    /// <summary>
    /// Writes <c>generation-manifest.json</c> into <paramref name="systemPack"/>'s guest directory so
    /// Stage 1 <c>GenerationStore.ValidateStagedTree</c> verifies the exact SHA-256 of every file of the generation
    /// and every pinned <c>XenoAtom.Melody.App</c> shared framework assembly before launching Stage 2.
    /// </summary>
    /// <param name="initramfs">Target initramfs builder.</param>
    /// <param name="generationId">Generation identifier.</param>
    /// <param name="entryAssemblyFileName">Entry assembly filename (for example <c>XenoAtom.Melody.System.dll</c>).</param>
    /// <param name="systemPack">What was packed into the folder of the generation, with the services.</param>
    /// <param name="sharedFramework">Pinned shared framework metadata.</param>
    /// <returns>Guest path of the written <c>generation-manifest.json</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when required object parameters are null.</exception>
    /// <exception cref="ArgumentException">Thrown when string parameters are empty.</exception>
    public static string WriteGenerationManifest(
        InitramfsBuilder initramfs,
        string generationId,
        string entryAssemblyFileName,
        MelodyModulePackageResult systemPack,
        MelodySharedFrameworkPackageResult sharedFramework)
    {
        ArgumentNullException.ThrowIfNull(initramfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryAssemblyFileName);
        ArgumentNullException.ThrowIfNull(systemPack);
        ArgumentNullException.ThrowIfNull(sharedFramework);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("generationId", generationId);
            writer.WriteString("entryAssembly", entryAssemblyFileName);
            writer.WriteString("frameworkName", sharedFramework.FrameworkName);
            writer.WriteString("frameworkVersion", sharedFramework.FrameworkVersion);

            writer.WritePropertyName("files");
            writer.WriteStartObject();
            foreach (var (relPath, sha) in systemPack.FileHashes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.Equals(relPath, GenerationManifestFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                writer.WriteString(relPath, sha);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("frameworkAssemblies");
            writer.WriteStartObject();
            foreach (var (asmName, sha) in sharedFramework.AssemblyHashes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WriteString(asmName, sha);
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        string manifestPath = $"{systemPack.GuestDirectory.TrimEnd('/')}/{GenerationManifestFileName}";
        initramfs.AddOrReplaceFile(manifestPath, ms.ToArray(), Mode0644);
        return manifestPath;
    }

    /// <summary>
    /// Computes a deterministic content-addressed generation identifier (<c>&lt;prefix&gt;-&lt;hash8&gt;</c>)
    /// from the files of the generation and the pinned shared framework version.
    /// </summary>
    /// <param name="prefix">Short generation prefix (for example <c>dev</c> or <c>os</c>).</param>
    /// <param name="fileHashes">The hash of each file, by its path in the generation: those of <c>generation-manifest.json</c>.</param>
    /// <param name="sharedFramework">Pinned shared framework metadata.</param>
    /// <returns>A valid lowercase generation identifier.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="prefix"/> is empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="fileHashes"/> or <paramref name="sharedFramework"/> is null.</exception>
    public static string ComputeGenerationId(
        string prefix,
        IReadOnlyDictionary<string, string> fileHashes,
        MelodySharedFrameworkPackageResult sharedFramework)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(fileHashes);
        ArgumentNullException.ThrowIfNull(sharedFramework);

        var sb = new StringBuilder();
        sb.Append(sharedFramework.FrameworkName).Append('@').Append(sharedFramework.FrameworkVersion).Append('\n');
        sb.Append(sharedFramework.ParentRuntimeVersion).Append('\n');
        sb.Append(sharedFramework.TargetRid).Append('\n');

        foreach (var (path, hash) in fileHashes.OrderBy(static file => file.Key, StringComparer.Ordinal))
        {
            sb.Append(path).Append('=').Append(hash).Append('\n');
        }

        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        return $"{prefix.Trim().ToLowerInvariant()}-{digest[..8]}";
    }

    internal static string ComputeContentAddressedVersion(
        string baseVersion,
        string parentRuntimeVersion,
        string targetRid,
        IReadOnlyList<(string FileName, byte[] Bytes, string Sha256)> assemblies)
    {
        var sb = new StringBuilder();
        sb.Append(baseVersion).Append('\n');
        sb.Append(parentRuntimeVersion).Append('\n');
        sb.Append(targetRid).Append('\n');
        foreach (var (fileName, _, sha256) in assemblies)
        {
            sb.Append(fileName).Append('=').Append(sha256).Append('\n');
        }

        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        string separator = baseVersion.Contains('-', StringComparison.Ordinal) ? "." : "-";
        return $"{baseVersion}{separator}g{hash[..8]}";
    }

    internal static byte[] BuildSharedFrameworkRuntimeConfig(string parentNetCoreAppVersion)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("runtimeOptions");
            writer.WriteStartObject();
            writer.WriteString("tfm", "net11.0");
            writer.WriteString("rollForward", "LatestPatch");
            writer.WritePropertyName("framework");
            writer.WriteStartObject();
            writer.WriteString("name", "Microsoft.NETCore.App");
            writer.WriteString("version", parentNetCoreAppVersion);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    internal static byte[] BuildSharedFrameworkDepsJson(
        string frameworkName,
        string frameworkVersion,
        string targetRid,
        IReadOnlyList<string> assemblyFileNames,
        IReadOnlyDictionary<string, (string AssemblyVersion, string FileVersion)> versionMetadata)
    {
        string targetKey = $".NETCoreApp,Version=v11.0/{targetRid}";
        string runtimePackKey = $"{frameworkName}.Runtime.{targetRid}/{frameworkVersion}";
        string runtimePackPath = runtimePackKey.ToLowerInvariant();

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();

            writer.WritePropertyName("runtimeTarget");
            writer.WriteStartObject();
            writer.WriteString("name", targetKey);
            writer.WriteString("signature", string.Empty);
            writer.WriteEndObject();

            writer.WritePropertyName("compilationOptions");
            writer.WriteStartObject();
            writer.WriteEndObject();

            writer.WritePropertyName("targets");
            writer.WriteStartObject();
            writer.WritePropertyName(".NETCoreApp,Version=v11.0");
            writer.WriteStartObject();
            writer.WriteEndObject();

            writer.WritePropertyName(targetKey);
            writer.WriteStartObject();
            writer.WritePropertyName(runtimePackKey);
            writer.WriteStartObject();
            writer.WritePropertyName("runtime");
            writer.WriteStartObject();

            foreach (string dllName in assemblyFileNames)
            {
                var (asmVer, fileVer) = versionMetadata.TryGetValue(dllName, out var found)
                    ? found
                    : ("0.0.0.0", "0.0.0.0");
                writer.WritePropertyName(dllName);
                writer.WriteStartObject();
                writer.WriteString("assemblyVersion", asmVer);
                writer.WriteString("fileVersion", fileVer);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WritePropertyName("libraries");
            writer.WriteStartObject();
            writer.WritePropertyName(runtimePackKey);
            writer.WriteStartObject();
            writer.WriteString("type", "package");
            writer.WriteBoolean("serviceable", true);
            writer.WriteString("sha512", string.Empty);
            writer.WriteString("path", runtimePackPath);
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    internal static byte[] RewriteModuleRuntimeConfig(
        byte[] originalJsonBytes,
        string frameworkName,
        string frameworkVersion,
        string rollForward = "LatestPatch")
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(originalJsonBytes) as JsonObject
                ?? throw new InvalidDataException("Malformed .runtimeconfig.json: root must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed .runtimeconfig.json: {ex.Message}", ex);
        }

        if (root["runtimeOptions"] is not JsonObject runtimeOptions)
        {
            throw new InvalidDataException("Malformed .runtimeconfig.json: missing 'runtimeOptions' object.");
        }

        bool hasFramework = runtimeOptions["framework"] is JsonObject;
        bool hasFrameworks = runtimeOptions["frameworks"] is JsonArray;
        if (!hasFramework && !hasFrameworks)
        {
            throw new InvalidDataException(
                "Unsupported .runtimeconfig.json: neither 'framework' nor 'frameworks' is declared (self-contained apps cannot be retargeted to a shared framework).");
        }

        if (runtimeOptions["framework"] is JsonObject singleFw)
        {
            string? existingName = singleFw["name"]?.GetValue<string>();
            if (!IsSupportedBaseFramework(existingName, frameworkName))
            {
                throw new InvalidDataException(
                    $"Unsupported .runtimeconfig.json base framework '{existingName ?? "<null>"}'. Expected 'Microsoft.NETCore.App' or '{frameworkName}'.");
            }
        }

        if (runtimeOptions["frameworks"] is JsonArray fwArray)
        {
            if (fwArray.Count == 0)
            {
                throw new InvalidDataException("Unsupported .runtimeconfig.json: 'frameworks' array is empty.");
            }

            foreach (JsonNode? node in fwArray)
            {
                string? existingName = (node as JsonObject)?["name"]?.GetValue<string>();
                if (!IsSupportedBaseFramework(existingName, frameworkName))
                {
                    throw new InvalidDataException(
                        $"Unsupported .runtimeconfig.json additional framework '{existingName ?? "<null>"}'. Only 'Microsoft.NETCore.App' can be retargeted to '{frameworkName}'.");
                }
            }
        }

        runtimeOptions.Remove("frameworks");
        runtimeOptions["tfm"] = "net11.0";
        runtimeOptions["rollForward"] = rollForward;
        runtimeOptions["framework"] = new JsonObject
        {
            ["name"] = frameworkName,
            ["version"] = frameworkVersion,
        };

        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static byte[] RewriteModuleDepsJson(byte[] originalDepsBytes, IReadOnlySet<string> sharedFrameworkDlls)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(originalDepsBytes) as JsonObject
                ?? throw new InvalidDataException("Malformed .deps.json file.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed .deps.json file: {ex.Message}", ex);
        }

        var removedLibraryKeys = new HashSet<string>(StringComparer.Ordinal);
        var retainedLibraryKeys = new HashSet<string>(StringComparer.Ordinal);

        if (root["targets"] is JsonObject targets)
        {
            foreach (var targetEntry in targets)
            {
                if (targetEntry.Value is not JsonObject targetLibs)
                {
                    continue;
                }

                var libsToRemove = new List<string>();
                var retainedNamesInTarget = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var libEntry in targetLibs)
                {
                    if (libEntry.Value is not JsonObject libObj)
                    {
                        retainedLibraryKeys.Add(libEntry.Key);
                        retainedNamesInTarget.Add(ExtractLibraryName(libEntry.Key));
                        continue;
                    }

                    bool hadRuntime = false;
                    if (libObj["runtime"] is JsonObject runtimeObj)
                    {
                        hadRuntime = runtimeObj.Count > 0;
                        var runtimeKeysToRemove = new List<string>();
                        foreach (var rt in runtimeObj)
                        {
                            string fileName = Path.GetFileName(rt.Key);
                            if (rt.Value is JsonObject rtObj &&
                                rtObj["localPath"]?.GetValue<string>() is string localPath &&
                                !string.IsNullOrWhiteSpace(localPath))
                            {
                                fileName = Path.GetFileName(localPath);
                            }

                            if (sharedFrameworkDlls.Contains(fileName))
                            {
                                runtimeKeysToRemove.Add(rt.Key);
                            }
                        }

                        foreach (string rk in runtimeKeysToRemove)
                        {
                            runtimeObj.Remove(rk);
                        }

                        if (runtimeObj.Count == 0)
                        {
                            libObj.Remove("runtime");
                        }
                    }

                    // Preserve any library that still carries non-dependency asset groups
                    // (runtime, native, resources, runtimeTargets, or any unrecognized asset section).
                    bool hasRemainingAssetGroup = false;
                    foreach (var prop in libObj)
                    {
                        if (string.Equals(prop.Key, "dependencies", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (prop.Value is JsonObject subObj)
                        {
                            if (subObj.Count > 0)
                            {
                                hasRemainingAssetGroup = true;
                                break;
                            }
                        }
                        else if (prop.Value is not null)
                        {
                            hasRemainingAssetGroup = true;
                            break;
                        }
                    }

                    if (hadRuntime && !hasRemainingAssetGroup)
                    {
                        libsToRemove.Add(libEntry.Key);
                        removedLibraryKeys.Add(libEntry.Key);
                    }
                    else
                    {
                        retainedLibraryKeys.Add(libEntry.Key);
                        retainedNamesInTarget.Add(ExtractLibraryName(libEntry.Key));
                    }
                }

                foreach (string key in libsToRemove)
                {
                    targetLibs.Remove(key);
                }

                // Prune dependency edges only when no retained library in this target shares that package name.
                var removedExclusiveNames = new HashSet<string>(
                    libsToRemove
                        .Select(ExtractLibraryName)
                        .Where(name => !retainedNamesInTarget.Contains(name)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var libEntry in targetLibs)
                {
                    if (libEntry.Value is JsonObject libObj && libObj["dependencies"] is JsonObject depsObj)
                    {
                        foreach (string depKey in depsObj.Select(static kv => kv.Key).Where(removedExclusiveNames.Contains).ToList())
                        {
                            depsObj.Remove(depKey);
                        }

                        if (depsObj.Count == 0)
                        {
                            libObj.Remove("dependencies");
                        }
                    }
                }
            }
        }

        if (root["libraries"] is JsonObject libraries)
        {
            foreach (string key in removedLibraryKeys)
            {
                if (!retainedLibraryKeys.Contains(key))
                {
                    libraries.Remove(key);
                }
            }
        }

        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool IsSupportedBaseFramework(string? existingName, string targetFrameworkName) =>
        string.Equals(existingName, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(existingName, targetFrameworkName, StringComparison.OrdinalIgnoreCase);

    private static string ExtractLibraryName(string libraryKey)
    {
        int slash = libraryKey.IndexOf('/');
        return slash > 0 ? libraryKey[..slash] : libraryKey;
    }

    private static (int Major, int Minor, int Patch, int IsRelease, string Prerelease, string Raw) ParseSemVerKey(string version)
    {
        string core = version;
        string prerelease = string.Empty;
        int dash = version.IndexOf('-');
        if (dash >= 0)
        {
            core = version[..dash];
            prerelease = version[(dash + 1)..];
        }

        int plus = core.IndexOf('+');
        if (plus >= 0)
        {
            core = core[..plus];
        }

        string[] parts = core.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], out int ma) ? ma : -1;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int mi) ? mi : -1;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int pa) ? pa : -1;
        int isRelease = string.IsNullOrEmpty(prerelease) ? 1 : 0;
        return (major, minor, patch, isRelease, prerelease, version);
    }

    private static byte[] BuildAppManifestJson(
        MelodyAppPackageSpec spec,
        string frameworkName,
        string frameworkVersion)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("id", spec.Id);
            writer.WriteString("version", spec.Version);
            writer.WriteString("entryAssembly", spec.EntryAssembly);
            writer.WriteString("frameworkName", frameworkName);
            writer.WriteString("frameworkVersion", frameworkVersion);
            if (!string.IsNullOrWhiteSpace(spec.Description))
            {
                writer.WriteString("description", spec.Description);
            }
            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static Dictionary<string, (string AssemblyVersion, string FileVersion)> ReadAssemblyVersionsFromDepsFiles(string publishDirectory)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (string depsFile in Directory.EnumerateFiles(publishDirectory, "*.deps.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(depsFile));
                if (!doc.RootElement.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var target in targets.EnumerateObject())
                {
                    if (target.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var lib in target.Value.EnumerateObject())
                    {
                        if (lib.Value.ValueKind != JsonValueKind.Object ||
                            !lib.Value.TryGetProperty("runtime", out var runtime) ||
                            runtime.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        foreach (var rt in runtime.EnumerateObject())
                        {
                            string fileName = Path.GetFileName(rt.Name);
                            if (rt.Value.ValueKind == JsonValueKind.Object &&
                                rt.Value.TryGetProperty("localPath", out var localPathProp) &&
                                localPathProp.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(localPathProp.GetString()))
                            {
                                fileName = Path.GetFileName(localPathProp.GetString()!);
                            }

                            string asmVer = "0.0.0.0";
                            string fileVer = "0.0.0.0";
                            if (rt.Value.ValueKind == JsonValueKind.Object)
                            {
                                if (rt.Value.TryGetProperty("assemblyVersion", out var av) && av.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(av.GetString()))
                                {
                                    asmVer = av.GetString()!;
                                }

                                if (rt.Value.TryGetProperty("fileVersion", out var fv) && fv.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(fv.GetString()))
                                {
                                    fileVer = fv.GetString()!;
                                }
                            }

                            result[fileName] = (asmVer, fileVer);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to default 0.0.0.0 versions if a deps file is unreadable.
            }
        }

        return result;
    }
}
