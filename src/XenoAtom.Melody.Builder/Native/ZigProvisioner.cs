// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Substrate;

namespace XenoAtom.Melody.Builder.Native;

/// <summary>
/// Provides the pinned Zig toolchain of <c>substrate.lock.json</c>, which compiles the native parts of an image.
/// </summary>
public static class ZigProvisioner
{
    /// <summary>
    /// Finds the Zig executable. Downloads and extracts the pinned toolchain when the cache does not have it.
    /// </summary>
    /// <param name="explicitZigPath">Path of a Zig executable to use instead of the pinned one, or <see langword="null"/>.</param>
    /// <param name="lockPath">Path of <c>substrate.lock.json</c>.</param>
    /// <param name="cacheDir">Directory of the artifact cache.</param>
    /// <param name="toolsDir">Directory where the toolchains are extracted.</param>
    /// <param name="offline">When <see langword="true"/>, only the cache is used.</param>
    /// <param name="logger">Logger for progress output.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Path of the executable, or <see langword="null"/> when there is none for this host.</returns>
    /// <exception cref="OfflineCacheMissException">The toolchain is not in the cache and <paramref name="offline"/> is <see langword="true"/>.</exception>
    /// <exception cref="InvalidDataException">The archive does not match its pinned digest, or it has an entry outside of its own directory.</exception>
    /// <exception cref="InvalidOperationException">No program of this computer can extract the archive.</exception>
    public static async Task<string?> EnsureCachedZigAsync(
        string? explicitZigPath,
        string lockPath,
        string cacheDir,
        string toolsDir,
        bool offline,
        Logger logger,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitZigPath))
        {
            return NativeShimBuilder.FindZigExecutable(explicitZigPath, null);
        }

        var hostRid = NativeShimBuilder.GetCurrentHostRid();
        if (File.Exists(lockPath))
        {
            var manifest = SubstrateLockManager.Load(lockPath);
            if (manifest.ZigToolchain.TryGetValue(hostRid, out var zig))
            {
                var extractRoot = Path.Combine(toolsDir, $"zig-{zig.Version}-{hostRid}");
                var readyMarker = Path.Combine(extractRoot, ".extracted");
                if (File.Exists(readyMarker))
                {
                    var cached = NativeShimBuilder.FindZigExecutable(null, extractRoot);
                    if (cached is not null)
                    {
                        return cached;
                    }
                }

                using var http = new HttpClient();
                var cache = new ArtifactCache(cacheDir, offline, http);
                var archivePath = await cache.EnsureArtifactAsync(zig.Url, zig.Sha256, zig.Sha512, cancellationToken).ConfigureAwait(false);
                var isZip = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                var isTarXz = archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase);
                if (isZip || isTarXz)
                {
                    logger.Info($"Extracting cached Zig {zig.Version} ({hostRid}) into '{extractRoot}'...");
                    var stagingDir = extractRoot + ".tmp." + Guid.NewGuid().ToString("N");
                    Directory.CreateDirectory(stagingDir);
                    try
                    {
                        var fullStaging = Path.GetFullPath(stagingDir);
                        if (isZip)
                        {
                            using var archive = ZipFile.OpenRead(archivePath);
                            foreach (var entry in archive.Entries)
                            {
                                if (string.IsNullOrEmpty(entry.Name))
                                {
                                    continue;
                                }

                                var destPath = Path.GetFullPath(Path.Combine(fullStaging, entry.FullName));
                                if (!destPath.StartsWith(fullStaging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new InvalidDataException($"Zig archive entry escapes staging directory: '{entry.FullName}'.");
                                }

                                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                                entry.ExtractToFile(destPath, overwrite: true);
                            }
                        }
                        else
                        {
                            await ExtractTarXzAsync(archivePath, fullStaging, cancellationToken).ConfigureAwait(false);
                        }

                        await File.WriteAllTextAsync(Path.Combine(fullStaging, ".extracted"), zig.Sha256, cancellationToken).ConfigureAwait(false);
                        if (Directory.Exists(extractRoot))
                        {
                            Directory.Delete(extractRoot, recursive: true);
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(extractRoot)!);
                        Directory.Move(fullStaging, extractRoot);
                    }
                    finally
                    {
                        if (Directory.Exists(stagingDir))
                        {
                            Directory.Delete(stagingDir, recursive: true);
                        }
                    }

                    return NativeShimBuilder.FindZigExecutable(null, extractRoot);
                }
            }
        }

        return NativeShimBuilder.FindZigExecutable(null, toolsDir);
    }

    private static async Task ExtractTarXzAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        var attempts = new (string FileName, string[] Args)[]
        {
            ("tar", ["-xJf", archivePath, "-C", destinationDir]),
            ("tar", ["-I", "unxz", "-xf", archivePath, "-C", destinationDir]),
            ("busybox", ["tar", "-xJf", archivePath, "-C", destinationDir]),
        };

        string? lastError = null;
        foreach (var (fileName, args) in attempts)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (var arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    continue;
                }

                var stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (proc.ExitCode == 0)
                {
                    return;
                }

                lastError = stderr.Trim();
            }
            catch (Win32Exception ex)
            {
                lastError = ex.Message;
            }
        }

        throw new InvalidOperationException($"Failed to extract '{archivePath}' (install 'xz'/'xz-utils' if missing): {lastError}");
    }
}
