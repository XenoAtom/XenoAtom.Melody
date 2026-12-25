// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XenoAtom.Melody.Builder.Cache;

/// <summary>
/// Exception thrown when an artifact is missing from the local cache while running in offline mode.
/// </summary>
public sealed class OfflineCacheMissException : IOException
{
    /// <summary>
    /// Initializes a new instance of <see cref="OfflineCacheMissException"/>.
    /// </summary>
    /// <param name="url">The requested artifact URL.</param>
    /// <param name="expectedCachePath">The expected local cache file path.</param>
    public OfflineCacheMissException(string url, string expectedCachePath)
        : base($"Offline cache miss for '{url}'. Expected verified artifact at '{expectedCachePath}'.")
    {
        Url = url;
        ExpectedCachePath = expectedCachePath;
    }

    /// <summary>
    /// Gets the requested artifact URL.
    /// </summary>
    public string Url { get; }

    /// <summary>
    /// Gets the expected local cache path.
    /// </summary>
    public string ExpectedCachePath { get; }
}

/// <summary>
/// Content-verified local download cache (defaults to <c>.melody-cache/</c>).
/// Enforces cryptographic hash verification, atomic write-and-rename, and strict offline mode.
/// Never executes downloaded content.
/// </summary>
public sealed class ArtifactCache
{
    private readonly HttpClient? _httpClient;

    /// <summary>
    /// Initializes a new instance of <see cref="ArtifactCache"/>.
    /// </summary>
    /// <param name="rootDirectory">Root directory for cached artifacts (for example <c>.melody-cache</c>).</param>
    /// <param name="offline">When <see langword="true"/>, network downloads are disabled and cache misses throw <see cref="OfflineCacheMissException"/>.</param>
    /// <param name="httpClient">Optional <see cref="HttpClient"/> used when downloading online.</param>
    public ArtifactCache(string rootDirectory, bool offline = false, HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
        Offline = offline;
        _httpClient = httpClient;
    }

    /// <summary>
    /// Gets the absolute root directory of this cache.
    /// </summary>
    public string RootDirectory { get; }

    /// <summary>
    /// Gets a value indicating whether network downloads are forbidden.
    /// </summary>
    public bool Offline { get; }

    /// <summary>
    /// Computes the deterministic local cache path for a pinned artifact.
    /// </summary>
    /// <param name="url">Artifact URL.</param>
    /// <param name="expectedSha256">Optional expected SHA-256 digest.</param>
    /// <param name="expectedSha512">Optional expected SHA-512 digest.</param>
    /// <returns>The local cache file path.</returns>
    /// <exception cref="ArgumentException">Thrown when neither <paramref name="expectedSha256"/> nor <paramref name="expectedSha512"/> is provided.</exception>
    public string GetCachePath(string url, string? expectedSha256, string? expectedSha512 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var digestKey = GetPrimaryDigestKey(expectedSha256, expectedSha512);
        var fileName = ExtractSafeFileName(url);
        var prefix = digestKey.Length >= 2 ? digestKey[..2] : "00";
        return Path.Combine(RootDirectory, "blobs", prefix, $"{digestKey}-{fileName}");
    }

