// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Constants defining the Melody OS layered <c>.NET</c> shared framework (<c>XenoAtom.Melody.App</c>),
/// installed user application layout (<c>/melody/apps/&lt;app-id&gt;/</c>), and generation integrity manifests.
/// </summary>
public static class MelodySharedFrameworkInfo
{
    /// <summary>Name of the Melody OS .NET shared framework installed beneath <c>/usr/dotnet/shared/</c>.</summary>
    public const string DefaultFrameworkName = "XenoAtom.Melody.App";

    /// <summary>Default base semantic version for the Melody OS shared framework.</summary>
    public const string DefaultFrameworkVersion = "0.1.0";

    /// <summary>Canonical root directory containing installed distributed Melody applications.</summary>
    public const string DefaultAppsDirectory = "/melody/apps";

    /// <summary>Canonical filename for a Melody application manifest inside its app directory.</summary>
    public const string ManifestFileName = "melody-app.json";

    /// <summary>Canonical filename for a managed generation integrity manifest inside <c>/melody/bin/gen-&lt;id&gt;/</c>.</summary>
    public const string GenerationManifestFileName = "generation-manifest.json";

    /// <summary>Canonical root directory for .NET shared frameworks inside Melody OS.</summary>
    public const string DefaultSharedFrameworksRoot = "/usr/dotnet/shared";

    /// <summary>Canonical persistent storage mirror for immutable shared framework versions on <c>/melody</c>.</summary>
    public const string PersistentSharedFrameworksRoot = "/melody/shared";
}

/// <summary>
/// Declarative manifest (<c>melody-app.json</c>) describing a distributed framework-dependent Melody OS application
/// installed under <c>/melody/apps/&lt;id&gt;/</c> that reuses the OS shared runtime (<c>XenoAtom.Melody.App</c> / <c>Microsoft.NETCore.App</c>).
/// </summary>
public sealed class MelodyAppManifest
{
    /// <summary>Gets or sets the manifest schema version (currently <c>1</c>).</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets or sets the stable application identifier (for example <c>melody.demo</c>).</summary>
    public required string Id { get; set; }

    /// <summary>Gets or sets the application semantic version string.</summary>
    public required string Version { get; set; }

    /// <summary>Gets or sets the entry managed assembly filename relative to the application directory (for example <c>XenoAtom.Melody.DemoApp.dll</c>).</summary>
    public required string EntryAssembly { get; set; }

    /// <summary>Gets or sets the required shared framework name (defaults to <c>XenoAtom.Melody.App</c>).</summary>
    public string FrameworkName { get; set; } = MelodySharedFrameworkInfo.DefaultFrameworkName;

    /// <summary>Gets or sets the required shared framework version (defaults to <c>0.1.0</c>).</summary>
    public string FrameworkVersion { get; set; } = MelodySharedFrameworkInfo.DefaultFrameworkVersion;

