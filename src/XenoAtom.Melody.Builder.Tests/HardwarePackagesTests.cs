// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>What only an image for a real machine has.</summary>
[TestClass]
public sealed class HardwarePackagesTests
{
    private static readonly Logger s_logger = LogManager.GetLogger("HardwarePackagesTests");

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"melody-hardware-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [TestMethod]
    public async Task Extract_GivesTheUpdatesForTheProcessorsApartFromTheFiles()
    {
        var cache = new ArtifactCache(_folder, offline: true);
        var packages = new AlpineArchitectureLock
        {
            OptionalPackages = new()
            {
                ["gpu-firmware"] = [CreatePackage(cache, "linux-firmware-i915", "lib/firmware/i915/a.bin.zst")],
                ["hardware"] = [CreatePackage(cache, "intel-ucode", "boot/intel-ucode.img", "usr/share/licenses/intel-ucode/LICENSE"), CreatePackage(cache, "linux-firmware-rtl_nic", "lib/firmware/rtl_nic/b.fw.zst")],
            },
        };

        var files = new UnixInMemoryFileSystem();
        IReadOnlyList<byte[]> updates = await HardwarePackages.ExtractAsync(packages, cache, files, s_logger, CancellationToken.None);

        Assert.HasCount(1, updates);
        Assert.AreEqual("boot/intel-ucode.img", Encoding.UTF8.GetString(updates[0]));
        Assert.IsTrue(files.TryGetEntry("/lib/firmware/i915/a.bin.zst", out _));
        Assert.IsTrue(files.TryGetEntry("/lib/firmware/rtl_nic/b.fw.zst", out _));
        Assert.IsTrue(files.TryGetEntry("/usr/share/licenses/intel-ucode/LICENSE", out _));
        Assert.IsFalse(files.TryGetEntry("/boot", out _), "The system image would have the 17 MB a second time, and nobody reads them there.");
    }

    [TestMethod]
    public async Task Extract_FailsWithoutThePackages()
    {
        // Without a word, the image would start on a real machine and find no network card.
        var packages = new AlpineArchitectureLock { OptionalPackages = new() { ["gpu-firmware"] = [] } };
        var exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => HardwarePackages.ExtractAsync(packages, new ArtifactCache(_folder, offline: true), new UnixInMemoryFileSystem(), s_logger, CancellationToken.None));
        StringAssert.Contains(exception.Message, "'hardware'");
    }

    [TestMethod]
    public void The_lock_file_has_the_packages_for_real_machines()
    {
        var manifest = SubstrateLockManager.Load(Path.Combine(StandaloneUefiBootTests.FindRepoRoot(), "substrate.lock.json"));
        string[] GetNames(string architecture) => [.. manifest.Alpine.Architectures[architecture].OptionalPackages!["hardware"].Select(static package => package.Name)];
        CollectionAssert.AreEqual(new[] { "intel-ucode", "amd-ucode", "linux-firmware-rtl_nic", "linux-firmware-tigon" }, GetNames("x86_64"));
        CollectionAssert.AreEqual(new[] { "linux-firmware-rtl_nic", "linux-firmware-tigon" }, GetNames("aarch64"));
    }

    [TestMethod]
    public void A_VM_gets_none_of_the_features_for_real_machines()
    {
        foreach (string feature in InitramfsFeatureCatalog.HardwareFeatures)
        {
            Assert.IsTrue(InitramfsFeatureCatalog.TryGetFeature(feature, out _), feature);
            CollectionAssert.DoesNotContain(InitramfsFeatureCatalog.DefaultFeatures.ToArray(), feature);
        }
    }

    // Each file contains its own path.
    private static LockedApkPackage CreatePackage(ArtifactCache cache, string name, params string[] paths)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            foreach (string path in paths) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(path)) });
        }

        byte[] bytes = output.ToArray();
        var package = new LockedApkPackage { Name = name, Version = "1-r0", Url = $"https://example.invalid/{name}-1-r0.apk", Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        string file = cache.GetCachePath(package.Url, package.Sha256);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
        return package;
    }
}
