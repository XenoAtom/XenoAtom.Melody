// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;

namespace XenoAtom.Melody.Builder.Substrate;

/// <summary>
/// Result of validating a <see cref="SubstrateLockManifest"/>.
/// </summary>
/// <param name="Errors">Validation errors that make the lockfile invalid or unsafe to use.</param>
/// <param name="Warnings">Non-fatal warnings.</param>
public sealed record LockVerificationResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// Gets a value indicating whether validation succeeded with zero errors.
    /// </summary>
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Loads, saves, verifies, and updates <c>substrate.lock.json</c>.
/// </summary>
public static class SubstrateLockManager
{
    internal const string TransitiveDependencyPurpose = "Transitive native runtime dependency";
    /// <summary>
    /// Loads a <see cref="SubstrateLockManifest"/> from disk.
    /// </summary>
    /// <param name="path">Path to <c>substrate.lock.json</c>.</param>
    /// <returns>The parsed manifest.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is null or empty.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the lockfile does not exist.</exception>
    /// <exception cref="InvalidDataException">Thrown when the lockfile cannot be deserialized.</exception>
    public static SubstrateLockManifest Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Substrate lockfile not found: {path}", path);
        }

        using var stream = File.OpenRead(path);
        SubstrateLockManifest? manifest;
        try { manifest = JsonSerializer.Deserialize(stream, SubstrateLockJsonContext.Default.SubstrateLockManifest); }
        catch (JsonException ex) { throw new InvalidDataException($"Malformed substrate lockfile: '{path}'.", ex); }
        if (manifest is null)
        {
            throw new InvalidDataException($"Failed to deserialize substrate lockfile: {path}");
        }

        return manifest;
    }

    /// <summary>
    /// Saves a <see cref="SubstrateLockManifest"/> atomically to disk.
    /// </summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The manifest to serialize.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="path"/> is null or empty.</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="manifest"/> is null.</exception>
    public static void Save(string path, SubstrateLockManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(manifest);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, manifest, SubstrateLockJsonContext.Default.SubstrateLockManifest);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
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
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    /// <summary>
    /// Validates a <see cref="SubstrateLockManifest"/> for schema correctness, HTTPS origins,
    /// and pinned cryptographic hashes (no floating or unpinned downloads).
    /// </summary>
    /// <param name="manifest">The manifest to verify.</param>
    /// <param name="cache">Optional artifact cache to verify already-cached files against recorded digests.</param>
    /// <returns>The verification result.</returns>
    public static LockVerificationResult Verify(SubstrateLockManifest manifest, ArtifactCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var errors = new List<string>();
        var warnings = new List<string>();

        if (manifest.SchemaVersion != 1)
        {
            errors.Add($"Unsupported schemaVersion '{manifest.SchemaVersion}'. Expected 1.");
        }

        if (manifest.Alpine is null)
        {
            errors.Add("Missing 'alpine' section.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(manifest.Alpine.Release))
            {
                errors.Add("alpine.release must not be empty.");
            }

            ValidateHttpsUrl(manifest.Alpine.MirrorBaseUrl, "alpine.mirrorBaseUrl", errors);

            if (manifest.Alpine.Architectures is null || manifest.Alpine.Architectures.Count == 0)
            {
                errors.Add("alpine.architectures must declare at least one architecture.");
            }

            foreach (var (archName, arch) in manifest.Alpine.Architectures ?? [])
            {
                if (arch is null || arch.Repositories is null || arch.KernelFlavors is null || arch.Packages is null ||
                    arch.Repositories.Any(r => r is null) || arch.KernelFlavors.Values.Any(f => f is null) || arch.Packages.Any(p => p is null))
                {
                    errors.Add($"Architecture '{archName}' contains null sections or entries.");
                    continue;
                }
                if (arch.Repositories.Count == 0)
                {
                    errors.Add($"alpine.architectures.{archName}.repositories must not be empty.");
                }

                foreach (var repo in arch.Repositories)
                {
                    var prefix = $"alpine.architectures.{archName}.repositories[{repo.Name}]";
                    ValidateHttpsUrl(repo.IndexUrl, $"{prefix}.indexUrl", errors);
                    ValidateHexDigest(repo.IndexSha256, 64, $"{prefix}.indexSha256", errors);
                    VerifyCachedFileIfPresent(cache, repo.IndexUrl, repo.IndexSha256, null, prefix, errors);
                }

                if (arch.KernelFlavors.Count == 0)
                {
                    errors.Add($"alpine.architectures.{archName}.kernelFlavors must not be empty.");
                }

                foreach (var (flavorKey, flavor) in arch.KernelFlavors)
                {
                    var prefix = $"alpine.architectures.{archName}.kernelFlavors.{flavorKey}";
                    if (string.IsNullOrWhiteSpace(flavor.PackageName))
                    {
                        errors.Add($"{prefix}.packageName must not be empty.");
                    }

                    if (string.IsNullOrWhiteSpace(flavor.Version))
                    {
                        errors.Add($"{prefix}.version must not be empty.");
                    }

                    ValidateHttpsUrl(flavor.Url, $"{prefix}.url", errors);
                    ValidateHexDigest(flavor.Sha256, 64, $"{prefix}.sha256", errors);
                    VerifyCachedFileIfPresent(cache, flavor.Url, flavor.Sha256, null, prefix, errors);
                }

                if (arch.Packages.Count == 0)
                {
                    errors.Add($"alpine.architectures.{archName}.packages must not be empty.");
                }

                var seenPackages = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pkg in arch.Packages)
                {
                    var prefix = $"alpine.architectures.{archName}.packages[{pkg.Name}]";
                    if (string.IsNullOrWhiteSpace(pkg.Name))
                    {
                        errors.Add($"{prefix}.name must not be empty.");
                    }
                    else if (!seenPackages.Add(pkg.Name))
                    {
                        errors.Add($"Duplicate Alpine package '{pkg.Name}' in architecture '{archName}'.");
                    }

                    if (string.IsNullOrWhiteSpace(pkg.Version))
                    {
                        errors.Add($"{prefix}.version must not be empty.");
                    }

                    ValidateHttpsUrl(pkg.Url, $"{prefix}.url", errors);
                    ValidateHexDigest(pkg.Sha256, 64, $"{prefix}.sha256", errors);
                    VerifyCachedFileIfPresent(cache, pkg.Url, pkg.Sha256, null, prefix, errors);
                }

                if (arch.OptionalPackages is not null)
                {
                    foreach (var (groupName, groupPackages) in arch.OptionalPackages)
                    {
                        if (groupPackages is null || groupPackages.Any(p => p is null))
                        {
                            errors.Add($"alpine.architectures.{archName}.optionalPackages.{groupName} contains null entries.");
                            continue;
                        }

                        var seenOptional = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var pkg in groupPackages)
                        {
                            var prefix = $"alpine.architectures.{archName}.optionalPackages.{groupName}[{pkg.Name}]";
                            if (string.IsNullOrWhiteSpace(pkg.Name))
                            {
                                errors.Add($"{prefix}.name must not be empty.");
                            }
                            else if (!seenOptional.Add(pkg.Name))
                            {
                                errors.Add($"Duplicate optional package '{pkg.Name}' in group '{groupName}' ({archName}).");
                            }

                            if (string.IsNullOrWhiteSpace(pkg.Version))
                            {
                                errors.Add($"{prefix}.version must not be empty.");
                            }

                            ValidateHttpsUrl(pkg.Url, $"{prefix}.url", errors);
                            ValidateHexDigest(pkg.Sha256, 64, $"{prefix}.sha256", errors);
                            VerifyCachedFileIfPresent(cache, pkg.Url, pkg.Sha256, null, prefix, errors);
                        }
                    }
                }
            }
        }

        if (manifest.DotNetSdk is null || manifest.DotNetSdk.Count == 0)
        {
            errors.Add("dotNetSdk must declare at least one target RID (e.g. linux-musl-x64).");
        }
        else
        {
            foreach (var (rid, artifact) in manifest.DotNetSdk)
            {
                ValidateLockedArtifact(artifact, $"dotNetSdk.{rid}", cache, errors, warnings);
            }
        }

        if (manifest.ZigToolchain is null || manifest.ZigToolchain.Count == 0)
        {
            errors.Add("zigToolchain must declare at least one host RID (e.g. win-x64).");
        }
        else
        {
            foreach (var (rid, artifact) in manifest.ZigToolchain)
            {
                ValidateLockedArtifact(artifact, $"zigToolchain.{rid}", cache, errors, warnings);
            }
        }

        return new LockVerificationResult(errors, warnings);
    }

    /// <summary>
    /// Asks the servers whether they still have each pinned file, without a download. Alpine removes a package when it has a newer revision, and a checkout with a full cache does not notice that.
    /// </summary>
    /// <param name="manifest">The manifest to check, for all architectures.</param>
    /// <param name="httpClient">The client that asks.</param>
    /// <param name="cancellationToken">Ends the check.</param>
    /// <returns>One line for each file that a new checkout cannot get, or an empty list.</returns>
    /// <remarks>The index of a repository is not checked: it changes with each package, and only <see cref="UpdateAsync"/> reads it, which takes the present one.</remarks>
    public static async Task<IReadOnlyList<string>> FindUnavailableAsync(SubstrateLockManifest manifest, HttpClient httpClient, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(httpClient);

        IEnumerable<string> urls = manifest.Alpine.Architectures.Values
            .SelectMany(static arch => arch.KernelFlavors.Values.Select(static flavor => flavor.Url)
                .Concat(arch.Packages.Concat(arch.OptionalPackages?.Values.SelectMany(static group => group) ?? []).Select(static package => package.Url)))
            .Concat(manifest.DotNetSdk.Values.Concat(manifest.ZigToolchain.Values).Select(static artifact => artifact.Url));

        var problems = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(urls.Distinct(StringComparer.Ordinal), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken }, async (url, token) =>
        {
            if (await FindProblemAsync(url, token).ConfigureAwait(false) is { } problem) problems.Add(problem);
        }).ConfigureAwait(false);
        return [.. problems.Order(StringComparer.Ordinal)];

        async Task<string?> FindProblemAsync(string url, CancellationToken token)
        {
            // Only an answer says that a file is gone. A failure of the network gets two more attempts.
            for (int attempt = 1; ; attempt++)
            {
                string problem;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, url);
                    using HttpResponseMessage response = await httpClient.SendAsync(request, token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode) return null;
                    if (ArtifactCache.IsGone(response.StatusCode)) return $"{url} is gone (HTTP {(int)response.StatusCode}).";
                    problem = $"{url} answers with HTTP {(int)response.StatusCode}.";
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
                {
                    problem = $"{url} does not answer: {exception.Message}";
                }
                if (attempt == 3) return problem;
                await Task.Delay(TimeSpan.FromSeconds(attempt), token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Updates pinned versions and SHA-256 digests in <paramref name="manifest"/> by downloading
    /// the upstream Alpine indexes/packages and optional toolchains through <paramref name="httpClient"/>.
    /// </summary>
    /// <param name="manifest">The manifest to refresh in place.</param>
    /// <param name="httpClient">HTTP client used for fetching upstream feeds.</param>
    /// <param name="cache">Optional artifact cache where fetched artifacts are stored after hashing.</param>
    /// <param name="includeToolchains">When <see langword="true"/>, also downloads .NET SDK and Zig archives to compute/verify SHA-256 hashes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task UpdateAsync(
        SubstrateLockManifest manifest,
        HttpClient httpClient,
        ArtifactCache? cache = null,
        bool includeToolchains = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(httpClient);
        if (manifest.Alpine?.Architectures is null || manifest.DotNetSdk is null || manifest.ZigToolchain is null ||
            manifest.Alpine.Architectures.Values.Any(a => a is null || a.Repositories is null || a.KernelFlavors is null ||
                a.Packages is null || a.Repositories.Any(r => r is null) || a.KernelFlavors.Values.Any(f => f is null) ||
                a.Packages.Any(p => p is null)) || manifest.DotNetSdk.Values.Any(a => a is null) || manifest.ZigToolchain.Values.Any(a => a is null))
            throw new InvalidDataException("Cannot update a lockfile with null sections or entries.");
        var originErrors = new List<string>();
        ValidateHttpsUrl(manifest.Alpine.MirrorBaseUrl, "alpine.mirrorBaseUrl", originErrors);
        if (includeToolchains)
            foreach (var artifact in manifest.DotNetSdk.Values.Concat(manifest.ZigToolchain.Values))
                ValidateHttpsUrl(artifact.Url, "toolchain.url", originErrors);
        if (originErrors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, originErrors));

        foreach (var (archName, arch) in manifest.Alpine.Architectures)
        {
            var entriesByRepo = new Dictionary<string, IReadOnlyList<ApkIndexEntry>>(StringComparer.Ordinal);

            foreach (var repo in arch.Repositories)
            {
                var indexUrl = $"{manifest.Alpine.MirrorBaseUrl.TrimEnd('/')}/{repo.Name}/{archName}/APKINDEX.tar.gz";
                repo.IndexUrl = indexUrl;

                var indexBytes = await httpClient.GetByteArrayAsync(indexUrl, cancellationToken).ConfigureAwait(false);
                repo.IndexSha256 = Convert.ToHexStringLower(SHA256.HashData(indexBytes));
                repo.IndexSize = indexBytes.Length;

                if (cache is not null)
                {
                    cache.PutVerifiedBytes(indexUrl, indexBytes, repo.IndexSha256, null);
                }

                using var ms = new MemoryStream(indexBytes, writable: false);
                entriesByRepo[repo.Name] = ApkIndexParser.ParseIndexArchive(ms);
            }

            foreach (var (_, flavor) in arch.KernelFlavors)
            {
                var (repoName, entry) = FindPackageEntry(entriesByRepo, flavor.PackageName, flavor.Repository);
                flavor.Repository = repoName;
                flavor.Version = entry.Version;
                flavor.License = entry.License;
                flavor.Url = $"{manifest.Alpine.MirrorBaseUrl.TrimEnd('/')}/{repoName}/{archName}/{entry.Name}-{entry.Version}.apk";

                var pkgBytes = await httpClient.GetByteArrayAsync(flavor.Url, cancellationToken).ConfigureAwait(false);
                flavor.Sha256 = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));

                if (cache is not null)
                {
                    cache.PutVerifiedBytes(flavor.Url, pkgBytes, flavor.Sha256, null);
                }
            }

            var allEntries = new List<ApkIndexEntry>();
            var repoByPackage = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (repoName, entries) in entriesByRepo)
            {
                foreach (var entry in entries)
                {
                    if (repoByPackage.TryAdd(entry.Name, repoName))
                    {
                        allEntries.Add(entry);
                    }
                }
            }

            var feed = new AlpinePackageFeed(allEntries);
            var excludedPackages = new HashSet<string>(StringComparer.Ordinal)
            {
                "/bin/sh",
                "sh",
                "busybox",
                "busybox-binsh",
                "alpine-baselayout",
                "alpine-baselayout-data",
                "alpine-keys",
                "apk-tools",
                "scanelf",
                "musl-utils",
                "libc-utils",

                // The drivers for OpenGL, 43 MB. Those for Vulkan ask for this package, but load nothing of it.
                "mesa",
            };

            var existingByName = arch.Packages.ToDictionary(p => p.Name, StringComparer.Ordinal);
            var rootPackageNames = arch.Packages
                .Where(p => !string.Equals(p.Purpose, TransitiveDependencyPurpose, StringComparison.Ordinal))
                .Select(p => p.Name)
                .ToList();
            if (rootPackageNames.Count == 0)
            {
                rootPackageNames = arch.Packages.Select(p => p.Name).ToList();
            }

            var resolvedEntries = feed.ResolveClosure(rootPackageNames, excludedPackages);
            var updatedPackages = new List<LockedApkPackage>(resolvedEntries.Count);

            foreach (var entry in resolvedEntries)
            {
                var repoName = repoByPackage[entry.Name];
                existingByName.TryGetValue(entry.Name, out var existing);
                var pkg = existing ?? new LockedApkPackage
                {
                    Name = entry.Name,
                    Purpose = TransitiveDependencyPurpose,
                };

                pkg.Repository = repoName;
                pkg.Version = entry.Version;
                pkg.License = entry.License;
                pkg.ApkChecksum = entry.Checksum;
                pkg.Url = $"{manifest.Alpine.MirrorBaseUrl.TrimEnd('/')}/{repoName}/{archName}/{entry.Name}-{entry.Version}.apk";

                var pkgBytes = await httpClient.GetByteArrayAsync(pkg.Url, cancellationToken).ConfigureAwait(false);
                pkg.Sha256 = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));

                if (cache is not null)
                {
                    cache.PutVerifiedBytes(pkg.Url, pkgBytes, pkg.Sha256, null);
                }

                updatedPackages.Add(pkg);
            }

            arch.Packages = updatedPackages;

            if (arch.OptionalPackages is not null)
            {
                foreach (var (groupName, groupPackages) in arch.OptionalPackages.ToList())
                {
                    if (groupPackages is null || groupPackages.Count == 0)
                    {
                        continue;
                    }

                    var optExistingByName = groupPackages.ToDictionary(p => p.Name, StringComparer.Ordinal);
                    var optRoots = groupPackages
                        .Where(p => !string.Equals(p.Purpose, TransitiveDependencyPurpose, StringComparison.Ordinal))
                        .Select(p => p.Name)
                        .ToList();
                    if (optRoots.Count == 0)
                    {
                        optRoots = groupPackages.Select(p => p.Name).ToList();
                    }

                    // A group can name a package that the image must not contain, such as BusyBox for the Linux tests.
                    var optExcluded = excludedPackages.Except(optRoots, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
                    var optResolved = feed.ResolveClosure(optRoots, optExcluded);
                    var optUpdated = new List<LockedApkPackage>(optResolved.Count);
                    foreach (var entry in optResolved)
                    {
                        var repoName = repoByPackage[entry.Name];
                        optExistingByName.TryGetValue(entry.Name, out var existing);
                        var pkg = existing ?? new LockedApkPackage
                        {
                            Name = entry.Name,
                            Purpose = TransitiveDependencyPurpose,
                        };

                        pkg.Repository = repoName;
                        pkg.Version = entry.Version;
                        pkg.License = entry.License;
                        pkg.ApkChecksum = entry.Checksum;
                        pkg.Url = $"{manifest.Alpine.MirrorBaseUrl.TrimEnd('/')}/{repoName}/{archName}/{entry.Name}-{entry.Version}.apk";

                        var pkgBytes = await httpClient.GetByteArrayAsync(pkg.Url, cancellationToken).ConfigureAwait(false);
                        pkg.Sha256 = Convert.ToHexStringLower(SHA256.HashData(pkgBytes));

                        if (cache is not null)
                        {
                            cache.PutVerifiedBytes(pkg.Url, pkgBytes, pkg.Sha256, null);
                        }

                        optUpdated.Add(pkg);
                    }

                    arch.OptionalPackages[groupName] = optUpdated;
                }
            }
        }

        if (includeToolchains)
        {
            foreach (var artifact in manifest.DotNetSdk.Values.Concat(manifest.ZigToolchain.Values))
            {
                using var response = await httpClient.GetAsync(artifact.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

                long totalBytes = 0;
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        sha256.AppendData(buffer, 0, read);
                        sha512.AppendData(buffer, 0, read);
                        totalBytes += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                var actualSha256 = Convert.ToHexStringLower(sha256.GetHashAndReset());
                var actualSha512 = Convert.ToHexStringLower(sha512.GetHashAndReset());

                if (!string.IsNullOrWhiteSpace(artifact.Sha256) &&
                    !string.Equals(artifact.Sha256, actualSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 mismatch while updating '{artifact.Url}'.");
                if (!string.IsNullOrWhiteSpace(artifact.Sha512) &&
                    !string.Equals(artifact.Sha512, actualSha512, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-512 mismatch while updating '{artifact.Url}': expected '{artifact.Sha512}', got '{actualSha512}'.");
                }

                artifact.Sha256 = actualSha256;
                artifact.Size = totalBytes;
            }
        }

        manifest.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private static (string RepoName, ApkIndexEntry Entry) FindPackageEntry(
        Dictionary<string, IReadOnlyList<ApkIndexEntry>> entriesByRepo,
        string packageName,
        string preferredRepo)
    {
        if (!string.IsNullOrWhiteSpace(preferredRepo) && entriesByRepo.TryGetValue(preferredRepo, out var preferredEntries))
        {
            var match = preferredEntries.FirstOrDefault(e => string.Equals(e.Name, packageName, StringComparison.Ordinal));
            if (match is not null)
            {
                return (preferredRepo, match);
            }
        }

        foreach (var (repoName, entries) in entriesByRepo)
        {
            var match = entries.FirstOrDefault(e => string.Equals(e.Name, packageName, StringComparison.Ordinal));
            if (match is not null)
            {
                return (repoName, match);
            }
        }

        throw new InvalidDataException($"Package '{packageName}' was not found in any configured Alpine APKINDEX.");
    }

    private static void ValidateLockedArtifact(
        LockedArtifact artifact,
        string prefix,
        ArtifactCache? cache,
        List<string> errors,
        List<string> warnings)
    {
        if (artifact is null)
        {
            errors.Add($"{prefix} must not be null.");
            return;
        }
        if (string.IsNullOrWhiteSpace(artifact.Version))
        {
            errors.Add($"{prefix}.version must not be empty.");
        }

        ValidateHttpsUrl(artifact.Url, $"{prefix}.url", errors);

        var hasSha256 = !string.IsNullOrWhiteSpace(artifact.Sha256);
        var hasSha512 = !string.IsNullOrWhiteSpace(artifact.Sha512);

        if (!hasSha256 && !hasSha512)
        {
            errors.Add($"{prefix} must pin a sha256 or sha512 digest (unpinned downloads are forbidden).");
        }
        else
        {
            if (hasSha256)
            {
                ValidateHexDigest(artifact.Sha256!, 64, $"{prefix}.sha256", errors);
            }
            else
            {
                warnings.Add($"{prefix} is pinned by sha512 only; run 'melody-builder lock --update --include-toolchains' to also record sha256.");
            }

            if (hasSha512)
            {
                ValidateHexDigest(artifact.Sha512!, 128, $"{prefix}.sha512", errors);
            }
        }

        if (string.IsNullOrWhiteSpace(artifact.License))
        {
            warnings.Add($"{prefix}.license is not recorded.");
        }

        VerifyCachedFileIfPresent(cache, artifact.Url, artifact.Sha256, artifact.Sha512, prefix, errors);
    }

    private static void VerifyCachedFileIfPresent(
        ArtifactCache? cache,
        string url,
        string? expectedSha256,
        string? expectedSha512,
        string prefix,
        List<string> errors)
    {
        if (cache is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        var digestErrors = new List<string>();
        if (expectedSha256 is not null) ValidateHexDigest(expectedSha256, 64, prefix, digestErrors);
        if (expectedSha512 is not null) ValidateHexDigest(expectedSha512, 128, prefix, digestErrors);
        if (digestErrors.Count > 0) return;

        if (!cache.TryGetCachedPath(url, expectedSha256, expectedSha512, out var path))
        {
            return;
        }

        if (!ArtifactCache.VerifyFileHashes(path, expectedSha256, expectedSha512, out var error))
        {
            errors.Add($"{prefix} cached artifact verification failed: {error}");
        }
    }

    internal static void ValidateHttpsUrl(string? url, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            errors.Add($"{fieldName} must not be empty.");
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{fieldName} must be an absolute HTTPS URL (got '{url}').");
        }
    }

    internal static void ValidateHexDigest(string? value, int expectedLength, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{fieldName} must not be empty.");
            return;
        }

        if (value.Length != expectedLength)
        {
            errors.Add($"{fieldName} must be {expectedLength} hex characters (got {value.Length}).");
            return;
        }

        var allZeros = true;
        foreach (var c in value)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                errors.Add($"{fieldName} contains non-hex character '{c}'.");
                return;
            }

            if (c != '0')
            {
                allZeros = false;
            }
        }

        if (allZeros)
        {
            errors.Add($"{fieldName} must not be an all-zero placeholder digest.");
        }
    }
}
