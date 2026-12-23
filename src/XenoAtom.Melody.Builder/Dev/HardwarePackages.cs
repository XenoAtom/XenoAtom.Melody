// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Dev;

/// <summary>The packages that only an image for a real machine has: the firmware of its cards, and the updates for its processor.</summary>
internal static class HardwarePackages
{
    private static readonly string[] Groups = ["gpu-firmware", "hardware"];

    /// <summary>Extracts the packages.</summary>
    /// <param name="packages">The packages of the architecture.</param>
    /// <param name="cache">Where the packages are.</param>
    /// <param name="fileSystem">Gets the firmware in <c>/lib/firmware</c>.</param>
    /// <param name="logger">Says which packages are used.</param>
    /// <param name="cancellationToken">Ends a download.</param>
    /// <returns>The updates for the processors, for <see cref="InitramfsBuildOptions.ProcessorUpdates"/>. The file system does not have them: only the kernel reads them, at its start.</returns>
    /// <exception cref="InvalidDataException">The lock file has no packages for real machines, or one of them is not as expected.</exception>
    public static async Task<IReadOnlyList<byte[]>> ExtractAsync(AlpineArchitectureLock packages, ArtifactCache cache, UnixInMemoryFileSystem fileSystem, Logger logger, CancellationToken cancellationToken)
    {
        const string UpdateSuffix = "-ucode", UpdateFolder = "/boot";
        List<byte[]> updates = [];
        foreach (string group in Groups)
        {
            if (packages.OptionalPackages?.GetValueOrDefault(group) is not { } groupPackages) throw new InvalidDataException($"The lock file has no optional packages '{group}', which an image for a real machine needs.");
            foreach (LockedApkPackage package in groupPackages)
            {
                logger.Info($"Adding '{package.Name}-{package.Version}' for real machines...");
                string path = await cache.EnsureArtifactAsync(package.Url, package.Sha256, null, cancellationToken).ConfigureAwait(false);
                await using FileStream stream = File.OpenRead(path);
                ApkExtractor.ExtractToFileSystem(stream, fileSystem, new ApkExtractionOptions
                {
                    StripDocumentationAndHeaders = true,
                    AllowAbsoluteSymlinks = true,
                    AllowOverwrite = false,
                });

                if (!package.Name.EndsWith(UpdateSuffix, StringComparison.Ordinal)) continue;
                string updatePath = $"{UpdateFolder}/{package.Name}.img";
                updates.Add(MelodyDevOrchestrator.ReadGuestFile(fileSystem, updatePath));
                fileSystem.GetEntry(updatePath).Delete();
            }
        }

        if (fileSystem.TryGetEntry(UpdateFolder, out UnixFileSystemEntry? entry) && entry is UnixDirectory folder && !folder.Entries.Any()) folder.Delete();
        return updates;
    }
}
