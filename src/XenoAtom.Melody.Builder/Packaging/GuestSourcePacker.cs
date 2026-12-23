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
using System.Text.Json.Serialization;
using System.Xml.Linq;
using XenoAtom.Melody.Builder.Alpine;

namespace XenoAtom.Melody.Builder.Packaging;

/// <summary>
/// Options for packing offline Melody first-party C# sources and locked <c>.nupkg</c> packages for guest self-hosting.
/// </summary>
public sealed class GuestSourcePackOptions
{
    /// <summary>
    /// Gets or sets the host source directory (normally the repository's <c>src/</c> directory).
    /// </summary>
    public required string SourceRootDirectory { get; init; }

    /// <summary>
    /// Gets or sets the host output directory representing <c>/melody</c> (receives <c>src/</c> and <c>packages/</c>).
    /// </summary>
    public required string OutputMelodyDirectory { get; init; }

    /// <summary>
    /// Gets or sets the guest path to the offline NuGet feed inside Melody (defaults to <c>/melody/packages</c>).
    /// </summary>
    public string GuestPackagesPath { get; set; } = "/melody/packages";

    /// <summary>
    /// Gets or sets the recorded semantic version injected into guest builds while <c>MinVerSkip=true</c>.
    /// </summary>
    public string RecordedVersion { get; set; } = "0.1.0-melody.1";

    /// <summary>
    /// Gets or sets optional host directories containing locked <c>.nupkg</c> files to copy into <c>packages/</c>.
    /// </summary>
    public List<string> LocalPackageSourceDirectories { get; } = [];

    /// <summary>
    /// Gets or sets optional specific <c>.nupkg</c> file paths to copy into <c>packages/</c>.
    /// </summary>
    public List<string> ExplicitPackageFiles { get; } = [];

    /// <summary>
    /// Gets or sets directory names excluded while collecting first-party sources.
    /// </summary>
    public HashSet<string> ExcludedDirectoryNames { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        ".idea",
        ".alta",
        ".melody-cache",
        "TestResults",
    };

    /// <summary>
    /// Gets or sets project directory names excluded from the guest self-host source tree (such as host-only tooling).
    /// </summary>
    public HashSet<string> ExcludedProjectNames { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "XenoAtom.Melody.Builder",
        "XenoAtom.Melody.Builder.Tests",
        "XenoAtom.Melody.Remote",
        "XenoAtom.Melody.Remote.Tests",
        "XenoAtom.Melody.Tool",
        "XenoAtom.Melody.Tool.Tests",
        "XenoAtom.Qmp.McpServer",
    };
}

