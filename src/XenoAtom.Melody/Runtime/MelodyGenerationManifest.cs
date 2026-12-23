// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Constants defining the Melody OS layered <c>.NET</c> shared framework (<c>XenoAtom.Melody.App</c>) and generation integrity manifests.
/// </summary>
public static class MelodySharedFrameworkInfo
{
    /// <summary>Name of the Melody OS .NET shared framework installed beneath <c>/usr/dotnet/shared/</c>.</summary>
    public const string DefaultFrameworkName = "XenoAtom.Melody.App";

    /// <summary>Canonical filename for a managed generation integrity manifest inside <c>/melody/bin/gen-&lt;id&gt;/</c>.</summary>
    public const string GenerationManifestFileName = "generation-manifest.json";

    /// <summary>Canonical root directory for .NET shared frameworks inside Melody OS.</summary>
    public const string DefaultSharedFrameworksRoot = "/usr/dotnet/shared";

    /// <summary>Canonical persistent storage mirror for immutable shared framework versions on <c>/melody</c>.</summary>
    public const string PersistentSharedFrameworksRoot = "/melody/shared";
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

    /// <summary>Gets or sets the architecture for which the generation was built, <c>x64</c> or <c>arm64</c>, or <see langword="null"/> when an older builder has made it.</summary>
    public string? Architecture { get; set; }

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
            manifest = JsonSerializer.Deserialize(json, MelodyGenerationManifestJsonContext.Default.MelodyGenerationManifest);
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
/// Source-generated JSON serialization context for <see cref="MelodyGenerationManifest"/>.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MelodyGenerationManifest))]
public sealed partial class MelodyGenerationManifestJsonContext : JsonSerializerContext
{
}