    /// <summary>Gets or sets an optional short human-readable description of the application.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// Validates this manifest for schema correctness and path-traversal safety.
    /// </summary>
    /// <exception cref="InvalidDataException">Thrown when any required field is missing, malformed, or unsafe.</exception>
    public void Validate()
    {
        if (SchemaVersion != 1)
        {
            throw new InvalidDataException($"Unsupported {MelodySharedFrameworkInfo.ManifestFileName} schemaVersion '{SchemaVersion}'. Expected 1.");
        }

        if (string.IsNullOrWhiteSpace(Id) || !IsValidAppId(Id))
        {
            throw new InvalidDataException($"Invalid Melody app id '{Id}'.");
        }

        if (string.IsNullOrWhiteSpace(Version))
        {
            throw new InvalidDataException("Melody app manifest 'version' must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(EntryAssembly) ||
            EntryAssembly.Contains('/') ||
            EntryAssembly.Contains('\\') ||
            EntryAssembly.Contains("..", StringComparison.Ordinal) ||
            !EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Invalid Melody app entryAssembly '{EntryAssembly}'. Expected a local .dll filename.");
        }

        if (string.IsNullOrWhiteSpace(FrameworkName) || string.IsNullOrWhiteSpace(FrameworkVersion) ||
            FrameworkName.Contains('/') || FrameworkName.Contains('\\') || FrameworkName.Contains("..", StringComparison.Ordinal) ||
            FrameworkVersion.Contains('/') || FrameworkVersion.Contains('\\') || FrameworkVersion.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Melody app manifest must declare valid frameworkName and frameworkVersion.");
        }
    }

    /// <summary>
    /// Resolves the validated full path to <see cref="EntryAssembly"/> inside <paramref name="appDirectory"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <paramref name="appDirectory"/> is null or whitespace.</exception>
    /// <exception cref="InvalidDataException">Thrown when this manifest fails validation.</exception>
    public string ResolveEntryAssemblyPath(string appDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        Validate();
        return Path.Combine(appDirectory, EntryAssembly);
    }

    /// <summary>
    /// Loads and validates a non-symlink <see cref="MelodyAppManifest"/> from <paramref name="manifestPath"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <paramref name="manifestPath"/> is null or whitespace.</exception>
    /// <exception cref="FileNotFoundException">Thrown when <paramref name="manifestPath"/> does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the file is a symlink/directory, empty, malformed, or fails validation.</exception>
    public static MelodyAppManifest Load(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        FileAttributes attrs = File.GetAttributes(manifestPath);
        if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException($"{MelodySharedFrameworkInfo.ManifestFileName} must be a regular non-symlink file.");
        }

        string json = File.ReadAllText(manifestPath);
        return Parse(json);
    }

    /// <summary>
    /// Parses and validates a <see cref="MelodyAppManifest"/> from JSON text.
    /// </summary>
    /// <exception cref="InvalidDataException">Thrown when <paramref name="json"/> is null, empty, malformed, or fails validation.</exception>
    public static MelodyAppManifest Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException($"Empty or whitespace {MelodySharedFrameworkInfo.ManifestFileName}.");
        }

        MelodyAppManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, MelodyAppManifestJsonContext.Default.MelodyAppManifest);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed {MelodySharedFrameworkInfo.ManifestFileName}: {ex.Message}", ex);
        }

        if (manifest is null)
        {
            throw new InvalidDataException($"Null {MelodySharedFrameworkInfo.ManifestFileName} payload.");
        }

        manifest.Validate();
        return manifest;
    }

    /// <summary>
    /// Attempts to load and validate <c>melody-app.json</c> from <paramref name="appDirectory"/>.
    /// </summary>
    public static bool TryLoadFromDirectory(string appDirectory, out MelodyAppManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(appDirectory))
        {
            return false;
        }

        string path = Path.Combine(appDirectory, MelodySharedFrameworkInfo.ManifestFileName);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            manifest = Load(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Serializes this manifest to formatted UTF-8 JSON text.
    /// </summary>
    /// <exception cref="InvalidDataException">Thrown when this manifest fails validation.</exception>
    public string ToJson()
    {
        Validate();
        return JsonSerializer.Serialize(this, MelodyAppManifestJsonContext.Default.MelodyAppManifest);
    }

    private static bool IsValidAppId(string id)
    {
        if (id.Length is 0 or > 64)
        {
            return false;
        }

        foreach (char c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            {
                return false;
            }
        }

        return !id.Contains("..", StringComparison.Ordinal);
    }
}

/// <summary>
/// Integrity manifest (<c>generation-manifest.json</c>) binding a prebuilt managed OS generation
/// (<c>/melody/bin/gen-&lt;id&gt;/</c>) to its exact immutable <c>XenoAtom.Melody.App</c> shared framework version
/// and SHA-256 digests of every host file and shared framework assembly.
/// </summary>
public sealed class MelodyGenerationManifest
{
    /// <summary>Gets or sets the schema version (currently <c>1</c>).</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets or sets the generation identifier.</summary>
    public required string GenerationId { get; set; }

    /// <summary>Gets or sets the entry assembly filename (for example <c>XenoAtom.Melody.System.dll</c>).</summary>
    public required string EntryAssembly { get; set; }

    /// <summary>Gets or sets the pinned shared framework name (for example <c>XenoAtom.Melody.App</c>).</summary>
    public required string FrameworkName { get; set; }