/// <summary>
/// Recorded manifest of packed guest sources and offline packages.
/// </summary>
public sealed class GuestSourceManifest
{
    /// <summary>
    /// Gets or sets the schema version.
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// Gets or sets the recorded semantic version injected via <c>MinVerSkip=true</c>.
    /// </summary>
    public string RecordedVersion { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the guest offline package feed path.
    /// </summary>
    public string GuestPackagesPath { get; set; } = "/melody/packages";

    /// <summary>
    /// Gets or sets the sorted list of copied relative source file paths.
    /// </summary>
    public List<string> SourceFiles { get; set; } = [];

    /// <summary>
    /// Gets or sets the sorted list of copied <c>.nupkg</c> filenames with their SHA-256 digests.
    /// </summary>
    public List<PackedNuGetPackageRecord> Packages { get; set; } = [];
}

/// <summary>
/// Record for a single packed <c>.nupkg</c> file in the offline guest feed.
/// </summary>
/// <param name="FileName">The <c>.nupkg</c> filename.</param>
/// <param name="Sha256">Lowercase hex SHA-256 digest of the <c>.nupkg</c>.</param>
/// <param name="Size">Size in bytes.</param>
public sealed record PackedNuGetPackageRecord(string FileName, string Sha256, long Size);

/// <summary>
/// Source-generated JSON context for <see cref="GuestSourceManifest"/>.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GuestSourceManifest))]
public sealed partial class GuestSourceManifestJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Collects Melody first-party C# sources, generates offline <c>NuGet.Config</c> and <c>MinVerSkip=true</c>
/// MSBuild properties, and copies locked <c>.nupkg</c> files into the offline guest feed (<c>/melody/packages</c>).
/// </summary>
public static class GuestSourcePacker
{
    /// <summary>
    /// Generates an offline <c>NuGet.Config</c> XML document that clears all inherited/remote sources
    /// and points strictly to <paramref name="guestPackagesPath"/>.
    /// </summary>
    /// <param name="guestPackagesPath">Path to the offline package feed inside the guest (e.g. <c>/melody/packages</c>).</param>
    /// <returns>The UTF-8 XML content of <c>NuGet.Config</c>.</returns>
    public static string GenerateOfflineNuGetConfig(string guestPackagesPath = "/melody/packages")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(guestPackagesPath);
        if (!guestPackagesPath.StartsWith('/') ||
            ApkExtractor.ValidateAndNormalizeEntryPath(guestPackagesPath[1..]) != guestPackagesPath)
            throw new ArgumentException("The offline guest feed must be a normalized absolute Unix directory.", nameof(guestPackagesPath));
        var escaped = System.Security.SecurityElement.Escape(guestPackagesPath);
        return $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="melody-offline" value="{escaped}" />
                  </packageSources>
                  <disabledPackageSources>
                    <clear />
                  </disabledPackageSources>
                  <config>
                    <add key="dependencyVersion" value="Highest" />
                  </config>
                </configuration>
                """;
    }

    /// <summary>
    /// Generates an MSBuild properties file (<c>Melody.GuestBuild.props</c>) that disables MinVer Git lookups
    /// (<c>MinVerSkip=true</c>), injects the recorded version properties, disables guest NuGet network auditing,
    /// and disables implicit fallback folders.
    /// </summary>
    /// <param name="recordedVersion">The recorded semantic version to inject.</param>
    /// <returns>The UTF-8 XML content of <c>Melody.GuestBuild.props</c>.</returns>
    public static string GenerateGuestBuildProps(string recordedVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordedVersion);
        var escapedVersion = System.Security.SecurityElement.Escape(recordedVersion);
        var assemblyVersion = ExtractAssemblyVersion(recordedVersion);

        return $"""
                <Project>
                  <PropertyGroup>
                    <MelodyGuestBuild>true</MelodyGuestBuild>
                    <MinVerSkip>true</MinVerSkip>
                    <Version>{escapedVersion}</Version>
                    <PackageVersion>{escapedVersion}</PackageVersion>
                    <InformationalVersion>{escapedVersion}</InformationalVersion>
                    <AssemblyVersion>{assemblyVersion}</AssemblyVersion>
                    <FileVersion>{assemblyVersion}</FileVersion>
                    <NuGetAudit>false</NuGetAudit>
                    <DisableImplicitNuGetFallbackFolder>true</DisableImplicitNuGetFallbackFolder>
                    <EnableSourceLink>false</EnableSourceLink>
                    <Deterministic>true</Deterministic>
                  </PropertyGroup>
                </Project>
                """;
    }

    /// <summary>
    /// Packs the Melody guest source tree, generates offline <c>NuGet.Config</c> and <c>Melody.GuestBuild.props</c>,
    /// and copies locked <c>.nupkg</c> files into <c>&lt;OutputMelodyDirectory&gt;/packages/</c>.
    /// </summary>
    /// <param name="options">Packing options.</param>
    /// <returns>A <see cref="GuestSourceManifest"/> describing all packed sources and packages.</returns>
    public static GuestSourceManifest Pack(GuestSourcePackOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SourceRootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputMelodyDirectory);

        var sourceRoot = Path.GetFullPath(options.SourceRootDirectory);
        if (!Directory.Exists(sourceRoot))
        {
            throw new DirectoryNotFoundException($"Source root directory does not exist: '{sourceRoot}'.");
        }

        var outputRoot = Path.GetFullPath(options.OutputMelodyDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (outputRoot.Equals(sourceRoot, comparison) ||
            outputRoot.StartsWith(Path.TrimEndingDirectorySeparator(sourceRoot) + Path.DirectorySeparatorChar, comparison) ||
            sourceRoot.StartsWith(Path.TrimEndingDirectorySeparator(outputRoot) + Path.DirectorySeparatorChar, comparison))
        {
            throw new ArgumentException("Source and guest output directories must not overlap.", nameof(options));
        }
        HostPathSafety.RejectLinks(sourceRoot);
        HostPathSafety.RejectLinks(outputRoot);
        if (Directory.Exists(outputRoot) && Directory.EnumerateFileSystemEntries(outputRoot).Any())
            throw new IOException("Guest source output must be empty; refusing to retain stale sources or packages.");

        var staging = outputRoot + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            var result = PackInto(options, sourceRoot, staging);
            if (Directory.Exists(outputRoot)) Directory.Delete(outputRoot);
            Directory.Move(staging, outputRoot);
            return result;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static GuestSourceManifest PackInto(GuestSourcePackOptions options, string sourceRoot, string outputRoot)
    {
        var outputSrc = Path.Combine(outputRoot, "src");
        var outputPackages = Path.Combine(outputRoot, "packages");
        Directory.CreateDirectory(outputSrc);
        Directory.CreateDirectory(outputPackages);

        var manifest = new GuestSourceManifest
        {
            RecordedVersion = options.RecordedVersion,
            GuestPackagesPath = options.GuestPackagesPath,
        };

        // 1. Copy first-party sources deterministically.
        var collectedSourceFiles = new List<string>();
        CopySourceTree(sourceRoot, sourceRoot, outputSrc, options, collectedSourceFiles);
        collectedSourceFiles.Sort(StringComparer.Ordinal);
        manifest.SourceFiles.AddRange(collectedSourceFiles);

        // 2. Write offline NuGet.Config at outputSrc/NuGet.Config.
        var nugetConfigPath = Path.Combine(outputSrc, "NuGet.Config");
        File.WriteAllText(nugetConfigPath, GenerateOfflineNuGetConfig(options.GuestPackagesPath), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 3. Write Melody.GuestBuild.props and ensure Directory.Build.props imports it.
        var guestPropsPath = Path.Combine(outputSrc, "Melody.GuestBuild.props");
        File.WriteAllText(guestPropsPath, GenerateGuestBuildProps(options.RecordedVersion), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        InjectImportIntoDirectoryBuildProps(Path.Combine(outputSrc, "Directory.Build.props"), guestPropsPath);
        foreach (var propsFile in Directory.EnumerateFiles(outputSrc, "Directory.Build.props", SearchOption.AllDirectories))
            InjectImportIntoDirectoryBuildProps(propsFile, guestPropsPath);

        // 4. Copy locked .nupkg files into outputPackages/.
        var nupkgCandidates = new List<string>();
        foreach (var explicitFile in options.ExplicitPackageFiles)
        {
            HostPathSafety.RejectLinks(explicitFile);
            if (!explicitFile.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Expected a .nupkg file: '{explicitFile}'.");
            if (!File.Exists(explicitFile))
            {
                throw new FileNotFoundException($"Locked .nupkg file not found: '{explicitFile}'.", explicitFile);
            }

            nupkgCandidates.Add(Path.GetFullPath(explicitFile));
        }

        foreach (var dir in options.LocalPackageSourceDirectories)
        {
            if (!Directory.Exists(dir))
            {
                throw new DirectoryNotFoundException($"Local NuGet package directory not found: '{dir}'.");
            }

            HostPathSafety.RejectLinks(dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*.nupkg",
                         new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                // Skip symbol packages (.snupkg) and empty placeholder files.
                if (file.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                nupkgCandidates.Add(Path.GetFullPath(file));
            }
        }

        var seenPackageNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var packedPackages = new List<PackedNuGetPackageRecord>();

        foreach (var nupkgPath in nupkgCandidates.OrderBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(nupkgPath);
            var bytes = File.ReadAllBytes(nupkgPath);
            if (bytes.Length == 0)
            {
                throw new InvalidDataException($"Empty .nupkg file rejected: '{nupkgPath}'.");
            }

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

            if (seenPackageNames.TryGetValue(fileName, out var existingSha))
            {
                if (!string.Equals(existingSha, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Conflicting duplicate .nupkg '{fileName}' with different SHA-256 hashes ({existingSha} vs {sha256}).");
                }

                continue;
            }

            seenPackageNames[fileName] = sha256;
            var destPath = Path.Combine(outputPackages, fileName);
            File.WriteAllBytes(destPath, bytes);
            packedPackages.Add(new PackedNuGetPackageRecord(fileName, sha256, bytes.Length));
        }

        manifest.Packages.AddRange(packedPackages);

        // 5. Write guest-source-manifest.json
        var manifestPath = Path.Combine(outputRoot, "guest-source-manifest.json");
        var json = JsonSerializer.Serialize(manifest, GuestSourceManifestJsonContext.Default.GuestSourceManifest);
        File.WriteAllText(manifestPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return manifest;
    }

    private static void CopySourceTree(
        string rootDir,
        string currentDir,
        string destRoot,
        GuestSourcePackOptions options,
        List<string> collectedFiles)
    {
        foreach (var dir in Directory.EnumerateDirectories(currentDir).OrderBy(static d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (options.ExcludedDirectoryNames.Contains(name) || options.ExcludedProjectNames.Contains(name))
            {
                continue;
            }

            HostPathSafety.RejectLinks(dir);
            CopySourceTree(rootDir, dir, destRoot, options, collectedFiles);
        }

        foreach (var file in Directory.EnumerateFiles(currentDir).OrderBy(static f => f, StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.EndsWith(".user", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".suo", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HostPathSafety.RejectLinks(file);
            var relative = Path.GetRelativePath(rootDir, file);
            var destPath = Path.Combine(destRoot, relative);
            var destDir = Path.GetDirectoryName(destPath)!;
            Directory.CreateDirectory(destDir);
            File.Copy(file, destPath, overwrite: true);
            if (fileName.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                var solution = XDocument.Load(destPath);
                foreach (var project in solution.Descendants("Project").ToArray())
                {
                    var projectPath = (string?)project.Attribute("Path");
                    if (projectPath is not null && projectPath.Replace('\\', '/').Split('/').Any(options.ExcludedProjectNames.Contains))
                        project.Remove();
                }
                solution.Save(destPath);
            }
            collectedFiles.Add(relative.Replace('\\', '/'));
        }
    }

    private static void InjectImportIntoDirectoryBuildProps(string directoryBuildPropsPath, string guestPropsPath)
    {
        var importProject = "$(MSBuildThisFileDirectory)" +
                            Path.GetRelativePath(Path.GetDirectoryName(directoryBuildPropsPath)!, guestPropsPath).Replace('\\', '/');

        if (!File.Exists(directoryBuildPropsPath))
        {
            new XDocument(new XElement("Project",
                new XElement("Import", new XAttribute("Project", importProject)))).Save(directoryBuildPropsPath);
            return;
        }

        var document = XDocument.Load(directoryBuildPropsPath, LoadOptions.PreserveWhitespace);
        if (document.Root?.Name.LocalName != "Project")
        {
            throw new InvalidDataException($"Malformed Directory.Build.props (missing </Project>): '{directoryBuildPropsPath}'.");
        }

        var ns = document.Root.Name.Namespace;
        foreach (var import in document.Root.Elements(ns + "Import")
                     .Where(e => ((string?)e.Attribute("Project"))?.Contains("Melody.GuestBuild.props", StringComparison.Ordinal) == true).ToArray())
            import.Remove();
        document.Root.Add(new XElement(ns + "Import", new XAttribute("Project", importProject)));
        document.Save(directoryBuildPropsPath);
    }

    private static string ExtractAssemblyVersion(string semver)
    {
        var dash = semver.IndexOfAny(['-', '+']);
        var core = dash >= 0 ? semver[..dash] : semver;
        var parts = core.Split('.');
        var major = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 1;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return $"{major}.{minor}.{patch}.0";
    }
}