    /// <summary>
    /// Checks whether a file already exists in the cache at its expected path.
    /// </summary>
    /// <param name="url">Artifact URL.</param>
    /// <param name="expectedSha256">Optional expected SHA-256 digest.</param>
    /// <param name="expectedSha512">Optional expected SHA-512 digest.</param>
    /// <param name="path">Receives the cached file path if found.</param>
    /// <returns><see langword="true"/> if the cached file exists on disk; otherwise <see langword="false"/>.</returns>
    public bool TryGetCachedPath(string url, string? expectedSha256, string? expectedSha512, [NotNullWhen(true)] out string? path)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) && string.IsNullOrWhiteSpace(expectedSha512))
        {
            path = null;
            return false;
        }

        var candidate = GetCachePath(url, expectedSha256, expectedSha512);
        if (File.Exists(candidate))
        {
            path = candidate;
            return true;
        }

        path = null;
        return false;
    }

    /// <summary>
    /// Stores pre-verified bytes atomically into the cache after verifying the expected digest(s).
    /// </summary>
    /// <param name="url">Artifact URL.</param>
    /// <param name="data">Artifact payload bytes.</param>
    /// <param name="expectedSha256">Optional expected SHA-256 digest.</param>
    /// <param name="expectedSha512">Optional expected SHA-512 digest.</param>
    /// <returns>The cache file path.</returns>
    public string PutVerifiedBytes(string url, ReadOnlySpan<byte> data, string? expectedSha256, string? expectedSha512 = null)
    {
        EnsureAtLeastOneDigest(expectedSha256, expectedSha512, url);

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actual = Convert.ToHexStringLower(SHA256.HashData(data));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 mismatch for '{url}': expected '{expectedSha256}', got '{actual}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedSha512))
        {
            var actual = Convert.ToHexStringLower(SHA512.HashData(data));
            if (!string.Equals(actual, expectedSha512, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-512 mismatch for '{url}': expected '{expectedSha512}', got '{actual}'.");
            }
        }

        var targetPath = GetCachePath(url, expectedSha256, expectedSha512);
        var targetDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDir);

        var tempPath = targetPath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Retrieves a verified artifact from the cache, downloading and atomically storing it if absent and online.
    /// </summary>
    /// <param name="url">Artifact HTTPS URL.</param>
    /// <param name="expectedSha256">Optional expected SHA-256 hex digest.</param>
    /// <param name="expectedSha512">Optional expected SHA-512 hex digest.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Path to the verified cached file.</returns>
    /// <exception cref="InvalidOperationException">Thrown if no cryptographic hash is pinned.</exception>
    /// <exception cref="OfflineCacheMissException">Thrown in offline mode when the artifact is not cached.</exception>
    /// <exception cref="InvalidDataException">Thrown if the cached or downloaded file fails hash verification.</exception>
    /// <exception cref="HttpRequestException">Thrown when the server does not have the file, or cannot be reached. The message has the URL.</exception>
    public async Task<string> EnsureArtifactAsync(
        string url,
        string? expectedSha256,
        string? expectedSha512 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        EnsureAtLeastOneDigest(expectedSha256, expectedSha512, url);

        var targetPath = GetCachePath(url, expectedSha256, expectedSha512);
        if (File.Exists(targetPath))
        {
            if (VerifyFileHashes(targetPath, expectedSha256, expectedSha512, out var verifyError))
            {
                return targetPath;
            }

            if (Offline)
            {
                throw new InvalidDataException(
                    $"Cached artifact at '{targetPath}' is corrupted and offline mode prevents re-downloading: {verifyError}");
            }

            TryDeleteFile(targetPath);
        }

        if (Offline)
        {
            throw new OfflineCacheMissException(url, targetPath);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Artifact URL must be HTTPS: '{url}'.", nameof(url));
        }

        var client = _httpClient;
        var ownsClient = false;
        if (client is null)
        {
            client = new HttpClient();
            ownsClient = true;
        }

        var targetDir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(targetDir);
        var tempPath = targetPath + $".tmp.{Guid.NewGuid():N}";

        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw CreateDownloadException(url, response.StatusCode);
            if (response.RequestMessage?.RequestUri is { } finalUri && finalUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("Artifact download redirected to a non-HTTPS origin.");

            using var sha256 = !string.IsNullOrWhiteSpace(expectedSha256) ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            using var sha512 = !string.IsNullOrWhiteSpace(expectedSha512) ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        sha256?.AppendData(buffer, 0, read);
                        sha512?.AppendData(buffer, 0, read);
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                fileStream.Flush(flushToDisk: true);
            }

            if (sha256 is not null)
            {
                var actualSha256 = Convert.ToHexStringLower(sha256.GetHashAndReset());
                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-256 verification failed for '{url}': expected '{expectedSha256}', got '{actualSha256}'.");
                }
            }

            if (sha512 is not null)
            {
                var actualSha512 = Convert.ToHexStringLower(sha512.GetHashAndReset());
                if (!string.Equals(actualSha512, expectedSha512, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-512 verification failed for '{url}': expected '{expectedSha512}', got '{actualSha512}'.");
                }
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>
    /// Verifies an existing file on disk against expected SHA-256 and/or SHA-512 digests.
    /// </summary>
    /// <param name="filePath">Path to the file to verify.</param>
    /// <param name="expectedSha256">Optional expected SHA-256 hex digest.</param>
    /// <param name="expectedSha512">Optional expected SHA-512 hex digest.</param>
    /// <param name="error">Error description if verification fails.</param>
    /// <returns><see langword="true"/> if all provided digests match; otherwise <see langword="false"/>.</returns>
    public static bool VerifyFileHashes(string filePath, string? expectedSha256, string? expectedSha512, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            error = $"File not found: '{filePath}'.";
            return false;
        }

        var checkSha256 = !string.IsNullOrWhiteSpace(expectedSha256);
        var checkSha512 = !string.IsNullOrWhiteSpace(expectedSha512);
        if (!checkSha256 && !checkSha512)
        {
            error = "No expected digest was provided.";
            return false;
        }

        using var sha256 = checkSha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var sha512 = checkSha512 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha256?.AppendData(buffer, 0, read);
                sha512?.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (sha256 is not null)
        {
            var actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                error = $"SHA-256 mismatch: expected '{expectedSha256}', got '{actual}'.";
                return false;
            }
        }

        if (sha512 is not null)
        {
            var actual = Convert.ToHexStringLower(sha512.GetHashAndReset());
            if (!string.Equals(actual, expectedSha512, StringComparison.OrdinalIgnoreCase))
            {
                error = $"SHA-512 mismatch: expected '{expectedSha512}', got '{actual}'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static HttpRequestException CreateDownloadException(string url, HttpStatusCode status) => new(IsGone(status)
        ? $"The pinned file '{url}' is no longer on its server (HTTP {(int)status}). Alpine keeps only the latest revision of each package. "
            + "'dotnet run --project src/XenoAtom.Melody.Builder -- lock --update' pins the present ones in substrate.lock.json. Another checkout can still have the old file in .melody-cache/blobs."
        : $"The download of '{url}' failed with HTTP {(int)status}.", null, status);

    /// <summary>Gets whether a server says that it does not have a file, and not only that it cannot send it now.</summary>
    internal static bool IsGone(HttpStatusCode status) => status is HttpStatusCode.NotFound or HttpStatusCode.Gone;

    private static void EnsureAtLeastOneDigest(string? expectedSha256, string? expectedSha512, string url)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) && string.IsNullOrWhiteSpace(expectedSha512))
        {
            throw new InvalidOperationException($"Refusing unpinned download for '{url}': a SHA-256 or SHA-512 digest is required.");
        }
    }

    private static string GetPrimaryDigestKey(string? expectedSha256, string? expectedSha512)
    {
        ValidateDigest(expectedSha256, 64);
        ValidateDigest(expectedSha512, 128);
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            return expectedSha256.Trim().ToLowerInvariant();
        }

        if (!string.IsNullOrWhiteSpace(expectedSha512))
        {
            return "sha512-" + expectedSha512.ToLowerInvariant();
        }

        throw new ArgumentException("Either expectedSha256 or expectedSha512 must be specified.");
    }

    private static void ValidateDigest(string? digest, int length)
    {
        if (digest is null) return;
        if (digest.Length != length || !digest.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException($"Expected a {length}-character hexadecimal digest.", nameof(digest));
        }
    }

    private static string ExtractSafeFileName(string url)
    {
        var name = "artifact.bin";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var segment = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(segment))
            {
                name = segment;
            }
        }

        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        var sanitized = sb.ToString().Trim('.');
        return sanitized.Length == 0 ? "artifact.bin" : sanitized[..Math.Min(80, sanitized.Length)];
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