    /// <summary>Gets or sets the exact immutable shared framework version (for example <c>0.1.0-g1a2b3c4d</c>).</summary>
    public required string FrameworkVersion { get; set; }

    /// <summary>Gets or sets the SHA-256 digests (lowercase hex) of every file inside the generation directory (excluding this manifest).</summary>
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the SHA-256 digests (lowercase hex) of every assembly inside the pinned shared framework directory.</summary>
    public Dictionary<string, string> FrameworkAssemblies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Parses and validates a <see cref="MelodyGenerationManifest"/> from JSON text.
    /// </summary>
    /// <exception cref="InvalidDataException">Thrown when <paramref name="json"/> is empty, malformed, or invalid.</exception>
    public static MelodyGenerationManifest Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException($"Empty or whitespace {MelodySharedFrameworkInfo.GenerationManifestFileName}.");
        }

        MelodyGenerationManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, MelodyAppManifestJsonContext.Default.MelodyGenerationManifest);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed {MelodySharedFrameworkInfo.GenerationManifestFileName}: {ex.Message}", ex);
        }

        if (manifest is null ||
            manifest.SchemaVersion != 1 ||
            !GenerationStore.IsValidGenerationId(manifest.GenerationId) ||
            string.IsNullOrWhiteSpace(manifest.EntryAssembly) ||
            string.IsNullOrWhiteSpace(manifest.FrameworkName) ||
            string.IsNullOrWhiteSpace(manifest.FrameworkVersion) ||
            manifest.Files.Count == 0)
        {
            throw new InvalidDataException($"Invalid {MelodySharedFrameworkInfo.GenerationManifestFileName} content.");
        }

        return manifest;
    }

    /// <summary>
    /// Verifies every file hash in <paramref name="generationDirectory"/> and, when <paramref name="sharedFrameworksRoot"/>
    /// exists, verifies the pinned shared framework version directory and every recorded assembly hash.
    /// </summary>
    /// <exception cref="InvalidDataException">Thrown if any file is missing, escapes the directory, or fails SHA-256 verification.</exception>
    public void VerifyIntegrity(string generationDirectory, string? sharedFrameworksRoot = MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationDirectory);

        foreach (var (relFile, expectedSha) in Files)
        {
            VerifySafeRelativeFileHash(generationDirectory, relFile, expectedSha, "generation file");
        }

        if (!string.IsNullOrWhiteSpace(sharedFrameworksRoot) && Directory.Exists(sharedFrameworksRoot))
        {
            string fwDir = Path.Combine(sharedFrameworksRoot, FrameworkName, FrameworkVersion);
            if (!Directory.Exists(fwDir))
            {
                throw new InvalidDataException(
                    $"Required shared framework '{FrameworkName} {FrameworkVersion}' not found at '{fwDir}'.");
            }

            foreach (var (asmFile, expectedSha) in FrameworkAssemblies)
            {
                VerifySafeRelativeFileHash(fwDir, asmFile, expectedSha, "shared framework assembly");
            }
        }
    }

    private static void VerifySafeRelativeFileHash(string rootDir, string relFile, string expectedSha, string kind)
    {
        if (string.IsNullOrWhiteSpace(relFile) ||
            Path.IsPathRooted(relFile) ||
            relFile.Contains("..", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(expectedSha) ||
            expectedSha.Length != 64)
        {
            throw new InvalidDataException($"Invalid {kind} hash entry '{relFile}'.");
        }

        string fullPath = Path.Combine(rootDir, relFile.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
        {
            throw new InvalidDataException($"Missing verified {kind} '{relFile}' in '{rootDir}'.");
        }

        using var stream = File.OpenRead(fullPath);
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SHA-256 mismatch for {kind} '{relFile}': expected {expectedSha}, got {actualSha}.");
        }
    }
}

/// <summary>
/// Source-generated JSON serialization context for <see cref="MelodyAppManifest"/> and <see cref="MelodyGenerationManifest"/>.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MelodyAppManifest))]
[JsonSerializable(typeof(MelodyGenerationManifest))]
public sealed partial class MelodyAppManifestJsonContext : JsonSerializerContext
{
}
